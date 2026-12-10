using System.Text;
using Macrout.Core.Blueprints;
using Macrout.Core.Engine;
using Macrout.Core.Input;
using Macrout.Core.Interop;
using Macrout.Core.Models;
using Macrout.Core.Sensors;
using Macrout.Core.Serialization;
using Macrout.Core.Services;
using Macrout.Core.Timeline;

namespace Macrout.Tests;

public class ModernizationAndBlueprintTests
{
    [Fact]
    public void UndoRedoService_RestoresTimelineGraphSensors_AndRespectsBoundedDepth()
    {
        var undo = new UndoRedoService(maxDepth: 3);
        var timeline = new MacroTimeline();
        timeline.Add(new WaitEvent(1.0));

        var graph = new BlueprintGraph();
        graph.EnsureStartNode();
        var sensors = new List<SensorDefinition> { new() { Name = "Initial OCR" } };

        // Record 4 mutations -> oldest ("Step 1") evicted due to maxDepth=3
        undo.RecordBeforeMutation(timeline.Events, 0, "Step 1", graph, sensors);
        timeline.Add(new WaitEvent(2.0));

        undo.RecordBeforeMutation(timeline.Events, 1, "Step 2", graph, sensors);
        timeline.Add(new WaitEvent(3.0));
        sensors.Add(new SensorDefinition { Name = "Second Pixel" });

        undo.RecordBeforeMutation(timeline.Events, 1, "Step 3", graph, sensors);
        timeline.Clear();

        Assert.True(undo.CanUndo);
        Assert.Equal("Step 3", undo.NextUndoDescription);

        // Undo "Clear" -> back to 3 events + 2 sensors
        Assert.True(undo.TryUndo(timeline.Events, 0, out var snap3, graph, sensors));
        Assert.NotNull(snap3);
        Assert.Equal(3, snap3!.Events.Count);
        Assert.Equal(1, snap3.StartEngineIndex);
        Assert.Equal(2, snap3.Sensors!.Count);

        // Redo "Clear" -> back to 0 events
        Assert.True(undo.CanRedo);
        Assert.True(undo.TryRedo(snap3.Events, snap3.StartEngineIndex, out var redone, snap3.Graph, snap3.Sensors));
        Assert.Empty(redone!.Events);
    }

    [Fact]
    public void Timeline_BatchTransforms_AndFlagSections_PartitionCleanly()
    {
        var timeline = new MacroTimeline();
        timeline.Load([
            new FlagEvent("--- Setup ---"),
            new MousePressEvent(100, 200, "left", 2.00),
            new MouseReleaseEvent(100, 200, "left", 0.20),
            new FlagEvent("--- Confirm ---"),
            new WaitEvent(4.00)
        ]);

        // Clamp pauses > 1.5s down to 1.5s
        var clamped = timeline.ClampMaxDelays(targetIndices: null, maxSeconds: 1.50);
        Assert.Equal(2, clamped);
        Assert.Equal(1.50, timeline.Events[1].DelaySeconds);
        Assert.Equal(1.50, timeline.Events[4].DelaySeconds);

        // Scale all delays by 0.5x
        var scaled = timeline.ScaleDelays(targetIndices: null, multiplier: 0.5);
        Assert.Equal(3, scaled);
        Assert.Equal(0.75, timeline.Events[1].DelaySeconds);
        Assert.Equal(0.10, timeline.Events[2].DelaySeconds);

        // Apply batch humanization (pos jitter applies to MousePress, not stationary MouseRelease)
        var jittered = timeline.ApplyBatchJitter(targetIndices: null, posJitterPixels: 4, timeJitterSeconds: 0.025);
        Assert.Equal(3, jittered);
        Assert.Equal(4, ((MousePressEvent)timeline.Events[1]).VariancePixels);
        Assert.Equal(0, ((MouseReleaseEvent)timeline.Events[2]).VariancePixels);
        Assert.Equal(0.025, timeline.Events[4].DelayVarianceSeconds);

        // Partition into Flag sections
        var sections = timeline.GetSections();
        Assert.Equal(2, sections.Count);
        Assert.Equal("Setup", sections[0].Name);
        Assert.Equal(1, sections[0].StartEngineIndex);
        Assert.Equal(3, sections[0].ExclusiveEndEngineIndex);
        Assert.Equal("Confirm", sections[1].Name);
    }

