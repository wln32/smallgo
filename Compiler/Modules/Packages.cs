using Knot.Syntax;

namespace Knot.Modules;

/// <summary>
/// A module: the directory tree rooted at a <c>knot.mod</c> file. Import paths are relative to
/// this root and start with the module path (<c>module app</c> → <c>import "app/shapes"</c>).
/// </summary>
public sealed class KnotModule {
    /// <summary>Directory that holds <c>knot.mod</c> (or the fallback root when there is none).</summary>
    public string Root { get; }

    /// <summary>The module path from <c>module app</c>.</summary>
    public string Path { get; }

    /// <summary>True when a real <c>knot.mod</c> was found (false = inferred from a directory).</summary>
    public bool HasModFile { get; }

    public KnotModule(string root, string path, bool hasModFile) {
        Root = root;
        Path = path;
        HasModFile = hasModFile;
    }
}

/// <summary>
/// One package: a directory, its files and the name it declares. One directory is one package —
/// the model Go uses, and the reason a package needs no registry of its own.
/// </summary>
public sealed class PackageUnit {
    /// <summary>Absolute directory of the package.</summary>
    public string Dir { get; }

    /// <summary>Import path: module path plus the directory relative to the module root.</summary>
    public string ImportPath { get; }

    /// <summary>Package name: what files declare, or the name it is referred to by otherwise.</summary>
    public string? Name { get; set; }

    /// <summary>The package the program starts in (given on the command line, not imported).</summary>
    public bool IsEntry { get; set; }

    /// <summary>Source files of the package (absolute paths), in the order they are compiled.</summary>
    public List<string> SourcePaths { get; } = new();

    /// <summary>Import declarations the files of this package write, in source order.</summary>
    public List<(string File, ImportDecl Decl)> ImportDecls { get; } = new();

    /// <summary>Resolved imports: which package each declaration ended up naming.</summary>
    public List<ResolvedImport> Imports { get; } = new();

    public PackageUnit(string dir, string importPath) {
        Dir = dir;
        ImportPath = importPath;
    }

    /// <summary>The directory's own name: what a package is called when its files say nothing.</summary>
    public string DefaultName => System.IO.Path.GetFileName(Dir.TrimEnd('\\', '/'));

    /// <summary>The imports one file writes (imports are file-scoped, like in Go).</summary>
    public IEnumerable<ResolvedImport> ImportsOf(string file) =>
        Imports.Where(i => string.Equals(i.File, file, StringComparison.OrdinalIgnoreCase));
}

/// <summary>An import that was followed to a real package.</summary>
public sealed class ResolvedImport {
    /// <summary>The declaration as written: import path, alias, position.</summary>
    public ImportDecl Decl { get; }

    /// <summary>The file that writes it.</summary>
    public string File { get; }

    /// <summary>The package it names.</summary>
    public PackageUnit Target { get; }

    /// <summary>Name qualified access uses: the alias, else the target's package name.</summary>
    public string Binding { get; }

    /// <summary>Set by the checker once the binding is actually used (for the unused-import warning).</summary>
    public bool Used { get; set; }

    public ResolvedImport(ImportDecl decl, string file, PackageUnit target, string binding) {
        Decl = decl;
        File = file;
        Target = target;
        Binding = binding;
    }
}

/// <summary>The module together with the packages that make it up, dependencies first.</summary>
public sealed class PackageGraph {
    public KnotModule Module { get; }

    /// <summary>Packages in load order: every import comes before the package that imports it.</summary>
    public List<PackageUnit> Order { get; } = new();

    /// <summary>The package the program starts in.</summary>
    public PackageUnit? EntryUnit { get; set; }

    public PackageUnit? Entry => EntryUnit ?? (Order.Count > 0 ? Order[^1] : null);

    /// <summary>
    /// Full path → the path to print for it. Files named on the command line keep their own
    /// spelling, so diagnostics read the way the user typed them; discovered files are printed
    /// relative to the module root.
    /// </summary>
    public Dictionary<string, string> DisplayPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public PackageGraph(KnotModule module) {
        Module = module;
    }

    /// <summary>The path to report for a file of this module.</summary>
    public string Display(string fullPath) {
        if (DisplayPaths.TryGetValue(fullPath, out var display)) return display;
        string relative = System.IO.Path.GetRelativePath(Module.Root, fullPath).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? fullPath : relative;
    }

    /// <summary>
    /// Takes each package's name from its parsed files (the loader works on paths, so a name a
    /// file declares is only visible once that file is parsed).
    /// </summary>
    public void AssignNames(IEnumerable<ParsedFile> files) {
        foreach (var file in files) {
            string full;
            try {
                full = System.IO.Path.GetFullPath(file.Path);
            } catch (Exception) {
                continue;
            }
            foreach (var package in Order) {
                if (!package.SourcePaths.Any(path => string.Equals(path, full, StringComparison.OrdinalIgnoreCase))) continue;
                package.Name ??= file.Package;
                break;
            }
        }
    }

    public void Describe(TextWriter writer) {
        writer.WriteLine($"module {Module.Path}");
        if (!Module.HasModFile) writer.WriteLine("  (no knot.mod: the module root was inferred)");
        writer.WriteLine("packages (dependencies first):");
        foreach (var package in Order) {
            string entry = ReferenceEquals(package, Entry) ? "  <- entry" : "";
            writer.WriteLine($"  {package.ImportPath}  package {package.Name ?? package.DefaultName}  ({package.SourcePaths.Count} file(s)){entry}");
            foreach (var path in package.SourcePaths) {
                writer.WriteLine($"    {System.IO.Path.GetFileName(path)}");
            }
            foreach (var import in package.Imports) {
                writer.WriteLine($"    imports {import.Binding} = {import.Target.ImportPath}");
            }
        }
    }
}

/// <summary>Result of a load attempt: the graph plus everything that was parsed, or the errors.</summary>
public sealed class LoadResult {
    public PackageGraph? Graph { get; set; }

    /// <summary>Parsed files in dependency order (imported packages first, entry package last).</summary>
    public List<ParsedFile> Parsed { get; } = new();

    public List<(string Where, string Message)> Errors { get; } = new();
}
