using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Modules;

/// <summary>
/// Finds the module a compilation belongs to and loads the packages it needs.
///
/// The model is Go's: a module is the directory tree under a <c>knot.mod</c>, a package is one
/// directory, and import paths are the module path plus the directory relative to the module root.
/// The package the program starts in is whatever the command line names (a bare <c>knot run
/// main.knot</c> compiles exactly that file); every other package is pulled in by following
/// <c>import</c> declarations and takes all <c>.knot</c> files of its directory.
/// </summary>
public static class ModuleLoader {
    public const string ModFileName = "knot.mod";

    /// <summary>Loads the given source files and everything they import.</summary>
    public static LoadResult Load(IEnumerable<string> paths, DiagnosticBag diagnostics, ParseCache? parseCache = null) {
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

        return Build(files, spelling, entryDir, diagnostics, null, result, parseCache);
    }

    /// <summary>
    /// Loads the files a caller already holds in memory (the language server compiles open
    /// buffers), following their imports from disk. The entry package is the directory of the
    /// first source; sources from other directories still act as buffers for their own package
    /// once an import reaches it.
    /// </summary>
    public static LoadResult LoadFromSources(IEnumerable<SourceFile> sources, DiagnosticBag diagnostics, ParseCache? parseCache = null) {
        var result = new LoadResult();
        var files = new List<string>();
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in sources) {
            string full;
            try {
                full = Path.GetFullPath(source.Path);
            } catch (Exception ex) {
                result.Errors.Add((source.Path, $"cannot use this path: {ex.Message}"));
                continue;
            }
            if (!files.Contains(full, StringComparer.OrdinalIgnoreCase)) files.Add(full);
            spelling[full] = source.Path;
            overrides[full] = source.Text;
        }
        if (result.Errors.Count > 0) return result;
        if (files.Count == 0) return result;       // nothing to compile is not an error here

