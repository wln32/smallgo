namespace Knot.Modules;

/// <summary>
/// Finds the module a compilation belongs to and turns the files it was given into packages.
///
/// The model is Go's: a module is the directory tree under a <c>knot.mod</c>, a package is one
/// directory, and import paths are the module path plus the directory relative to the module root.
/// Phase 1 (this file today) handles the entry package only; following <c>import</c> declarations
/// comes next and lives here too, so there is exactly one place that decides what gets loaded.
/// </summary>
public static class ModuleLoader {
    public const string ModFileName = "knot.mod";

    /// <summary>Loads the given source files and builds the package graph around them.</summary>
    public static LoadResult Load(IEnumerable<string> paths) {
        var result = new LoadResult();
        var files = new List<string>();
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in paths) {
            string full;
            try {
                full = Path.GetFullPath(path);
            } catch (Exception ex) {
                result.Errors.Add((path, $"cannot use this path: {ex.Message}"));
                continue;
            }
            if (!File.Exists(full)) {
                result.Errors.Add((path, "no such file"));
                continue;
            }
            files.Add(full);
            spelling[full] = path;                 // print it the way the user wrote it
        }
        if (result.Errors.Count > 0) return result;
        if (files.Count == 0) {
            result.Errors.Add((".", "no source files given"));
            return result;
        }

        string entryDir = Path.GetDirectoryName(files[0])!;
        foreach (var file in files) {
            string dir = Path.GetDirectoryName(file)!;
            if (string.Equals(dir, entryDir, StringComparison.OrdinalIgnoreCase)) continue;
            result.Errors.Add((spelling[file],
                $"this file is in '{Display(dir)}', but '{spelling[files[0]]}' is in '{Display(entryDir)}': a package is one directory"));
        }
        if (result.Errors.Count > 0) return result;

        var module = FindModule(entryDir, result);
        if (module == null) return result;

        var graph = new PackageGraph(module);
        var unit = new PackageUnit(entryDir, ImportPathFor(module, entryDir));
        unit.SourcePaths.AddRange(files);
        graph.Order.Add(unit);
        foreach (var (full, given) in spelling) graph.DisplayPaths[full] = given;
        result.Graph = graph;
        return result;
    }

    /// <summary>The import path of a directory: module path + path relative to the module root.</summary>
    public static string ImportPathFor(KnotModule module, string dir) {
        string relative = Path.GetRelativePath(module.Root, dir).Replace('\\', '/');
        if (relative == "." || relative.Length == 0) return module.Path;
        return module.Path + "/" + relative;
    }

    /// <summary>
    /// How to print a path in a diagnostic: relative to the working directory when that is shorter
    /// than an absolute path, so golden test output stays portable.
    /// </summary>
    private static string Display(string fullPath) {
        try {
            string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), fullPath).Replace('\\', '/');
            if (!relative.StartsWith("..", StringComparison.Ordinal)) return relative;
        } catch (Exception) {
            // fall through to the absolute path
        }
        return fullPath;
    }

    /// <summary>
    /// Walks up from <paramref name="startDir"/> looking for <c>knot.mod</c>. Without one, the
    /// directory itself is the module root and its name stands in for the module path, so a
    /// throwaway directory of <c>.knot</c> files still compiles.
    /// </summary>
    private static KnotModule? FindModule(string startDir, LoadResult result) {
        var dir = new DirectoryInfo(startDir);
        while (dir != null) {
            string candidate = Path.Combine(dir.FullName, ModFileName);
            if (File.Exists(candidate)) {
                string? modulePath = ParseModFile(candidate, result);
                return modulePath == null ? null : new KnotModule(dir.FullName, modulePath, hasModFile: true);
            }
            dir = dir.Parent;
        }
        string name = Path.GetFileName(startDir.TrimEnd('\\', '/'));
        if (name.Length == 0) name = "app";
        return new KnotModule(startDir, name, hasModFile: false);
    }

    /// <summary>Reads <c>module &lt;path&gt;</c> out of a knot.mod. Returns null after reporting.</summary>
    private static string? ParseModFile(string path, LoadResult result) {
        string[] lines;
        try {
            lines = File.ReadAllLines(path);
        } catch (Exception ex) {
            result.Errors.Add((Display(path), $"cannot read knot.mod: {ex.Message}"));
            return null;
        }

        string? modulePath = null;
        for (int i = 0; i < lines.Length; i++) {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#')) continue;
            string where = $"{Display(path)}:{i + 1}";
            if (!line.StartsWith("module ", StringComparison.Ordinal) && line != "module") {
                result.Errors.Add((where, $"unknown directive in knot.mod: '{line}' (expected 'module <path>')"));
                return null;
            }
            modulePath = line.Length > 6 ? line.Substring(6).Trim() : "";
            if (modulePath.Length == 0) {
                result.Errors.Add((where, "'module' needs a module path, e.g. 'module app'"));
                return null;
            }
            if (modulePath.Any(char.IsWhiteSpace)) {
                result.Errors.Add((where, $"the module path '{modulePath}' cannot contain spaces"));
                return null;
            }
        }

        if (modulePath == null) {
            result.Errors.Add((Display(path), "knot.mod has no 'module <path>' line"));
            return null;
        }
        return modulePath.TrimEnd('/');
    }
}
