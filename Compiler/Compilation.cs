using Knot.Comptime;
using Knot.Diagnostics;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot;

/// <summary>One source file in memory (the CLI reads them from disk, the LSP from open documents).</summary>
public sealed class SourceFile {
    public string Path { get; }
    public string Text { get; }

    public SourceFile(string path, string text) {
        Path = path;
        Text = text;
    }
}

/// <summary>
/// Everything a compilation produced. This is the library-level result the CLI, the tests and the
/// language server all work from: no console output, no exit codes.
/// </summary>
public sealed class Compilation {
    public DiagnosticBag Diagnostics { get; }

    /// <summary>The parse trees exactly as written (nothing expanded) — the editor view.</summary>
    public List<ParsedFile> Parsed { get; }

    /// <summary>The expanded trees that were actually checked (dead branches removed).</summary>
    public List<ParsedFile> Expanded { get; }

    /// <summary>Types, symbol table and instantiations. Never null, even when errors were found.</summary>
    public CheckResult Result { get; }

    public CompileOptions Options { get; }

    /// <summary>
    /// The module this compilation belongs to: its packages, which file is in which package and
    /// which package each import names. Null when there was nothing to load.
    /// </summary>
    public Knot.Modules.PackageGraph? Packages { get; }

    public bool HasErrors => Diagnostics.HasErrors;

    public Compilation(DiagnosticBag diagnostics, List<ParsedFile> parsed, List<ParsedFile> expanded,
        CheckResult result, CompileOptions options, Knot.Modules.PackageGraph? packages = null) {
        Diagnostics = diagnostics;
        Parsed = parsed;
        Expanded = expanded;
        Result = result;
        Options = options;
        Packages = packages;
    }

    /// <summary>Diagnostics belonging to one file, ordered by position.</summary>
    public List<Diagnostic> DiagnosticsFor(string path) {
        var result = new List<Diagnostic>();
        foreach (var diagnostic in Diagnostics.Sorted()) {
            if (diagnostic.Pos.File == path) result.Add(diagnostic);
        }
        return result;
    }
}
