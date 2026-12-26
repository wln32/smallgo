using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Knot.Stdlib;

/// <summary>
/// The standard library: Knot source, shipped inside the compiler.
///
/// It is written in the language it serves and compiled like any other package, which is the point:
/// the interpreter and the C++ backend run the *same* code, so a standard library function cannot
/// make the two disagree. Only what the language cannot express at all (a square root, a file)
/// drops to a native primitive, and the differential tester watches those.
///
/// The sources live in <c>Compiler/Stdlib/std/*.knot</c> as real files - readable and diffable -
/// and are embedded as resources, so an installed compiler needs nothing beside its executable.
/// An import path of <c>std/name</c> names the package <c>name</c>.
/// </summary>
public static class Stdlib {
    /// <summary>The reserved prefix of a standard library import path.</summary>
    public const string Prefix = "std/";

    private const string ResourcePrefix = "Knot.Stdlib.";

    /// <summary>One package: where it is imported from, what to print, and its source.</summary>
    public sealed record Package(string ImportPath, string DisplayPath, string Source);

    private static readonly IReadOnlyList<Package> All = Load();
    private static readonly Dictionary<string, Package> ByPath =
        All.ToDictionary(p => p.ImportPath, StringComparer.Ordinal);

    /// <summary>Every standard library package, in name order.</summary>
    public static IReadOnlyList<Package> Packages => All;

    /// <summary>True when an import path is in the standard library's reserved namespace.</summary>
    public static bool IsStdPath(string importPath) =>
        importPath.StartsWith(Prefix, StringComparison.Ordinal) && importPath.Length > Prefix.Length;

    public static bool TryGet(string importPath, out Package package) => ByPath.TryGetValue(importPath, out package!);

    /// <summary>
    /// Where a standard library source can be read as a real file, for the editor: a jump to a
    /// definition has to land somewhere the client can open, and an embedded resource is not a
    /// file. The sources are written once into a cache directory named after a hash of their
    /// contents, so an upgrade replaces them and nothing stale is left behind. Null when the file
    /// is not part of the standard library, or when there is nowhere to write.
    /// </summary>
    public static string? PathOnDisk(string displayPath) {
        var written = OnDisk();
        return written != null && written.TryGetValue(displayPath, out string? path) ? path : null;
    }

    /// <summary>
    /// The display path ('std/list/list.knot') of one of the files written out for the editor, or
    /// null when the path is not one of them. The editor can only open files, so a jump into the
    /// standard library lands on that copy; the language server needs to recognise it, both to
    /// answer questions asked inside it and to keep it out of the program being compiled - the
    /// copy is a convenience for the editor, not a source file of anybody's module.
    /// </summary>
    public static string? DisplayPathOf(string path) {
        if (path.Length == 0) return null;
        string full;
        try {
            full = Path.GetFullPath(path);
        } catch (Exception) {
            return null;
        }
        return ByDiskPath() is { } map && map.TryGetValue(full, out string? display) ? display : null;
    }

    private static Dictionary<string, string>? _byDiskPath;

    /// <summary>Written copy's full path → display path, built once per process.</summary>
    private static Dictionary<string, string>? ByDiskPath() {
        lock (OnDiskLock) {
            if (_byDiskPath != null) return _byDiskPath;
            var written = OnDisk();
            if (written == null) return null;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in written) {
                try {
                    map[Path.GetFullPath(entry.Value)] = entry.Key;
                } catch (Exception) {
                    // an unwritable temp directory is already handled by OnDisk
                }
            }
            _byDiskPath = map;
            return map;
        }
    }

    private static Dictionary<string, string>? _onDisk;
    private static readonly object OnDiskLock = new();

    private static Dictionary<string, string>? OnDisk() {
        lock (OnDiskLock) {
            if (_onDisk != null) return _onDisk;
            try {
                string hash = ContentHash();
                string root = Path.Combine(Path.GetTempPath(), "knot-stdlib", hash);
                var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var utf8 = new UTF8Encoding(false);
                foreach (var package in All) {
                    string target = Path.Combine(root,
                        package.DisplayPath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (!File.Exists(target) || File.ReadAllText(target, utf8) != package.Source) {
                        File.WriteAllText(target, package.Source, utf8);
                    }
                    written[package.DisplayPath] = target;
                }
                _onDisk = written;
                return written;
            } catch (Exception) {
                return null;      // no writable temp directory: the editor simply cannot jump in
            }
        }
    }

    /// <summary>A short hash of every package's text: the directory name these files live under.</summary>
    private static string ContentHash() {
        using var sha = SHA256.Create();
        var bytes = new List<byte>();
        foreach (var package in All) {
            bytes.AddRange(Encoding.UTF8.GetBytes(package.ImportPath));
            bytes.AddRange(Encoding.UTF8.GetBytes(package.Source));
        }
        return Convert.ToHexString(sha.ComputeHash(bytes.ToArray()), 0, 6).ToLowerInvariant();
    }

    /// <summary>The package names, for the error a wrong import path deserves.</summary>
    public static string Available() => string.Join(", ", All.Select(p => $"\"{p.ImportPath}\""));

    private static IReadOnlyList<Package> Load() {
        var assembly = typeof(Stdlib).Assembly;
        var packages = new List<Package>();
        foreach (string resource in assembly.GetManifestResourceNames()) {
            // Knot.Stdlib.<name>.knot: the package is the file name
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            if (!resource.EndsWith(".knot", StringComparison.Ordinal)) continue;
            string name = resource.Substring(ResourcePrefix.Length, resource.Length - ResourcePrefix.Length - 5);
            if (name.Length == 0) continue;
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream == null) continue;
            using var reader = new StreamReader(stream);
            // one directory per package, as in any module: 'std/strings' holds 'std/strings.knot'
            string importPath = Prefix + name;
            packages.Add(new Package(importPath, importPath + "/" + name + ".knot", reader.ReadToEnd()));
        }
        packages.Sort((a, b) => string.CompareOrdinal(a.ImportPath, b.ImportPath));
        return packages;
    }
}
