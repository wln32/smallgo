using Knot.Comptime;
using Knot.Diagnostics;
using Knot.Lisp;
using Knot.Runtime;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot;

public sealed class CompileOptions {
    public bool Run;
    public bool DumpTokens;
    public bool DumpAst;
    public bool DumpTypes;
    public bool DumpSymbols;
    public bool DumpParseAst;
    public bool DumpPackages;

    /// <summary>
    /// When set, files whose text did not change keep their parse tree between compilations. The
    /// language server recompiles on every keystroke and only one file changed, so the others are
    /// not parsed again.
    /// </summary>
    public Knot.Modules.ParseCache? ParseCache;
    public bool TraceComptime;
    public bool AllowFileRead;
    public long MaxComptimeSteps = 2_000_000;
    public long MaxRunSteps = 50_000_000;

    /// <summary>Where program output and dumps go. Null in the language server: stdout is the protocol.</summary>
    public TextWriter Out = Console.Out;
    public TextWriter Err = Console.Error;

    /// <summary>Options for an embedder that must never write to the console (the LSP server).</summary>
    public static CompileOptions Silent() => new CompileOptions {
        Out = TextWriter.Null,
        Err = TextWriter.Null,
    };
}

/// <summary>Drives the whole pipeline: read → lex → parse → comptime → check → run.</summary>
public static class Driver {
    /// <summary>
    /// The library entry point: compile in-memory sources and return everything that was
    /// produced. Writes nothing to the console; callers decide what to print. Imports are
    /// followed from disk, since the caller only hands us the entry program.
    /// </summary>
    public static Compilation Compile(IEnumerable<SourceFile> sources, CompileOptions opts) {
        var diagnostics = new DiagnosticBag();
        var list = sources.ToList();

        if (opts.DumpTokens) {
            foreach (var source in list) DumpTokensFor(source.Path, source.Text, opts.Out);
        }

        // the module decides what else belongs to the program: import declarations are followed
        var load = Knot.Modules.ModuleLoader.LoadFromSources(list, diagnostics, opts.ParseCache);
        foreach (var (where, message) in load.Errors) {
            diagnostics.Error(SourcePos.None, $"{where}: {message}");
        }
        return RunPipeline(load.Parsed, load.Graph, diagnostics, opts);
    }

    /// <summary>
    /// Everything that happens once the files are parsed: package names, comptime expansion, type
    /// checking and the dumps. The module loader has usually parsed the files already, so this is
    /// where a compilation really starts.
    /// </summary>
    private static Compilation RunPipeline(List<ParsedFile> parsedFiles, Knot.Modules.PackageGraph? graph,
        DiagnosticBag diagnostics, CompileOptions opts) {
        // one package per directory: every file there must agree on the package name
        ResolvePackages(parsedFiles, diagnostics);

        // The pristine parse tree is never expanded: an editor needs it (every line still exists),
        // while the compiler works on a clone whose dead branches are removed.
        if (opts.DumpParseAst) {
            foreach (var file in parsedFiles) opts.Out.Write(AstPrinter.PrintFile(file));
        }

        // A parse error does not stop the pipeline: the tree has error placeholders, so comptime
        // expansion and type checking still run and report their own diagnostics.
        var files = parsedFiles.Select(AstCloner.File).ToList();

        // ---- comptime expansion (lisp engine)
        var evaluator = new LispEvaluator {
            MaxSteps = opts.MaxComptimeSteps,
            AllowFileRead = opts.AllowFileRead,
        };
        if (opts.TraceComptime) evaluator.Log = opts.Err;
        var comptimeHost = new ComptimeHost(files);
        HostBuiltins.Install(evaluator, comptimeHost);
        var expander = new ComptimeExpander(evaluator, diagnostics, comptimeHost);
        expander.ExpandAll(files);

        // ---- type checking (with the expander, so each generic instantiation re-runs comptime)
        var info = Checker.Check(files, diagnostics, expander, graph);

        if (opts.DumpAst) {
            foreach (var file in files) opts.Out.Write(AstPrinter.PrintFile(file));
        }
        if (opts.DumpTypes) {
            foreach (var file in files) opts.Out.Write(AstPrinter.PrintFile(file, info));
        }
        if (opts.DumpSymbols) {
            opts.Out.Write(SymbolPrinter.Print(info));
        }
        if (opts.TraceComptime) {
            if (evaluator.LogBuffer.Count > 0)
                opts.Err.WriteLine($"comptime: {expander.EvaluationCount} evaluation(s), {evaluator.LogBuffer.Count} printed line(s)");
            opts.Err.WriteLine($"comptime: {expander.ConstraintCalls} constraint check(s)");
        }

        return new Compilation(diagnostics, parsedFiles, files, info, opts, graph);
    }

