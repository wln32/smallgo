using Knot;
using Knot.Comptime;
using Knot.Diagnostics;
using Knot.Lisp;
using Knot.Syntax;

namespace Knot.Cli;

internal static class Program {
    private const string Version = "knot 0.1.0";

    private static int Main(string[] args) {
        if (args.Length == 0) {
            PrintUsage();
            return 2;
        }

        string command = args[0];
        var rest = args.Skip(1).ToList();

        switch (command) {
            case "run":
                return Compile(rest, run: true);
            case "check":
                return Compile(rest, run: false);
            case "ast":
                return Compile(rest, run: false, forceDump: DumpKind.Ast);
            case "types":
                return Compile(rest, run: false, forceDump: DumpKind.Types);
            case "symbols":
                return Compile(rest, run: false, forceDump: DumpKind.Symbols);
            case "parse-ast":
                return Compile(rest, run: false, forceDump: DumpKind.ParseAst);
            case "tokens":
                return Compile(rest, run: false, forceDump: DumpKind.Tokens);
            case "lisp":
                return EvalLisp(rest);
            case "build":
                return BuildC(rest);
            case "gen":
                return Generate(rest);
            case "lsp":
                // the server is a separate executable: this CLI has no LSP loop in it, and
                // saying so beats a confusing "unknown command"
                Console.Error.WriteLine("knot: the language server is knot-lsp.exe (run it with no arguments); " +
                                        "'knot lsp' used to start it");
                return 2;
            case "version":
            case "--version":
                Console.WriteLine(Version);
                return 0;
            case "help":
            case "--help":
            case "-h":
                PrintUsage();
                return 0;
            default:
                Console.Error.WriteLine($"knot: unknown command '{command}'");
                PrintUsage();
                return 2;
        }
    }

    private enum DumpKind { None, Tokens, Ast, ParseAst, Types, Symbols }

    private static int Compile(List<string> args, bool run, DumpKind forceDump = DumpKind.None) {
        var opts = new CompileOptions { Run = run };
        var files = new List<string>();

        for (int i = 0; i < args.Count; i++) {
            string arg = args[i];
            switch (arg) {
                case "--dump-tokens":
                    opts.DumpTokens = true;
                    continue;
                case "--dump-ast":
                    opts.DumpAst = true;
                    continue;
                case "--dump-types":
                    opts.DumpTypes = true;
                    continue;
                case "--dump-symbols":
                    opts.DumpSymbols = true;
                    continue;
                case "--dump-parse-ast":
                    opts.DumpParseAst = true;
                    continue;
                case "--dump-packages":
                    opts.DumpPackages = true;
                    continue;
                case "--trace-comptime":
                    opts.TraceComptime = true;
                    continue;
                case "--allow-file-read":
                    opts.AllowFileRead = true;
                    continue;
                case "--max-comptime-steps":
                    if (!TryTakeNumber(args, ref i, out long comptimeSteps)) return 2;
                    opts.MaxComptimeSteps = comptimeSteps;
                    continue;
                case "--max-steps":
                    if (!TryTakeNumber(args, ref i, out long runSteps)) return 2;
                    opts.MaxRunSteps = runSteps;
                    continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal)) {
                Console.Error.WriteLine($"knot: unknown option '{arg}'");
                return 2;
            }
            files.Add(arg);
        }

        switch (forceDump) {
            case DumpKind.Tokens: opts.DumpTokens = true; break;
            case DumpKind.Ast: opts.DumpAst = true; break;
            case DumpKind.Types: opts.DumpTypes = true; break;
            case DumpKind.Symbols: opts.DumpSymbols = true; break;
            case DumpKind.ParseAst: opts.DumpParseAst = true; break;
        }