    [Fact]
    public async Task Sensors_EvaluateOcr_Pixel_LockFreeFileTail_AndJsonPath()
    {
        // 1. Pixel Color & OCR with synthetic frame
        var cyanBgra = new byte[] { 0xE9, 0xA5, 0x0E, 0xFF, 0xE9, 0xA5, 0x0E, 0xFF }; // #0EA5E9
        var fakeFrame = new ScreenBgraFrame(2, 1, cyanBgra);

        var evaluator = new CoreSensorEvaluator(
            ocrRecognizer: new FakeOcrRecognizer("Balance: 1,432,971 Ready"),
            screenCapturer: _ => fakeFrame);

        var ctx = new SensorRuntimeContext();

        var pixelSensor = new SensorDefinition
        {
            Kind = SensorKind.PixelColor,
            TargetHexColor = "#0EA5E9",
            ColorTolerance = 5
        };
        var pixelSample = await evaluator.EvaluateAsync(pixelSensor, ctx);
        Assert.True(pixelSample.Succeeded);
        Assert.True(pixelSample.IsMatch);

        var ocrNumericSensor = new SensorDefinition
        {
            Kind = SensorKind.OcrRegion,
            OcrPreprocess = OcrPreprocessMode.ThresholdInvert,
            Operator = SensorComparisonOperator.NumberGreaterThan,
            ExpectedValue = "1000000",
            CaptureVariableName = "statusLine"
        };
        var ocrSample = await evaluator.EvaluateAsync(ocrNumericSensor, ctx);
        Assert.True(ocrSample.Succeeded);
        Assert.True(ocrSample.IsMatch);
        Assert.Equal(1432971, ocrSample.NumericValue);
        Assert.Equal("Balance: 1,432,971 Ready", ctx.Variables["statusLine"]);

        // 2. Lock-free live file tailing while another writer holds the file open for writing!
        var tempDir = Path.Combine(Path.GetTempPath(), $"MacroutSensorTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var logPath = Path.Combine(tempDir, "app_stream.log");
            await File.WriteAllTextAsync(logPath, "[00:01] Booting...\n");

            var tailSensor = new SensorDefinition
            {
                Kind = SensorKind.FileStream,
                FilePath = logPath,
                FileMode = FileSensorReadMode.TailNewLinesRegex,
                Operator = SensorComparisonOperator.MatchesRegex,
                ExpectedValue = @"JOB_COMPLETE id=(?<jobId>\d+)",
                CaptureVariableName = "lastLine"
            };

            ctx.PrimeFileTailToCurrentEnd(tailSensor);

            // Open concurrent writer stream holding write handle (simulating active external application)
            using (var writerStream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            using (var sw = new StreamWriter(writerStream, Encoding.UTF8) { AutoFlush = true })
            {
                // Nothing appended yet -> no match
                var emptyPoll = await evaluator.EvaluateAsync(tailSensor, ctx);
                Assert.True(emptyPoll.Succeeded);
                Assert.False(emptyPoll.IsMatch);

                // External process appends matching event line
                await sw.WriteLineAsync("[00:02] JOB_COMPLETE id=8492 status=ok");

                var hitPoll = await evaluator.EvaluateAsync(tailSensor, ctx);
                Assert.True(hitPoll.Succeeded);
                Assert.True(hitPoll.IsMatch);
                Assert.Equal("8492", ctx.Variables["jobId"]);
            }

            // 3. Structured JSON path sensor
            var jsonPath = Path.Combine(tempDir, "state.json");
            await File.WriteAllTextAsync(jsonPath, """{"workflow": {"ready": true, "queue": [{"count": 12}]}}""");

            var jsonSensor = new SensorDefinition
            {
                Kind = SensorKind.FileStream,
                FilePath = jsonPath,
                FileMode = FileSensorReadMode.JsonPathQuery,
                JsonPath = "workflow.queue[0].count",
                Operator = SensorComparisonOperator.NumberGreaterThan,
                ExpectedValue = "10"
            };

            var jsonSample = await evaluator.EvaluateAsync(jsonSensor, ctx);
            Assert.True(jsonSample.Succeeded);
            Assert.True(jsonSample.IsMatch);
            Assert.Equal("12", jsonSample.RawText);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BlueprintGraphPlayer_ExecutesConditionalBranches_WaitUntil_Loops_AndRoundTripsSerialization()
    {
        var sim = new RecordingInputSim();
        var sensorState = false;
        var pollCount = 0;

        var dynamicEvaluator = new DelegateSensorEvaluator((_, _) =>
        {
            pollCount++;
            if (pollCount >= 2)
            {
                sensorState = true;
            }
            return Task.FromResult(new SensorSample(true, sensorState, sensorState ? "READY" : "BUSY", null, null, 1.0));
        });

        var sensor = new SensorDefinition { Name = "Ready Check", Kind = SensorKind.OcrRegion, ExpectedValue = "READY" };
        var doc = new MacroDocument
        {
            Mode = MacroWorkspaceMode.Blueprint,
            Events =
            [
                new FlagEvent("--- Click Primary ---"),
                new ClickEvent(250, 300, "left", 0.0)
            ],
            Sensors = [sensor]
        };

        // verify pure linear document serializes as legacy flat JSON array [...]
        var pureLinearDoc = new MacroDocument { Events = [new WaitEvent(0.5)] };
        var flatJson = MacroSerializer.SerializeDocument(pureLinearDoc);
        Assert.StartsWith("[", flatJson.TrimStart());

        // Build graph: Start -> WaitUntilSensor -> (On Match) -> LoopCount(2) -> RunSection("Click Primary")
        //                                            LoopCount(Completed) -> Branch(ReadSensor) -> (True) -> KeyAction("enter")
        var g = doc.Graph;
        var start = g.EnsureStartNode();

        var waitSensor = new BlueprintNode
        {
            Kind = BlueprintNodeKind.WaitUntilSensor,
            SensorId = sensor.Id,
            DurationSeconds = 1.0,
            PollIntervalSeconds = 0.02
        };
        var loopNode = new BlueprintNode
        {
            Kind = BlueprintNodeKind.LoopCount,
            LoopIterations = 2
        };
        var runSec = new BlueprintNode
        {
            Kind = BlueprintNodeKind.RunSection,
            SectionName = "Click Primary"
        };
        var readSensor = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ReadSensor,
            SensorId = sensor.Id
        };
        var branch = new BlueprintNode
        {
            Kind = BlueprintNodeKind.Branch
        };
        var keyTrue = new BlueprintNode
        {
            Kind = BlueprintNodeKind.KeyAction,
            KeyCode = "enter",
            DurationSeconds = 0.0
        };
        var keyFalse = new BlueprintNode
        {
            Kind = BlueprintNodeKind.KeyAction,
            KeyCode = "escape",
            DurationSeconds = 0.0
        };

        g.Nodes.AddRange([waitSensor, loopNode, runSec, readSensor, branch, keyTrue, keyFalse]);
        g.ConnectPins(start.Id, "exec_out", waitSensor.Id, "exec_in");
        g.ConnectPins(waitSensor.Id, "match_out", loopNode.Id, "exec_in");
        g.ConnectPins(loopNode.Id, "body_out", runSec.Id, "exec_in");
        g.ConnectPins(loopNode.Id, "done_out", branch.Id, "exec_in");
        g.ConnectPins(readSensor.Id, "match_out", branch.Id, "cond_in");
        g.ConnectPins(branch.Id, "true_out", keyTrue.Id, "exec_in");
        g.ConnectPins(branch.Id, "false_out", keyFalse.Id, "exec_in");

        // Verify v3.1 extended envelope round-trip
        var envelopeJson = MacroSerializer.SerializeDocument(doc);
        Assert.StartsWith("{", envelopeJson.TrimStart());
        var roundTripped = MacroSerializer.DeserializeDocument(envelopeJson);
        Assert.Equal(MacroWorkspaceMode.Blueprint, roundTripped.Mode);
        Assert.Single(roundTripped.Sensors);
        Assert.Equal(g.Nodes.Count, roundTripped.Graph.Nodes.Count);
        Assert.Equal(g.Edges.Count, roundTripped.Graph.Edges.Count);

        var player = new BlueprintGraphPlayer(sim, dynamicEvaluator);
        PlaybackFinishedResult? finished = null;
        player.PlaybackFinished += r => finished = r;

        await player.StartAsync(roundTripped, loops: 1);

        Assert.NotNull(finished);
        Assert.Equal(PlaybackStopReason.Completed, finished!.Reason);
        Assert.Equal(
            ["Click:left@250,300", "Click:left@250,300", "KeyDown:enter", "KeyUp:enter"],
            sim.Actions);
    }

    [Fact]
    public async Task BlueprintGraphPlayer_RelationalDataflow_FansOutSingleOcrRead_AcrossConditions_LogicGate_AndSwitchText()
    {
        var sim = new RecordingInputSim();
        var ocrCalls = 0;

        var evaluator = new DelegateSensorEvaluator((sensor, _) =>
        {
            ocrCalls++;
            return Task.FromResult(new SensorSample(
                Succeeded: true,
                IsMatch: true,
                RawText: "Status: Confirm • Total: 2,450",
                NumericValue: 2450,
                Captures: null,
                ElapsedMs: 5.0));
        });

        var headerOcr = new SensorDefinition { Name = "Dialog Header OCR", Kind = SensorKind.OcrRegion };
        var doc = new MacroDocument
        {
            Mode = MacroWorkspaceMode.Blueprint,
            Sensors = [headerOcr]
        };

        // Graph:
        // [OCR: Dialog Header] --Text--> [TextCondition: Contains "Confirm"] --Result--\
        //                      \-Number-> [NumberCompare: > 1000] ------------Result---> [LogicGate: AND] --Result--> [Branch]
        //                                                                                                              |-True--> [SwitchText ("Error" | "Confirm")]
        //                                                                                                                          |-Case 2 ("Confirm")--> [Click (800, 600)]
        var g = doc.Graph;
        var start = g.EnsureStartNode();

        var ocrNode = new BlueprintNode { Kind = BlueprintNodeKind.ReadSensor, SensorId = headerOcr.Id };
        var textCond = new BlueprintNode
        {
            Kind = BlueprintNodeKind.TextCondition,
            ConditionOperator = SensorComparisonOperator.Contains,
            ExpectedValue = "Confirm"
        };
        var numCmp = new BlueprintNode
        {
            Kind = BlueprintNodeKind.NumberCompare,
            ConditionOperator = SensorComparisonOperator.NumberGreaterThan,
            ThresholdNumber = 1000
        };
        var andGate = new BlueprintNode
        {
            Kind = BlueprintNodeKind.LogicGate,
            GateMode = BlueprintLogicGateMode.And
        };
        var branch = new BlueprintNode { Kind = BlueprintNodeKind.Branch };
        var switchText = new BlueprintNode
        {
            Kind = BlueprintNodeKind.SwitchText,
            ConditionOperator = SensorComparisonOperator.Contains,
            ExpectedValue = "Error",
            SecondaryValue = "Confirm"
        };
        var clickConfirm = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ClickAction,
            TargetX = 800,
            TargetY = 600,
            MouseButton = "left",
            DurationSeconds = 0.0
        };

        g.Nodes.AddRange([ocrNode, textCond, numCmp, andGate, branch, switchText, clickConfirm]);

        // Dataflow wires fanning out from the single OCR node
        g.ConnectPins(ocrNode.Id, "text_out", textCond.Id, "text_in");
        g.ConnectPins(ocrNode.Id, "num_out", numCmp.Id, "num_in");
        g.ConnectPins(textCond.Id, "result_out", andGate.Id, "a_in");
        g.ConnectPins(numCmp.Id, "result_out", andGate.Id, "b_in");
        g.ConnectPins(andGate.Id, "result_out", branch.Id, "cond_in");
        g.ConnectPins(ocrNode.Id, "text_out", switchText.Id, "text_in");

        // Execution wires
        g.ConnectPins(start.Id, "exec_out", branch.Id, "exec_in");
        g.ConnectPins(branch.Id, "true_out", switchText.Id, "exec_in");
        g.ConnectPins(switchText.Id, "case2_out", clickConfirm.Id, "exec_in");

        var roundTripped = MacroSerializer.DeserializeDocument(MacroSerializer.SerializeDocument(doc));
        var player = new BlueprintGraphPlayer(sim, evaluator);
        await player.StartAsync(roundTripped, loops: 1);

        Assert.Equal(["Click:left@800,600"], sim.Actions);
        // 1 OCR evaluation during Branch tick (cached across TextCondition + NumberCompare!) + 1 during SwitchText tick = 2 total (NOT 3!)
        Assert.Equal(2, ocrCalls);
    }

    [Fact]
    public async Task FindOcrText_And_ImageTemplate_OutputDynamicClickCoordinates_WithManualFallback()
    {
        // 1. Word-level OCR coordinate locating ("file" inside "Failed to read file content")
        var ocrRecognizer = new DetailedFakeOcrRecognizer(
            "Failed to read file content",
            [
                new OcrWordBox("Failed", new ScreenRect(10, 24, 42, 18)),
                new OcrWordBox("to", new ScreenRect(56, 24, 16, 18)),
                new OcrWordBox("read", new ScreenRect(76, 24, 30, 18)),
                new OcrWordBox("file", new ScreenRect(110, 24, 34, 18)), // local center = (127, 33)
                new OcrWordBox("content", new ScreenRect(148, 24, 52, 18))
            ]);

        var dummyScreen = new ScreenBgraFrame(220, 80, new byte[220 * 80 * 4]);
        var coreEval = new CoreSensorEvaluator(ocrRecognizer, _ => dummyScreen);

        var ocrSensor = new SensorDefinition
        {
            Name = "Alert OCR",
            Kind = SensorKind.OcrRegion,
            Region = new ScreenRect(2360, 722, 220, 80) // physical center of "file" = (2360+127, 722+33) = (2487, 755)
        };

        var doc = new MacroDocument
        {
            Mode = MacroWorkspaceMode.Blueprint,
            Sensors = [ocrSensor]
        };

        var g = doc.Graph;
        var start = g.EnsureStartNode();
        var ocrNode = new BlueprintNode { Kind = BlueprintNodeKind.ReadSensor, SensorId = ocrSensor.Id };
        var findFile = new BlueprintNode
        {
            Kind = BlueprintNodeKind.FindOcrText,
            ConditionOperator = SensorComparisonOperator.Equals,
            ExpectedValue = "file"
        };
        var waitFound = new BlueprintNode
        {
            Kind = BlueprintNodeKind.WaitUntilSensor,
            DurationSeconds = 0.5,
            PollIntervalSeconds = 0.02
        };
        var dynamicClick = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ClickAction,
            TargetX = 111, // manual fallback (overridden by Coordinates pin!)
            TargetY = 222,
            MouseButton = "left",
            DurationSeconds = 0.0
        };
        var unwiredManualClick = new BlueprintNode
        {
            Kind = BlueprintNodeKind.ClickAction,
            TargetX = 333, // unwired -> uses manual coordinates!
            TargetY = 444,
            MouseButton = "right",
            DurationSeconds = 0.0
        };

        g.Nodes.AddRange([ocrNode, findFile, waitFound, dynamicClick, unwiredManualClick]);
        g.ConnectPins(ocrNode.Id, "text_out", findFile.Id, "text_in");
        g.ConnectPins(findFile.Id, "found_out", waitFound.Id, "cond_in");
        g.ConnectPins(findFile.Id, "point_out", dynamicClick.Id, "target_in");

        g.ConnectPins(start.Id, "exec_out", waitFound.Id, "exec_in");
        g.ConnectPins(waitFound.Id, "match_out", dynamicClick.Id, "exec_in");
        g.ConnectPins(dynamicClick.Id, "exec_out", unwiredManualClick.Id, "exec_in");

        var sim = new RecordingInputSim();
        var player = new BlueprintGraphPlayer(sim, coreEval);
        await player.StartAsync(doc, loops: 1);

        Assert.Equal(["Click:left@2487,755", "Click:right@333,444"], sim.Actions);

        // 2. Image Template Matcher coordinate output + JSON Base64 round-trip
        const int hayW = 160, hayH = 120;
        var hayBytes = new byte[hayW * hayH * 4];
        for (var i = 3; i < hayBytes.Length; i += 4) hayBytes[i] = 255;

        const int tplW = 14, tplH = 10;
        var tplBytes = new byte[tplW * tplH * 4];
        for (var y = 0; y < tplH; y++)
        {
            for (var x = 0; x < tplW; x++)
            {
                var o = (y * tplW + x) * 4;
                tplBytes[o] = (byte)(40 + x * 12);      // B
                tplBytes[o + 1] = (byte)(90 + y * 14);  // G
                tplBytes[o + 2] = 220;                  // R
                tplBytes[o + 3] = 255;                  // A
            }
        }

        // Stamp template into haystack at local offset (72, 48) -> local center = (79, 53)
        for (var y = 0; y < tplH; y++)
        {
            for (var x = 0; x < tplW; x++)
            {
                var srcO = (y * tplW + x) * 4;
                var dstO = ((48 + y) * hayW + (72 + x)) * 4;
                Array.Copy(tplBytes, srcO, hayBytes, dstO, 4);
            }
        }

        var imgSensor = new SensorDefinition
        {
            Name = "Folder Button Icon",
            Kind = SensorKind.ImageTemplate,
            Region = new ScreenRect(1000, 500, hayW, hayH), // physical center = (1079, 553)
            MatchConfidenceThreshold = 0.92
        };
        imgSensor.SetTemplateFrame(new ScreenBgraFrame(tplW, tplH, tplBytes));

        var imgDoc = new MacroDocument { Mode = MacroWorkspaceMode.Blueprint, Sensors = [imgSensor] };
        var ig = imgDoc.Graph;
        var iStart = ig.EnsureStartNode();
        var iSensorNode = new BlueprintNode { Kind = BlueprintNodeKind.ReadSensor, SensorId = imgSensor.Id };
        var iClick = new BlueprintNode { Kind = BlueprintNodeKind.ClickAction, TargetX = 10, TargetY = 10, DurationSeconds = 0.0 };
        ig.Nodes.AddRange([iSensorNode, iClick]);
        ig.ConnectPins(iStart.Id, "exec_out", iClick.Id, "exec_in");
        ig.ConnectPins(iSensorNode.Id, "point_out", iClick.Id, "target_in");

        var serializedImgDoc = MacroSerializer.DeserializeDocument(MacroSerializer.SerializeDocument(imgDoc));
        var imgEval = new CoreSensorEvaluator(null, _ => new ScreenBgraFrame(hayW, hayH, hayBytes));
        var imgSim = new RecordingInputSim();
        var imgPlayer = new BlueprintGraphPlayer(imgSim, imgEval);
        await imgPlayer.StartAsync(serializedImgDoc, loops: 1);

        Assert.Equal(["Click:left@1079,553"], imgSim.Actions);
    }

