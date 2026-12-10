using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Macrout.Core.Blueprints;
using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;
using Macrout.Core.Sensors;
using Macrout.Core.Serialization;

namespace Macrout.Tests;

public sealed class SecurityGuardrailsTests
{
    [Fact]
    public void Win32GlobalHookService_NeverImportsWindowFromPoint_AndHitTestsUnresponsiveWindowWithoutBlocking()
    {
        // 1. Structural guarantee: WindowFromPoint P/Invoke is completely removed so WH_MOUSE_LL can never send WM_NCHITTEST
        var coreAsm = typeof(Win32GlobalHookService).Assembly;
        var nativeMethods = coreAsm.GetType("Macrout.Core.Interop.NativeMethods", throwOnError: true)!;
        Assert.Null(nativeMethods.GetMethod("WindowFromPoint", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

        // 2. Live Win32 test: create a real top-level visible HWND on a background thread that STOPS pumping messages
        //    (simulating a temporarily stalled UI thread), and prove IsScreenPointInCurrentProcessWindow completes in <50ms!
        using var createdEvt = new ManualResetEventSlim(false);
        using var exitEvt = new ManualResetEventSlim(false);
        IntPtr testHwnd = IntPtr.Zero;

        var stalledUiThread = new Thread(() =>
        {
            const uint WS_POPUP = 0x80000000;
            const uint WS_VISIBLE = 0x10000000;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int HWND_TOPMOST = -1;
            const uint SWP_NOACTIVATE = 0x0010;
            const uint SWP_SHOWWINDOW = 0x0040;

            testHwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                "STATIC",
                "MacroutNonBlockingHookTest",
                WS_POPUP | WS_VISIBLE,
                120, 140, 90, 70,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (testHwnd != IntPtr.Zero)
            {
                SetWindowPos(testHwnd, new IntPtr(HWND_TOPMOST), 120, 140, 90, 70, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }

            createdEvt.Set();
            // Intentionally block WITHOUT pumping Win32 messages! WindowFromPoint would stall on synchronous WM_NCHITTEST.
            exitEvt.Wait(TimeSpan.FromSeconds(5));

            if (testHwnd != IntPtr.Zero)
            {
                DestroyWindow(testHwnd);
            }
        })
        {
            IsBackground = true
        };

        stalledUiThread.Start();
        try
        {
            Assert.True(createdEvt.Wait(TimeSpan.FromSeconds(2)));
            Assert.NotEqual(IntPtr.Zero, testHwnd);

            using var hookSvc = new Win32GlobalHookService();
            hookSvc.RegisterProcessWindow(testHwnd);

            var sw = Stopwatch.StartNew();
            var inside = hookSvc.IsScreenPointInCurrentProcessWindow(150, 165);
            var outside = hookSvc.IsScreenPointInCurrentProcessWindow(-29999, -29999);
            sw.Stop();

            Assert.True(inside);
            Assert.False(outside);
            Assert.True(sw.ElapsedMilliseconds < 100, $"Expected non-blocking hit test <100ms, took {sw.ElapsedMilliseconds}ms.");
        }
        finally
        {
            exitEvt.Set();
            stalledUiThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task FileStreamSensor_RejectsUncSmbWebDavDeviceAndEnvExpandedNetworkPaths()
    {
        const string envVarName = "MACROUT_TEST_UNC_LEAK";
        Environment.SetEnvironmentVariable(envVarName, @"\\192.0.2.250\ntlm_capture");

        try
        {
            string[] maliciousPaths =
            [
                @"\\192.0.2.250\share\log.txt",
                "//attacker.example.com/dav/log.txt",
                @"/\192.0.2.250\share\log.txt",
                @"\\?\UNC\192.0.2.250\share\log.txt",
                @"\\.\GLOBALROOT\Device\Harddisk0\Partition1",
                @"\??\UNC\192.0.2.250\share\log.txt",
                "file://192.0.2.250/share/log.txt",
                $"%{envVarName}%\\payload.log",
                @"C:\Temp\CON.log",
                @"C:\Temp\COM1.txt"
            ];

            var evaluator = new CoreSensorEvaluator();
            var ctx = new SensorRuntimeContext();

            foreach (var badPath in maliciousPaths)
            {
                Assert.False(
                    SensorDefinition.TryResolveSafeLocalFilePath(badPath, out _, out var reason),
                    $"Expected path '{badPath}' to be rejected.");
                Assert.False(string.IsNullOrWhiteSpace(reason));

                var sensor = new SensorDefinition
                {
                    Kind = SensorKind.FileStream,
                    FilePath = badPath,
                    FileMode = FileSensorReadMode.TailNewLinesRegex,
                    ExpectedValue = "test"
                };

                // PrimeFileTailToCurrentEnd must also ignore unsafe paths without touching SMB
                ctx.PrimeFileTailToCurrentEnd(sensor);

                var sample = await evaluator.EvaluateAsync(sensor, ctx);
                Assert.False(sample.Succeeded);
                Assert.Contains("Blocked", sample.DiagnosticError, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVarName, null);
        }
    }

    [Fact]
    public void ImageTemplateMatcher_And_MacroSerializer_RejectInvalidDimensionsOverflowAndGzipBombs()
    {
        // 1. Out-of-range, negative, >4096, >16MB, and integer-overflow dimensions MUST throw InvalidDataException
        Assert.Throws<InvalidDataException>(() => ImageTemplateMatcher.DecodeTemplateBase64(-4, 10, "AAAA"));
        Assert.Throws<InvalidDataException>(() => ImageTemplateMatcher.DecodeTemplateBase64(4097, 10, "AAAA"));
        Assert.Throws<InvalidDataException>(() => ImageTemplateMatcher.DecodeTemplateBase64(65536, 65536, "AAAA"));
        Assert.Throws<InvalidDataException>(() => ImageTemplateMatcher.DecodeTemplateBase64(3000, 3000, "AAAA")); // 36 MB > 16 MB cap

        // 2. Construct a GZip bomb claiming 16x16 (1,024 expected bytes) that actually expands to 4 MB of zeros!
        string bombBase64;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gz.Write(new byte[4 * 1024 * 1024]);
            }
            bombBase64 = Convert.ToBase64String(ms.ToArray());
        }

        Assert.Throws<InvalidDataException>(() => ImageTemplateMatcher.DecodeTemplateBase64(16, 16, bombBase64));

        // 3. MacroSerializer.DeserializeDocument MUST reject untrusted JSON containing the GZip bomb immediately
        var maliciousJson = $$"""
        {
          "schemaVersion": "3.1",
          "mode": "blueprint",
          "events": [],
          "sensors": [
            {
              "id": "{{Guid.NewGuid()}}",
              "name": "Bomb Sensor",
              "kind": "ImageTemplate",
              "templateW": 16,
              "templateH": 16,
              "templateBgra": "{{bombBase64}}"
            }
          ],
          "graph": { "nodes": [], "edges": [] }
        }
        """;

        Assert.Throws<InvalidDataException>(() => MacroSerializer.DeserializeDocument(maliciousJson));
    }

    [Fact]
    public async Task BlueprintGraphPlayer_AbortsCyclicLoopCountStack_AndInfiniteNodeStepCyclesCleanly()
    {
        var sim = new NoOpInputSimulator();
        var eval = new CoreSensorEvaluator();

        // 1. Cyclic LoopCount 2-node cycle: Start -> LoopA(999999) --body_out--> LoopB(999999) --body_out--> LoopA
        //    Previously pushed onto resumeStack infinitely until OutOfMemoryException; must abort at depth 64!
        var loopCycleDoc = new MacroDocument { Mode = MacroWorkspaceMode.Blueprint };
        var lg = loopCycleDoc.Graph;
        var lStart = lg.EnsureStartNode();
        var loopA = new BlueprintNode
        {
            Kind = BlueprintNodeKind.LoopCount,
            LoopIterations = 999_999
        };
        var loopB = new BlueprintNode
        {
            Kind = BlueprintNodeKind.LoopCount,
            LoopIterations = 999_999
        };
        lg.Nodes.AddRange([loopA, loopB]);
        lg.ConnectPins(lStart.Id, "exec_out", loopA.Id, "exec_in");
        lg.ConnectPins(loopA.Id, "body_out", loopB.Id, "exec_in");
        lg.ConnectPins(loopB.Id, "body_out", loopA.Id, "exec_in");

        var player1 = new BlueprintGraphPlayer(sim, eval) { EnableCornerFailSafe = false };
        PlaybackFinishedResult? loopResult = null;
        player1.PlaybackFinished += r => loopResult = r;

        await player1.StartAsync(loopCycleDoc, loops: 1);

        Assert.NotNull(loopResult);
        Assert.Equal(PlaybackStopReason.Error, loopResult!.Reason);
        Assert.Contains("64", loopResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(sim.ReleaseCount >= 1);

        // 2. Cyclic Branch 2-node cycle: Start -> BranchA(true) --true_out--> BranchB(true) --true_out--> BranchA
        //    Must abort once MaxNodeStepsPerPass is reached!
        var stepCycleDoc = new MacroDocument { Mode = MacroWorkspaceMode.Blueprint };
        var sg = stepCycleDoc.Graph;
        var sStart = sg.EnsureStartNode();
        var branchA = new BlueprintNode
        {
            Kind = BlueprintNodeKind.Branch,
            DefaultCondition = true
        };
        var branchB = new BlueprintNode
        {
            Kind = BlueprintNodeKind.Branch,
            DefaultCondition = true
        };
        sg.Nodes.AddRange([branchA, branchB]);
        sg.ConnectPins(sStart.Id, "exec_out", branchA.Id, "exec_in");
        sg.ConnectPins(branchA.Id, "true_out", branchB.Id, "exec_in");
        sg.ConnectPins(branchB.Id, "true_out", branchA.Id, "exec_in");

        var player2 = new BlueprintGraphPlayer(sim, eval)
        {
            EnableCornerFailSafe = false,
            MaxNodeStepsPerPass = 500 // verify configurable safety ceiling (default is 50,000)
        };
        Assert.Equal(50_000, BlueprintGraphPlayer.DefaultMaxNodeStepsPerPass);
        Assert.Equal(64, BlueprintGraphPlayer.DefaultMaxLoopNestingDepth);

        PlaybackFinishedResult? stepResult = null;
        player2.PlaybackFinished += r => stepResult = r;

        await player2.StartAsync(stepCycleDoc, loops: 1);

        Assert.NotNull(stepResult);
        Assert.Equal(PlaybackStopReason.Error, stepResult!.Reason);
        Assert.Contains("500", stepResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class NoOpInputSimulator : IInputSimulator
    {
        public int ReleaseCount;
        public (int X, int Y) GetCursorPosition() => (500, 500);
        public void MoveAndMouseDown(int x, int y, string button) { }
        public void MoveAndMouseUp(int x, int y, string button) { }
        public void MoveAndClick(int x, int y, string button) { }
        public void KeyDown(string keyCode) { }
        public void KeyUp(string keyCode) { }
        public void ReleaseAllHeldInputs() => Interlocked.Increment(ref ReleaseCount);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