    /// <summary>
    /// Settles the package of every file. A file's <c>package</c> clause wins; a file without one
    /// takes the name its directory declares, and a directory where nobody declares anything is
    /// the default <c>main</c> package. Files in one directory must not disagree.
    /// </summary>
    private static void ResolvePackages(List<ParsedFile> files, DiagnosticBag diagnostics) {
        var byDirectory = new Dictionary<string, List<ParsedFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) {
            string directory;
            try {
                directory = Path.GetDirectoryName(Path.GetFullPath(file.Path)) ?? "";
            } catch (Exception) {
                directory = Path.GetDirectoryName(file.Path) ?? "";
            }
            if (!byDirectory.TryGetValue(directory, out var list)) {
                list = new List<ParsedFile>();
                byDirectory[directory] = list;
            }
            list.Add(file);
        }

        foreach (var group in byDirectory.Values) {
            ParsedFile? first = null;
            string name = "main";
            foreach (var file in group) {
                if (file.PackageName == null) continue;
                if (first == null) {
                    first = file;
                    name = file.PackageName;
                    continue;
                }
                if (file.PackageName != name) {
                    diagnostics.Error(file.PackageNamePos,
                        $"package '{file.PackageName}' conflicts with '{name}' in {first.Path} (one directory is one package)");
                }
            }
            foreach (var file in group) file.Package = name;
        }
    }

    /// <summary>CLI entry point: read files, compile, report diagnostics, optionally run.</summary>
    public static int CompileAndRun(List<string> paths, CompileOptions opts) {
        // which files make up the program is decided by the module, not by the command line
        var diagnostics = new DiagnosticBag();
        var load = Knot.Modules.ModuleLoader.Load(paths, diagnostics);
        if (load.Errors.Count > 0) {
            foreach (var (where, message) in load.Errors) opts.Err.WriteLine($"{where}: error: {message}");
            diagnostics.ReportAll(opts.Err);
            return 1;
        }

        var compilation = RunPipeline(load.Parsed, load.Graph, diagnostics, opts);

        // after parsing, so the dump can show the package names the files declare
        if (opts.DumpPackages && load.Graph != null) {
            load.Graph.AssignNames(compilation.Parsed);
            load.Graph.Describe(opts.Out);
        }

        if (compilation.HasErrors) {
            compilation.Diagnostics.ReportAll(opts.Err);
            return 1;
        }
        if (!opts.Run) {
            // warnings still explain themselves, but they do not fail the build
            compilation.Diagnostics.ReportAll(opts.Err);
            return 0;
        }
        compilation.Diagnostics.ReportAll(opts.Err);

        // an 'extern func' is C code: the interpreter can answer the few the standard library needs
        // (the clock) but not one of the program's own, so a program that declares one of those can
        // only be run as a native build
        var externFunction = compilation.Result.Functions.Values.FirstOrDefault(
            f => f.IsExtern && !ExternBridge.IsBridged(f.ExternName ?? f.Name));
        if (externFunction != null) {
            opts.Err.WriteLine($"knot: '{externFunction.DisplayName}' is an extern function: the interpreter cannot call C - build it with 'knot build'");
            return 1;
        }

        var interpreter = new Interpreter(compilation.Result, opts.Out) { MaxSteps = opts.MaxRunSteps };
        try {
            interpreter.Run();
            return 0;
        } catch (KnPanic panic) {
            // 'knot run' is the debugging path, so the trace is always printed here (a native build
            // decides with --debug: a release build prints the message alone)
            opts.Err.WriteLine($"{panic.Pos}: panic: {panic.Message}");
            if (panic.Trace.Count > 0) {
                opts.Err.WriteLine("stack trace (most recent call first):");
                foreach (var (name, position) in panic.Trace) {
                    opts.Err.WriteLine($"  at {name} ({Describe(position)})");
                }
            }
            return 2;
        } catch (KnRuntimeError err) {
            opts.Err.WriteLine($"{err.Pos}: runtime error: {err.Message}");
            if (interpreter.CallStack.Length > 0) {
                opts.Err.WriteLine($"  in {interpreter.CallStack}");
            }
            return 1;
        }
    }

    /// <summary>A position as a stack trace spells it: <c>main.knot:12</c>, or just the file.</summary>
    private static string Describe(SourcePos pos) {
        string file = pos.File ?? "";
        int slash = file.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0) file = file.Substring(slash + 1);
        if (file.Length == 0) file = "(generated)";
        return pos.Line > 0 ? $"{file}:{pos.Line}" : file;
    }

    private static void DumpTokensFor(string path, string source, TextWriter writer) {
        var diags = new DiagnosticBag();
        var tokens = new Lexer(path, source, diags).Tokenize();
        foreach (var t in tokens) {
            string text = t.Kind == TokenKind.LispForm ? $" {t.Text}" : t.Text.Length > 0 ? $" '{t.Text}'" : "";
            writer.WriteLine($"{t.Pos.Line}:{t.Pos.Column} {t.Kind}{text}");
        }
        diags.ReportAll(writer);
    }
}