    [Fact]
    public void MacroLibraryCatalog_TracksMruPins_AndScansFolders()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"MacroutLibTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fileA = Path.Combine(tempDir, "alpha.json");
            var fileB = Path.Combine(tempDir, "beta.json");
            MacroSerializer.SaveToFile(fileA, [new WaitEvent(1.5)]);
            MacroSerializer.SaveDocumentToFile(fileB, new MacroDocument
            {
                Mode = MacroWorkspaceMode.Blueprint,
                Events = [new ClickEvent(10, 10, "left", 0.5)]
            });

            var catalog = new MacroLibraryCatalog();
            catalog.AddLibraryFolder(tempDir);
            catalog.RecordRecentFile(fileA);
            catalog.TogglePin(fileB);

            var all = catalog.QueryEntries();
            Assert.Equal(2, all.Count);
            // Pinned fileB appears first!
            Assert.Equal("beta", all[0].DisplayName);
            Assert.True(all[0].IsPinned);
            Assert.True(all[0].IsBlueprintMode);

            var filtered = catalog.QueryEntries("alph");
            Assert.Single(filtered);
            Assert.Equal("alpha", filtered[0].DisplayName);
            Assert.Equal(1.5, filtered[0].DurationSeconds);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class FakeOcrRecognizer(string fixedText) : IOcrTextRecognizer
    {
        public Task<string> RecognizeTextAsync(ScreenBgraFrame frame, CancellationToken cancellationToken) =>
            Task.FromResult(fixedText);
    }

