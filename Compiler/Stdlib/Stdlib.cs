using System.Reflection;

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
