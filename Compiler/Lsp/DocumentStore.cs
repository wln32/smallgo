namespace Knot.Lsp;

/// <summary>
/// The files the language server knows about. Knot has no packages: the files handed to the
/// compiler are one program. By default the program is "the folder of the file you are editing
/// plus every open buffer" — that keeps a repository with many independent examples working.
/// Set the scope to <c>folder</c> to compile the whole workspace as one program instead.
/// </summary>
public sealed class DocumentStore {
    private readonly Dictionary<string, string> _open = new();      // full path → buffer text
    private readonly List<string> _workspace = new();               // full paths of .knot files on disk
    private readonly List<string> _order = new();                   // stable compile order
    private string _scope = "directory";

    public IReadOnlyCollection<string> OpenPaths => _open.Keys;
    public IReadOnlyCollection<string> WorkspacePaths => _workspace;

    /// <summary>
    /// What counts as one program: "directory" (default — the document's folder plus open buffers,
    /// and everything the imports pull in), "folder" (the whole workspace) or "file" (only the
    /// document itself).
    /// </summary>
    public string Scope {
        get => _scope;
        set => _scope = value switch {
            "folder" => "folder",
            "file" => "file",
            _ => "directory",
        };
    }

    /// <summary>Scans a workspace folder for Knot sources.</summary>
    public void SetWorkspace(string? root) {
        _workspace.Clear();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

        try {
            foreach (var path in Directory.EnumerateFiles(root, "*.knot", SearchOption.AllDirectories)) {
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

    /// <summary>True when the server holds a buffer for this file (it was opened in the editor).</summary>
    public bool IsOpen(string path) => _open.ContainsKey(Path.GetFullPath(path));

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
    /// The files that form one program, given the document being worked on: its directory (or the
    /// whole workspace in "folder" scope) plus every open buffer. In "file" scope only the document
    /// itself is compiled — which is what a directory of unrelated snippets (a folder of test
    /// cases) needs, since there every file declares its own <c>main</c>.
    ///
    /// A folder that is not inside a module (no <c>knot.mod</c> above it) is such a folder of loose
    /// files, and is treated that way without being asked: there is no way for one of its files to
    /// import another, so nothing links them. Compiling them as one program reported every name
    /// they share as a duplicate — 50 test cases in one directory buried the one error the editor
    /// was being used to see. Inside a module a directory is one package, so its files are one
    /// program, exactly as the compiler itself has it.
    /// </summary>
    public List<string> ProgramPaths(string? activePath) {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path) {
            string full = Path.GetFullPath(path);
            // a copy of a standard library package the compiler wrote out for the editor is not a
            // source file: the real one is embedded in the compiler, and compiling both would
            // declare the package twice
            if (Knot.Stdlib.Stdlib.DisplayPathOf(full) != null) return;
            if (seen.Add(full)) paths.Add(full);
        }

        if (_scope == "file") {
            if (!string.IsNullOrEmpty(activePath)) Add(activePath);
            return paths;
        }

        if (_scope == "folder") {
            foreach (var path in _workspace) Add(path);
        } else if (!string.IsNullOrEmpty(activePath)) {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(activePath));
            if (directory != null && Directory.Exists(directory)) {
                if (!InModule(directory)) {
                    // loose files: the document is the whole program, and no other buffer joins it
                    Add(activePath);
                    return paths;
                }
                try {
                    var siblings = Directory.EnumerateFiles(directory, "*.knot", SearchOption.TopDirectoryOnly).ToList();
                    siblings.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (var path in siblings) Add(path);
                } catch (Exception) {
                    // an unreadable folder leaves just the open documents
                }
            }
        }

        var open = _open.Keys.ToList();
        open.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var path in open) Add(path);
        return paths;
    }

    private readonly Dictionary<string, bool> _moduleOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when a <c>knot.mod</c> sits in this directory or any directory above it.</summary>
    private bool InModule(string directory) {
        if (_moduleOf.TryGetValue(directory, out bool known)) return known;
        bool found = false;
        try {
            for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent) {
                if (File.Exists(Path.Combine(dir.FullName, "knot.mod"))) {
                    found = true;
                    break;
                }
            }
        } catch (Exception) {
            // an unreadable path is not inside a module as far as the editor is concerned
        }
        _moduleOf[directory] = found;
        return found;
    }

    /// <summary>The sources for one compilation: open buffers win over disk.</summary>
    public List<SourceFile> Snapshot(string? activePath) {
        var sources = new List<SourceFile>();
        foreach (var path in ProgramPaths(activePath)) {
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
