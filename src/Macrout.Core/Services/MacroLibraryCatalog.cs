using Macrout.Core.Serialization;

namespace Macrout.Core.Services;

public sealed record MacroLibraryEntry(
    string FilePath,
    string DisplayName,
    bool IsPinned,
    bool IsRecent,
    int EventCount,
    double DurationSeconds,
    bool IsBlueprintMode,
    DateTime LastModifiedUtc);

/// <summary>
/// Manages recent macro MRU history, pinned favorites, and watched library directories.
/// </summary>
public sealed class MacroLibraryCatalog
{
    private readonly List<string> _recentFiles = [];
    private readonly HashSet<string> _pinnedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _libraryFolders = [];

    public int MaxRecentCount { get; init; } = 20;

    public IReadOnlyList<string> RecentFiles => _recentFiles;

    public IReadOnlyCollection<string> PinnedFiles => _pinnedFiles;

    public IReadOnlyList<string> LibraryFolders => _libraryFolders;

    public void LoadState(
        IEnumerable<string>? recentFiles,
        IEnumerable<string>? pinnedFiles,
        IEnumerable<string>? libraryFolders)
    {
        _recentFiles.Clear();
        _pinnedFiles.Clear();
        _libraryFolders.Clear();

        if (pinnedFiles is not null)
        {
            foreach (var p in pinnedFiles)
            {
                var norm = NormalizePath(p);
                if (norm is not null) _pinnedFiles.Add(norm);
            }
        }

        if (recentFiles is not null)
        {
            foreach (var r in recentFiles)
            {
                var norm = NormalizePath(r);
                if (norm is not null && !_recentFiles.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    _recentFiles.Add(norm);
                    if (_recentFiles.Count >= MaxRecentCount) break;
                }
            }
        }

        if (libraryFolders is not null)
        {
            foreach (var f in libraryFolders)
            {
                var norm = NormalizePath(f);
                if (norm is not null && !_libraryFolders.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    _libraryFolders.Add(norm);
                }
            }
        }
    }

    public void RecordRecentFile(string filePath)
    {
        var norm = NormalizePath(filePath);
        if (norm is null)
        {
            return;
        }

        _recentFiles.RemoveAll(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
        _recentFiles.Insert(0, norm);

        while (_recentFiles.Count > MaxRecentCount)
        {
            _recentFiles.RemoveAt(_recentFiles.Count - 1);
        }
    }

    public bool TogglePin(string filePath)
    {
        var norm = NormalizePath(filePath);
        if (norm is null)
        {
            return false;
        }

        if (!_pinnedFiles.Add(norm))
        {
            _pinnedFiles.Remove(norm);
            return false;
        }

        return true;
    }

    public bool AddLibraryFolder(string folderPath)
    {
        var norm = NormalizePath(folderPath);
        if (norm is null || _libraryFolders.Contains(norm, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        _libraryFolders.Add(norm);
        return true;
    }

    public bool RemoveLibraryFolder(string folderPath)
    {
        var norm = NormalizePath(folderPath);
        if (norm is null)
        {
            return false;
        }

        return _libraryFolders.RemoveAll(f => string.Equals(f, norm, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public int PruneMissingFiles()
    {
        var removed = _recentFiles.RemoveAll(p => !File.Exists(p));
        var missingPins = _pinnedFiles.Where(p => !File.Exists(p)).ToList();
        foreach (var mp in missingPins)
        {
            _pinnedFiles.Remove(mp);
            removed++;
        }
        return removed;
    }

    public IReadOnlyList<MacroLibraryEntry> QueryEntries(string? searchQuery = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<MacroLibraryEntry>();
        var filter = searchQuery?.Trim();

        void TryAddCandidate(string candidatePath, bool isRecent)
        {
            var norm = NormalizePath(candidatePath);
            if (norm is null || !seen.Add(norm) || !File.Exists(norm))
            {
                return;
            }

            var displayName = Path.GetFileNameWithoutExtension(norm);
            if (!string.IsNullOrEmpty(filter) &&
                !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !norm.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var isPinned = _pinnedFiles.Contains(norm);
            var (count, duration, isBlueprint) = InspectMacroMetadataSafe(norm);
            var lastWrite = File.GetLastWriteTimeUtc(norm);

            entries.Add(new MacroLibraryEntry(
                FilePath: norm,
                DisplayName: displayName,
                IsPinned: isPinned,
                IsRecent: isRecent,
                EventCount: count,
                DurationSeconds: duration,
                IsBlueprintMode: isBlueprint,
                LastModifiedUtc: lastWrite));
        }

        foreach (var pin in _pinnedFiles)
        {
            TryAddCandidate(pin, isRecent: _recentFiles.Contains(pin, StringComparer.OrdinalIgnoreCase));
        }

        foreach (var rec in _recentFiles)
        {
            TryAddCandidate(rec, isRecent: true);
        }

        foreach (var folder in _libraryFolders)
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            try
            {
                foreach (var jsonFile in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
                {
                    TryAddCandidate(jsonFile, isRecent: false);
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return entries
            .OrderByDescending(e => e.IsPinned)
            .ThenByDescending(e => e.IsRecent)
            .ThenByDescending(e => e.LastModifiedUtc)
            .ToList();
    }

    private static (int EventCount, double DurationSeconds, bool IsBlueprint) InspectMacroMetadataSafe(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length > 5 * 1024 * 1024)
            {
                return (0, 0.0, false);
            }

            var json = File.ReadAllText(filePath);
            var doc = MacroSerializer.DeserializeDocument(json);
            var duration = doc.Events.Sum(e => Math.Max(0.0, e.DelaySeconds));
            var isBp = doc.Mode == Models.MacroWorkspaceMode.Blueprint ||
                       (doc.Graph?.Nodes.Count > 0);
            return (doc.Events.Count, duration, isBp);
        }
        catch
        {
            return (0, 0.0, false);
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return null;
        }
    }
}
