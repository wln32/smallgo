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
/// One package: a directory, its files and (after parsing) the name it declares. One directory is
/// one package — the model Go uses, and the reason a package needs no registry of its own.
/// </summary>
public sealed class PackageUnit {
    /// <summary>Absolute directory of the package.</summary>
    public string Dir { get; }

    /// <summary>Import path: module path plus the directory relative to the module root.</summary>
    public string ImportPath { get; }

    /// <summary>Name used in qualified access; filled in from the package clause by the compiler.</summary>
    public string? Name { get; set; }

    /// <summary>Source files of the package (absolute paths).</summary>
    public List<string> SourcePaths { get; } = new();

    /// <summary>Import declarations of the package, collected from every file (see Phase 2).</summary>
    public List<ImportDecl> Imports { get; } = new();

    public PackageUnit(string dir, string importPath) {
        Dir = dir;
        ImportPath = importPath;
    }

    /// <summary>The directory's own name: what a package is called when its files say nothing.</summary>
    public string DefaultName => System.IO.Path.GetFileName(Dir.TrimEnd('\\', '/'));
}

/// <summary>The module together with the packages that make it up, dependencies first.</summary>
public sealed class PackageGraph {
    public KnotModule Module { get; }

    /// <summary>Packages in load order: every import comes before the package that imports it.</summary>
    public List<PackageUnit> Order { get; } = new();

    /// <summary>The package the program starts in (the last one, since it imports the others).</summary>
    public PackageUnit? Entry => Order.Count > 0 ? Order[^1] : null;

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
    /// Takes each package's name from its parsed files (the loader works on paths, so the name is
    /// only known once the files have been read). First clause wins; a directory that declares
    /// nothing keeps its default name.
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
            string marker = ReferenceEquals(package, Entry) ? "  <- entry" : "";
            writer.WriteLine($"  {package.ImportPath}  package {package.Name ?? package.DefaultName}  ({package.SourcePaths.Count} file(s)){marker}");
            foreach (var path in package.SourcePaths) {
                writer.WriteLine($"    {System.IO.Path.GetFileName(path)}");
            }
        }
    }
}

/// <summary>Result of a load attempt: the graph, or the reasons it could not be built.</summary>
public sealed class LoadResult {
    public PackageGraph? Graph { get; set; }
    public List<(string Where, string Message)> Errors { get; } = new();
}