        string entryDir = Path.GetDirectoryName(files[0])!;
        var entryFiles = files
            .Where(file => string.Equals(Path.GetDirectoryName(file), entryDir, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Build(entryFiles, spelling, entryDir, diagnostics, overrides, result, parseCache);
    }

    /// <summary>The import path of a directory: module path + path relative to the module root.</summary>
    public static string ImportPathFor(KnotModule module, string dir) {
        string relative = Path.GetRelativePath(module.Root, dir).Replace('\\', '/');
        if (relative == "." || relative.Length == 0) return module.Path;
        return module.Path + "/" + relative;
    }

    // --------------------------------------------------------------- the graph

    private static LoadResult Build(List<string> entryFiles, Dictionary<string, string> spelling, string entryDir,
        DiagnosticBag diagnostics, IReadOnlyDictionary<string, string>? overrides, LoadResult result, ParseCache? parseCache) {
        var module = FindModule(entryDir, result);
        if (module == null) return result;

        var graph = new PackageGraph(module);
        foreach (var (full, given) in spelling) graph.DisplayPaths[full] = given;

        var cache = new Dictionary<string, PackageUnit>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        var entry = LoadPackage(entryDir, entryFiles, isEntry: true, module, graph, cache, stack,
            diagnostics, overrides, result, parseCache);
        if (entry == null) return result;
        graph.EntryUnit = entry;
        if (result.Errors.Count == 0) result.Graph = graph;
        return result;
    }

    /// <summary>
    /// Loads one package: parses its files, then follows every import (depth first, so the result
    /// is in dependency order). A package is cached before its imports are followed, which is what
    /// makes a cycle visible instead of an infinite recursion.
    /// </summary>
    private static PackageUnit? LoadPackage(string dir, List<string>? explicitFiles, bool isEntry, KnotModule module,
        PackageGraph graph, Dictionary<string, PackageUnit> cache, List<string> stack,
        DiagnosticBag diagnostics, IReadOnlyDictionary<string, string>? overrides, LoadResult result,
        ParseCache? parseCache) {
        if (cache.TryGetValue(dir, out var cached)) return cached;

        var files = explicitFiles;
        if (files == null) {
            files = Directory.EnumerateFiles(dir, "*.knot", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var unit = new PackageUnit(dir, ImportPathFor(module, dir)) { IsEntry = isEntry };
        cache[dir] = unit;                       // visible to nested loads: cycles show up here
        stack.Add(unit.ImportPath);

        var parsedHere = new List<ParsedFile>();
        foreach (var file in files) {
            string? text = ReadSource(file, overrides, result);
            if (text == null) continue;
            unit.SourcePaths.Add(file);
            var parsed = parseCache != null
                ? parseCache.Parse(graph.Display(file), text, diagnostics)
                : Parser.Parse(graph.Display(file), text, diagnostics);
            if (parsed == null) continue;        // a file that could not be parsed at all
            parsedHere.Add(parsed);
            if (parsed.PackageName != null && unit.Name == null) unit.Name = parsed.PackageName;
            foreach (var import in parsed.Imports) unit.ImportDecls.Add((file, import));
        }
        unit.Name ??= "main";

        foreach (var (file, decl) in unit.ImportDecls) {
            var target = ResolveImport(unit, file, decl, module, graph, cache, stack, diagnostics, overrides, result, parseCache);
            if (target == null) continue;
            string binding = decl.Alias ?? target.Name ?? target.DefaultName;
            if (unit.Imports.Any(i => i.File == file && i.Binding == binding)) {
                result.Errors.Add((Location(graph, file, decl), $"'{binding}' is already the name of another import in this file (use an alias)"));
                continue;
            }
            unit.Imports.Add(new ResolvedImport(decl, file, target, binding));
        }

        stack.RemoveAt(stack.Count - 1);
        foreach (var parsed in parsedHere) result.Parsed.Add(parsed);
        graph.Order.Add(unit);
        return unit;
    }

    /// <summary>Follows one import declaration to the package it names.</summary>
    private static PackageUnit? ResolveImport(PackageUnit unit, string file, ImportDecl decl, KnotModule module,
        PackageGraph graph, Dictionary<string, PackageUnit> cache, List<string> stack,
        DiagnosticBag diagnostics, IReadOnlyDictionary<string, string>? overrides, LoadResult result,
        ParseCache? parseCache) {
        string where = Location(graph, file, decl);
        string importPath = decl.Path.TrimEnd('/');

        // 'std/...' is the standard library: it ships inside the compiler, so the module path rule
        // below does not apply and nothing is read from disk.
        if (Stdlib.Stdlib.IsStdPath(importPath)) {
            return LoadStdPackage(importPath, where, graph, cache, stack, diagnostics, result, parseCache);
        }

        string? relative;
        if (importPath == module.Path) {
            relative = ".";
        } else if (importPath.StartsWith(module.Path + "/", StringComparison.Ordinal)) {
            relative = importPath.Substring(module.Path.Length + 1);
        } else {
            result.Errors.Add((where,
                $"import path \"{decl.Path}\" must start with the module path \"{module.Path}\" (e.g. \"{module.Path}/shapes\")"));
            return null;
        }

        string depDir;
        try {
            depDir = Path.GetFullPath(Path.Combine(module.Root, relative));
        } catch (Exception ex) {
            result.Errors.Add((where, $"cannot resolve import path \"{decl.Path}\": {ex.Message}"));
            return null;
        }
        if (!Directory.Exists(depDir)) {
            result.Errors.Add((where, $"cannot find package \"{decl.Path}\": no directory {Display(depDir)}"));
            return null;
        }

        if (cache.TryGetValue(depDir, out var known)) {
            // a package still on the stack is an import cycle
            if (stack.Contains(known.ImportPath)) {
                int from = stack.IndexOf(known.ImportPath);
                var cycle = string.Join(" -> ", stack.Skip(from).Append(known.ImportPath));
                result.Errors.Add((where, $"import cycle: {cycle}"));
                return null;
            }
            return known;
        }

        if (!Directory.EnumerateFiles(depDir, "*.knot", SearchOption.TopDirectoryOnly).Any()) {
            result.Errors.Add((where, $"package \"{decl.Path}\" has no .knot files (looked in {Display(depDir)})"));
            return null;
        }
        return LoadPackage(depDir, null, isEntry: false, module, graph, cache, stack, diagnostics, overrides, result, parseCache);
    }

    /// <summary>
    /// Loads one standard library package. Its source is already in memory (it is embedded in the
    /// compiler), so this is the disk path of <see cref="LoadPackage"/> with the reading replaced
    /// by a lookup: the import path doubles as the package's directory, which is also the key the
    /// cache and the import-cycle check use.
    /// </summary>
    private static PackageUnit? LoadStdPackage(string importPath, string where, PackageGraph graph,
        Dictionary<string, PackageUnit> cache, List<string> stack, DiagnosticBag diagnostics,
        LoadResult result, ParseCache? parseCache) {
        if (cache.TryGetValue(importPath, out var known)) {
            if (stack.Contains(known.ImportPath)) {
                int from = stack.IndexOf(known.ImportPath);
                string cycle = string.Join(" -> ", stack.Skip(from).Append(known.ImportPath));
                result.Errors.Add((where, $"import cycle: {cycle}"));
                return null;
            }
            return known;
        }
        if (!Stdlib.Stdlib.TryGet(importPath, out var package)) {
            result.Errors.Add((where,
                $"no standard library package \"{importPath}\" (there is {Stdlib.Stdlib.Available()})"));
            return null;
        }

        var unit = new PackageUnit(importPath, importPath);
        cache[importPath] = unit;                // visible to nested loads: cycles show up here
        stack.Add(unit.ImportPath);
        string sourceFile = package.DisplayPath;
        graph.DisplayPaths[sourceFile] = sourceFile;
        unit.SourcePaths.Add(sourceFile);

        var parsedHere = new List<ParsedFile>();
        var parsed = parseCache != null
            ? parseCache.Parse(sourceFile, package.Source, diagnostics)
            : Parser.Parse(sourceFile, package.Source, diagnostics);
        if (parsed != null) {
            parsedHere.Add(parsed);
            if (parsed.PackageName != null) unit.Name = parsed.PackageName;
            foreach (var import in parsed.Imports) unit.ImportDecls.Add((sourceFile, import));
        }
        unit.Name ??= unit.DefaultName;

        foreach (var (fromFile, decl) in unit.ImportDecls) {
            var target = ResolveImport(unit, fromFile, decl, graph.Module, graph, cache, stack, diagnostics,
                overrides: null, result, parseCache);
            if (target == null) continue;
            string binding = decl.Alias ?? target.Name ?? target.DefaultName;
            unit.Imports.Add(new ResolvedImport(decl, fromFile, target, binding));
        }

        stack.RemoveAt(stack.Count - 1);
        foreach (var file in parsedHere) result.Parsed.Add(file);
        graph.Order.Add(unit);
        return unit;
    }

    private static string? ReadSource(string fullPath, IReadOnlyDictionary<string, string>? overrides, LoadResult result) {        if (overrides != null && overrides.TryGetValue(fullPath, out var text)) return text;
        try {
            return File.ReadAllText(fullPath);
        } catch (Exception ex) {
            result.Errors.Add((Display(fullPath), $"cannot read source file: {ex.Message}"));
            return null;
        }
    }

    private static string Location(PackageGraph graph, string file, ImportDecl decl) =>
        decl.Pos.Line > 0 ? $"{graph.Display(file)}:{decl.Pos.Line}:{decl.Pos.Column}" : graph.Display(file);

    // --------------------------------------------------------------- module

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

    /// <summary>
    /// How to print a path in a diagnostic: relative to the working directory when it is inside it,
    /// so golden test output stays portable.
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
}