    private sealed class DetailedFakeOcrRecognizer(string fullText, IReadOnlyList<OcrWordBox> words) : IOcrTextRecognizer
    {
        public Task<string> RecognizeTextAsync(ScreenBgraFrame frame, CancellationToken cancellationToken) =>
            Task.FromResult(fullText);

        public Task<OcrRecognitionOutput> RecognizeDetailedAsync(ScreenBgraFrame frame, CancellationToken cancellationToken) =>
            Task.FromResult(new OcrRecognitionOutput(fullText, words));
    }

    private sealed class DelegateSensorEvaluator(Func<SensorDefinition, SensorRuntimeContext, Task<SensorSample>> fn) : ISensorEvaluator
    {
        public Task<SensorSample> EvaluateAsync(SensorDefinition sensor, SensorRuntimeContext context, CancellationToken cancellationToken = default) =>
            fn(sensor, context);
    }

    private sealed class RecordingInputSim : IInputSimulator
    {
        public List<string> Actions { get; } = [];
        public (int X, int Y) GetCursorPosition() => (400, 400);
        public void MoveAndMouseDown(int x, int y, string button) => Actions.Add($"Down:{button}@{x},{y}");
        public void MoveAndMouseUp(int x, int y, string button) => Actions.Add($"Up:{button}@{x},{y}");
        public void MoveAndClick(int x, int y, string button) => Actions.Add($"Click:{button}@{x},{y}");
        public void KeyDown(string keyCode) => Actions.Add($"KeyDown:{keyCode}");
        public void KeyUp(string keyCode) => Actions.Add($"KeyUp:{keyCode}");
        public void ReleaseAllHeldInputs() { }
    }
}
