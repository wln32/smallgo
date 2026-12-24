namespace SmallGo.Lsp;

/// <summary>
/// The files the language server knows about: the open documents (their buffer text, which may
/// differ from disk) plus every <c>.sg</c> file found in the workspace. A compilation always runs
/// over the whole program, because SmallGo files are one package.
/// </summary>
public sealed class DocumentStore {
    private readonly Dictionary<string, string> _open = new();      // full path → buffer text
    private readonly List<string> _workspace = new();               // full paths of .sg files on disk
    private readonly List<string> _order = new();                   // stable compile order

    public IReadOnlyCollection<string> OpenPaths => _open.Keys;
    public IReadOnlyCollection<string> WorkspacePaths => _workspace;

    /// <summary>Scans a workspace folder for SmallGo sources.</summary>
    public void SetWorkspace(string? root) {
        _workspace.Clear();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

        try {
            foreach (var path in Directory.EnumerateFiles(root, "*.sg", SearchOption.AllDirectories)) {
                string full = Path.GetFullPath(path);
                // skip build output and VCS directories
                if (full.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    full.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    full.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    full.Contains($"{Path.DirectorySeparatorChar}.vs{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }
                _workspace.Add(full);
            }
        } catch (Exception) {
            // an unreadable workspace folder simply means fewer files; never fatal for the server
        }
        _workspace.Sort(StringComparer.OrdinalIgnoreCase);
        RebuildOrder();
    }

    public void Open(string path, string text) {
        _open[Path.GetFullPath(path)] = text;
        RebuildOrder();
    }

    public void Change(string path, string text) {
        _open[Path.GetFullPath(path)] = text;
    }

    public void Close(string path) {
        _open.Remove(Path.GetFullPath(path));
        RebuildOrder();
    }

    private void RebuildOrder() {
        _order.Clear();
        foreach (var path in _workspace) _order.Add(path);
        foreach (var path in _open.Keys) {
            if (!_order.Contains(path)) _order.Add(path);
        }
    }

    /// <summary>
    /// The sources for one compilation: open buffers win over disk. Files that disappeared
    /// (closed and deleted) are dropped instead of failing the whole compile.
    /// </summary>
    public List<SourceFile> Snapshot() {
        var sources = new List<SourceFile>();
        foreach (var path in _order) {
            if (_open.TryGetValue(path, out var text)) {
                sources.Add(new SourceFile(path, text));
                continue;
            }
            try {
                sources.Add(new SourceFile(path, File.ReadAllText(path)));
            } catch (Exception) {
                // file vanished between scan and read: ignore it
            }
        }
        return sources;
    }

    public string? TextOf(string path) =>
        _open.TryGetValue(Path.GetFullPath(path), out var text) ? text : null;
}