        if (files.Count == 0) {
            Console.Error.WriteLine("knot: no source files given");
            return 2;
        }
        if (opts.DumpTokens && files.Count > 1) {
            Console.Error.WriteLine("knot: --dump-tokens works on a single file");
            return 2;
        }
        return Driver.CompileAndRun(files, opts);
    }

    private static bool TryTakeNumber(List<string> args, ref int i, out long value) {
        value = 0;
        if (i + 1 >= args.Count) {
            Console.Error.WriteLine($"knot: '{args[i]}' needs a number");
            return false;
        }
        i++;
        if (!long.TryParse(args[i], out value) || value <= 0) {
            Console.Error.WriteLine($"knot: '{args[i - 1]}' needs a positive number, got '{args[i]}'");
            return false;
        }
        return true;
    }

    /// <summary>
    /// <c>knot build app.knot -o app.exe</c>: compile to C and hand it to gcc. The result is a
    /// standalone executable - no knot.exe, no .NET - which is what the C backend exists for.
    /// </summary>
    private static int BuildC(List<string> args) {
        string? output = null;
        string? cc = null;
        string? keep = null;
        string? cOut = null;
        bool gc = false;
        bool debug = false;
        string? gcInclude = null;
        string? gcLib = null;
        var link = new List<string>();
        var linkArgs = new List<string>();
        var paths = new List<string>();
        var opts = new CompileOptions { Run = false };

        for (int i = 0; i < args.Count; i++) {
            string arg = args[i];
            switch (arg) {
                case "-o":
                case "--output":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '-o' needs a file name");
                        return 2;
                    }
                    output = args[++i];
                    continue;
                case "--cc":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--cc' needs the path of a C compiler");
                        return 2;
                    }
                    cc = args[++i];
                    continue;
                case "--keep-c":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--keep-c' needs a directory");
                        return 2;
                    }
                    keep = args[++i];
                    continue;
                case "--c-out":
                case "--emit-c":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--c-out' needs a file name for the generated C, e.g. --c-out app.c");
                        return 2;
                    }
                    cOut = args[++i];
                    continue;
                case "--gc":
                    gc = true;
                    continue;
                case "--debug":
                    debug = true;
                    continue;
                case "--link":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--link' needs a library name, e.g. --link m");
                        return 2;
                    }
                    link.Add(args[++i]);
                    continue;
                case "--link-arg":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--link-arg' needs one argument for the C compiler");
                        return 2;
                    }
                    linkArgs.Add(args[++i]);
                    continue;
                case "--release":
                    debug = false;
                    continue;
                case "--gc-include":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--gc-include' needs a directory holding gc.h");
                        return 2;
                    }
                    gcInclude = args[++i];
                    gc = true;
                    continue;
                case "--gc-lib":
                    if (i + 1 >= args.Count) {
                        Console.Error.WriteLine("knot: '--gc-lib' needs a directory holding libgc");
                        return 2;
                    }
                    gcLib = args[++i];
                    gc = true;
                    continue;
                case "--allow-file-read":
                    opts.AllowFileRead = true;
                    continue;
                case "--max-comptime-steps":
                    if (!TryTakeNumber(args, ref i, out long comptimeSteps)) return 2;
                    opts.MaxComptimeSteps = comptimeSteps;
                    continue;
                case "--max-steps":
                    if (!TryTakeNumber(args, ref i, out long runSteps)) return 2;
                    opts.MaxRunSteps = runSteps;
                    continue;
                default:
                    if (arg.StartsWith('-')) {
                        Console.Error.WriteLine($"knot: unknown option '{arg}' for 'build'");
                        return 2;
                    }
                    paths.Add(arg);
                    continue;
            }
        }

        if (paths.Count == 0) {
            Console.Error.WriteLine("knot: 'build' needs at least one Knot file, e.g. knot build app.knot -o app.exe");
            return 2;
        }

        var sources = new List<SourceFile>();
        foreach (string path in paths) {
            if (!File.Exists(path)) {
                Console.Error.WriteLine($"knot: no such file: {path}");
                return 1;
            }
            sources.Add(new SourceFile(path, File.ReadAllText(path)));
        }

        var compilation = Driver.Compile(sources, opts);
        if (compilation.HasErrors) {
            compilation.Diagnostics.ReportAll(Console.Error);
            return 1;
        }
        compilation.Diagnostics.ReportAll(Console.Error);

        output ??= Path.ChangeExtension(paths[0], OperatingSystem.IsWindows() ? ".exe" : null);
        var cOptions = new Knot.Backend.CBackendOptions {
            Cc = cc,
            KeepDirectory = keep,
            COutputPath = cOut,
            Gc = gc,
            Debug = debug,
            GcInclude = gcInclude,
            GcLib = gcLib,
        };
        cOptions.LinkLibraries.AddRange(link);
        cOptions.LinkArguments.AddRange(linkArgs);
        return Knot.Backend.CBackend.Build(compilation, output, cOptions, Console.Out, Console.Error);
    }

    /// <summary>Evaluates a lisp expression with the compiler's comptime library.</summary>
    private static int EvalLisp(List<string> args) {
        var programFiles = new List<string>();
        string? expression = null;
        bool trace = false;

        for (int i = 0; i < args.Count; i++) {
            string arg = args[i];
            if (arg == "--program") {
                if (i + 1 >= args.Count) {
                    Console.Error.WriteLine("knot: '--program' needs at least one Knot file");
                    return 2;
                }
                i++;
                programFiles.Add(args[i]);
                continue;
            }
            if (arg == "--trace") {
                trace = true;
                continue;
            }
            if (expression == null) {
                expression = arg;
                continue;
            }
            Console.Error.WriteLine($"knot: unexpected argument '{arg}'");
            return 2;
        }

        if (expression == null) {
            Console.Error.WriteLine("knot: 'lisp' needs an expression, e.g. knot lisp \"(+ 1 2)\"");
            return 2;
        }

        var evaluator = new LispEvaluator();
        if (trace) evaluator.Log = Console.Error;

        if (programFiles.Count > 0) {
            var diags = new DiagnosticBag();
            var parsed = new List<ParsedFile>();
            foreach (var path in programFiles) {
                string source;
                try {
                    source = File.ReadAllText(path);
                } catch (Exception ex) {
                    Console.Error.WriteLine($"{path}: error: cannot read source file: {ex.Message}");
                    return 1;
                }
                var file = Parser.Parse(path, source, diags);
                if (file != null) parsed.Add(file);
            }
            if (diags.HasErrors) {
                diags.ReportAll(Console.Error);
                return 1;
            }
            HostBuiltins.Install(evaluator, new ComptimeHost(parsed));
        }

        try {
            var form = LispReader.ReadOne(expression, out string leftover);
            if (leftover.Length != 0) {
                Console.Error.WriteLine($"knot: unexpected trailing text '{leftover}'");
                return 2;
            }
            var value = evaluator.Eval(form, evaluator.Global);
            Console.WriteLine(value.Print(true));
            return 0;
        } catch (LispException ex) {
            Console.Error.WriteLine($"knot: lisp error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// 'knot gen <seed>' writes one random program to stdout. The differential tester
    /// (tests/test-differential.ps1) runs each program twice - interpreter and C++ - and compares.
    /// </summary>
    private static int Generate(List<string> args) {
        if (args.Count != 1 || !int.TryParse(args[0], out int seed)) {
            Console.Error.WriteLine("knot: gen takes one integer seed (knot gen 42)");
            return 2;
        }
        Console.Out.Write(Knot.Fuzz.ProgramGenerator.Generate(seed));
        return 0;
    }

    private static void PrintUsage() {
        Console.WriteLine("""
            Knot compiler 0.1.0 - a small Go-like language with compile-time lisp evaluation

            usage:
              knot run    <files...> [options]   compile and run (needs func main())
              knot check  <files...> [options]   compile only
              knot ast    <files...>             print the AST after comptime expansion
              knot parse-ast <files...>          print the AST as parsed (nothing expanded)
              knot types  <files...>             print the AST with resolved types
              knot symbols <files...>            print the symbol table and name occurrences
              knot tokens <file>                 print the token stream
              knot build  <files...> [-o out] [--gc]
                                                 compile to C++ (needs g++) and build a native exe
              knot lisp   <expr> [--program <files...>]   evaluate a lisp expression
              knot gen    <seed>                 print a random program (differential testing)
              knot version | help

            the language server is a separate program: knot-lsp.exe (LSP on stdin/stdout)

            options:
              --dump-ast              print the AST
              --dump-types            print the AST with resolved types
              --dump-tokens           print the token stream (single file)
              --dump-packages         print the module, its packages and the load order
              --trace-comptime        print output of (print ...) inside comptime code
              --allow-file-read       let comptime lisp code call (read-file "path")
              --max-comptime-steps N  lisp step budget (default 2000000)
              --max-steps N           runtime step budget (default 50000000)

            'knot build' options:
              --gc                    allocate through the Boehm collector (-DKNOT_GC -lgc) so
                                      garbage is reclaimed while the program runs
              --gc-include <dir>      where to find gc.h (implies --gc)
              --gc-lib <dir>          where to find libgc.a (implies --gc)
              --debug / --release     debug builds unoptimised and keeps the source positions; release
                                      is the default and prints the panic message alone
              --link <lib>            link a C library for the declarations 'extern func' makes (-l<lib>)
              --link-arg <arg>        hand one raw argument to the C++ compiler (a shim .c, -I, -L)

            language (v1):
              types     int64, float64, bool, string, class (reference semantics, zero value nil)
              decls     class, func, methods, var, const, public/private
              stmts     if/else, for, return, break, continue, :=, assignments, ++/--
              exprs     binary operators, calls, field/method access, class literals
              comptime  comptime ( ... ) evaluates lisp at compile time;
                        'if comptime (...)' only compiles the selected branch
              packages  one directory is one package ('package name' at the top of a file);
                        a module is the tree under knot.mod ('module app'), and imports use
                        module-relative paths: import "app/shapes" -- use it as shapes.Point
            """);
    }
}
