using System.Security.Cryptography;
using System.Text;

namespace Knot.Lsp;

/// <summary>
/// Remembers recent compile results and hands one back when nothing it was built from changed.
///
/// The check is cheap on purpose: a file that is open in the editor is compared by the hash of its
/// buffer, a file on disk by its size and modification time — so a program nobody touched costs a
/// few stats instead of a full parse, comptime expansion and type check. That is what makes
/// switching between two tabs, or saving without editing, free.
/// </summary>
public sealed class CompilationCache {
    private sealed class Entry {
        public string ActivePath = "";
        public Compilation Compilation = null!;

        /// <summary>Every source file the compile read: path → stamp (buffer hash or size:mtime).</summary>
        public Dictionary<string, string> Stamps = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The directories the program's packages live in, so new or deleted files show up.</summary>
        public List<string> Directories = new();

        /// <summary>The module file (knot.mod) and its stamp, kept out of the per-directory file sets.</summary>
        public string? ModuleFile;
        public string? ModuleStamp;
    }

    private const int MaxEntries = 4;

    private readonly List<Entry> _entries = new();          // most recently used first
    private readonly DocumentStore _documents;

    public CompilationCache(DocumentStore documents) {
        _documents = documents;
    }

    public int Hits { get; private set; }
    public int Misses { get; private set; }

    /// <summary>
    /// The compile result for this program, if an identical program was compiled before. Returns
    /// null when anything changed — the caller then compiles and calls <see cref="Remember"/>.
    /// </summary>
    public Compilation? TryGet(string? activePath, Action<string>? log = null) {
        if (activePath == null) return null;
        string full = Normalize(activePath);
        for (int i = 0; i < _entries.Count; i++) {
            var entry = _entries[i];
            if (!string.Equals(entry.ActivePath, full, StringComparison.OrdinalIgnoreCase)) continue;
            string? invalid = WhyInvalid(entry);
            if (invalid != null) {
                log?.Invoke($"cached compile dropped: {invalid}");
                _entries.RemoveAt(i);
                break;
            }
            if (i > 0) {                       // move to the front
                _entries.RemoveAt(i);
                _entries.Insert(0, entry);
            }
            Hits++;
            return entry.Compilation;
        }
        Misses++;
        return null;
    }

    /// <summary>Records a compile result so the next identical request can reuse it.</summary>
    public void Remember(string? activePath, Compilation compilation) {
        if (activePath == null) return;
        string full = Normalize(activePath);

        var entry = new Entry { ActivePath = full, Compilation = compilation };
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? moduleRoot = compilation.Packages?.Module.Root;

        // every source file the compiler actually read: the entry package and every imported one.
        // Files of an imported package are reported relative to the module root, so they have to be
        // resolved against it rather than against the working directory.
        foreach (var file in compilation.Parsed) {
            string path = Resolve(file.Path, moduleRoot);
            if (Stamp(path) is not { } stamp) continue;
            entry.Stamps[path] = stamp;
            if (Path.GetDirectoryName(path) is { } directory) directories.Add(directory);
        }
        entry.Directories.AddRange(directories);

        if (compilation.Packages?.Module.HasModFile == true && moduleRoot != null) {
            string moduleFile = Normalize(Path.Combine(moduleRoot, "knot.mod"));
            if (Stamp(moduleFile) is { } moduleStamp) {
                entry.ModuleFile = moduleFile;
                entry.ModuleStamp = moduleStamp;
            }
        }

        _entries.RemoveAll(e => string.Equals(e.ActivePath, full, StringComparison.OrdinalIgnoreCase));
        _entries.Insert(0, entry);
        if (_entries.Count > MaxEntries) _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
    }

    public void Clear() => _entries.Clear();

    // ---- validity ----------------------------------------------------------------------

    /// <summary>Null when the entry can still be used, else the reason it cannot (for the log).</summary>
    private string? WhyInvalid(Entry entry) {
        // 1. every package directory must hold exactly the files it held, unchanged
        foreach (var directory in entry.Directories) {
            List<string> present;
            try {
                present = Directory.EnumerateFiles(directory, "*.knot", SearchOption.TopDirectoryOnly)
                    .Select(Normalize)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            } catch (Exception ex) {
                return $"{directory} cannot be read ({ex.Message})";
            }

            var recorded = entry.Stamps.Keys
                .Where(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (!recorded.SequenceEqual(present, StringComparer.OrdinalIgnoreCase)) {
                return $"the files of {directory} changed";
            }

            foreach (var path in present) {
                string? stamp = Stamp(path);
                if (stamp != entry.Stamps[path]) return $"{path} changed";
            }
        }

        // 2. and the module file (if any) must be untouched
        if (entry.ModuleFile != null && Stamp(entry.ModuleFile) != entry.ModuleStamp) {
            return $"{entry.ModuleFile} changed";
        }
        return null;
    }

    /// <summary>An absolute path for a file of a compilation (imported files are module-relative).</summary>
    private static string Resolve(string path, string? moduleRoot) {
        if (Path.IsPathRooted(path) || moduleRoot == null) return Normalize(path);
        try {
            return Path.GetFullPath(Path.Combine(moduleRoot, path));
        } catch (Exception) {
            return Normalize(path);
        }
    }

    /// <summary>
    /// A value that changes when the file's content changes: the buffer hash for an open document
    /// (the server has the text, so nothing is read), else size and modification time.
    /// </summary>
    private string? Stamp(string path) {
        string? buffer = _documents.TextOf(path);
        if (buffer != null) {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(buffer));
            return "buf:" + Convert.ToHexString(hash);
        }
        try {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return $"disk:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        } catch (Exception) {
            return null;
        }
    }

    private static string Normalize(string path) {
        try {
            return Path.GetFullPath(path);
        } catch (Exception) {
            return path;
        }
    }
}
