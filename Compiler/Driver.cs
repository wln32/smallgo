using SmallGo.Comptime;
using SmallGo.Diagnostics;
using SmallGo.Lisp;
using SmallGo.Runtime;
using SmallGo.Semantics;
using SmallGo.Syntax;

namespace SmallGo;

public sealed class CompileOptions {
    public bool Run;
    public bool DumpTokens;
    public bool DumpAst;
    public bool DumpTypes;
    public bool DumpSymbols;
    public bool DumpParseAst;
    public bool TraceComptime;
    public bool AllowFileRead;
    public long MaxComptimeSteps = 2_000_000;
    public long MaxRunSteps = 50_000_000;
    public TextWriter Out = Console.Out;
    public TextWriter Err = Console.Error;
}

/// <summary>Drives the whole pipeline: read → lex → parse → comptime → check → run.</summary>
public static class Driver {
    public static int CompileAndRun(List<string> paths, CompileOptions opts) {
        var diags = new DiagnosticBag();

        // ---- read + lex + parse
        var parsedFiles = new List<ParsedFile>();
        foreach (var path in paths) {
            string source;
            try {
                source = File.ReadAllText(path);
            } catch (Exception ex) {
                opts.Err.WriteLine($"{path}: error: cannot read source file: {ex.Message}");
                return 1;
            }
            if (opts.DumpTokens) DumpTokensFor(path, source, opts.Out);
            var parsed = Parser.Parse(path, source, diags);
            if (parsed != null) parsedFiles.Add(parsed);
        }

        // The pristine parse tree is never expanded: an editor needs it (every line still exists),
        // while the compiler works on a clone whose dead branches are removed.
        if (opts.DumpParseAst) {
            foreach (var file in parsedFiles) opts.Out.Write(AstPrinter.PrintFile(file));
        }

        // A parse error does not stop the pipeline: the tree has error placeholders, so comptime
        // expansion and type checking still run and report their own diagnostics. (Editors want
        // every error in one pass; the CLI benefits too.)
        var files = parsedFiles.Select(AstCloner.File).ToList();

        // ---- comptime expansion (lisp engine)
        var evaluator = new LispEvaluator {
            MaxSteps = opts.MaxComptimeSteps,
            AllowFileRead = opts.AllowFileRead,
        };
        if (opts.TraceComptime) evaluator.Log = opts.Err;
        var comptimeHost = new ComptimeHost(files);
        HostBuiltins.Install(evaluator, comptimeHost);
        var expander = new ComptimeExpander(evaluator, diags, comptimeHost);
        expander.ExpandAll(files);

        // ---- type checking (with the expander, so each generic instantiation re-runs comptime)
        var info = Checker.Check(files, diags, expander);

        if (opts.DumpAst) {
            foreach (var file in files) opts.Out.Write(AstPrinter.PrintFile(file));
        }
        if (opts.DumpTypes) {
            foreach (var file in files) opts.Out.Write(AstPrinter.PrintFile(file, info.Types));
        }
        if (opts.DumpSymbols) {
            opts.Out.Write(SymbolPrinter.Print(info));
        }

        if (diags.HasErrors) {
            diags.ReportAll(opts.Err);
            return 1;
        }

        if (opts.TraceComptime && evaluator.LogBuffer.Count > 0) {
            opts.Err.WriteLine($"comptime: {expander.EvaluationCount} evaluation(s), {evaluator.LogBuffer.Count} printed line(s)");
        }

        if (!opts.Run) return 0;

        // ---- execute
        var interpreter = new Interpreter(info, opts.Out) { MaxSteps = opts.MaxRunSteps };
        try {
            interpreter.Run();
            return 0;
        } catch (SgRuntimeError err) {
            opts.Err.WriteLine($"{err.Pos}: runtime error: {err.Message}");
            if (interpreter.CallStack.Length > 0) {
                opts.Err.WriteLine($"  in {interpreter.CallStack}");
            }
            return 1;
        }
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
