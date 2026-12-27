// knot-tests - the test runner.
//
//   knot-tests                      every suite, one case per core
//   knot-tests --suite c            only the C backend
//   knot-tests --suite interp,c,stress
//   knot-tests --filter defer       cases whose path contains 'defer'
//   knot-tests --jobs 4 --budget 120 --timeout 30
//
// A suite is a list of cases, and a case is 'run the compiler, then run what it built, and compare
// what came out with the golden file'. Nothing about a case depends on another, so they all run at
// once: one worker per core, each with its own temporary directory, each with a deadline. A case
// that runs past its deadline is killed (children included) and reported as such; when the whole
// run passes its budget, whatever has not started is reported as not run instead of being started.
//
// The three suites:
//   interp  the interpreter: cases/<name>.knot must print <name>.out (or <name>.warn on stderr),
//           errors/<name>.knot must fail with every line of <name>.err in the diagnostics
//   c       the C backend: 'knot build' every program case and diff the native exe's output
//   stress  the C backend again, with --gc and KNOT_GC_STRESS=1 - the collector runs on every
//           allocation, which is what turns a missing root into a failure instead of a mystery

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace KnotTests;

internal enum Suite { Interp, C, Stress, Gc }

internal sealed class Case {
    public Suite Suite;
    public string Name = "";
    public string Path = "";              // absolute path of the .knot file
    public string Relative = "";          // the same, relative to the repo
    public List<string> Inputs = new();   // files handed to the compiler
    public string Mode = "run";           // run | check | symbols | types | ast
    public bool IsErrorCase;              // errors/<name>.knot: must fail
    public string Tag = "";               // unique name for this case's directory
}

internal sealed class Result {
    public Case Case = null!;
    public bool Ok;
    public bool Skipped;
    public bool Killed;
    public string Detail = "";
    public long Ms;
}

internal static class Program {
    private static string _repo = "";
    private static string _knot = "";
    private static string _work = "";
    private static int _jobs = Environment.ProcessorCount;
    private static int _timeoutSeconds = 60;
    private static int _budgetSeconds = 180;
    private static string _filter = "";
    private static bool _keep;
    private static bool _bench;
    private static string _tag = "";
    private static bool _quiet;
    private static readonly object PrintLock = new();

    private static int Main(string[] args) {
        var suites = new List<Suite> { Suite.Interp, Suite.C, Suite.Stress, Suite.Gc };
        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--suite": suites = ParseSuites(Arg(args, ref i)); break;
                case "--filter": _filter = Arg(args, ref i); break;
                case "--jobs": int.TryParse(Arg(args, ref i), out _jobs); break;
                case "--timeout": int.TryParse(Arg(args, ref i), out _timeoutSeconds); break;
                case "--budget": int.TryParse(Arg(args, ref i), out _budgetSeconds); break;
                case "--knot": _knot = Arg(args, ref i); break;
                case "--bench": case "bench": _bench = true; break;
                case "--tag": _tag = Arg(args, ref i); break;
                case "--keep": _keep = true; break;
                case "--quiet": _quiet = true; break;
                case "--help": Help(); return 0;
                default:
                    Console.Error.WriteLine($"knot-tests: unknown argument '{args[i]}' (try --help)");
                    return 2;
            }
        }
        if (_jobs < 1) _jobs = 1;

        _repo = FindRepo();
        if (_repo.Length == 0) {
            Console.Error.WriteLine("knot-tests: cannot find the repository root (no knot.csproj above me)");
            return 2;
        }
        if (_knot.Length == 0) {
            foreach (string candidate in new[] {
                Path.Combine(_repo, "bin", "Debug", "net10.0", "knot.exe"),
                Path.Combine(_repo, "bin", "Release", "net10.0", "win-x64", "publish", "knot.exe"),
            }) {
                if (File.Exists(candidate)) { _knot = candidate; break; }
            }
        }
        if (_knot.Length == 0 || !File.Exists(_knot)) {
            Console.Error.WriteLine("knot-tests: knot.exe not found - run 'dotnet build' first, or pass --knot <path>");
            return 2;
        }

        if (_bench) return Bench.Run(_repo, _knot, _tag.Length > 0 ? _tag : "run", _timeoutSeconds, _filter);

        _work = Path.Combine(Path.GetTempPath(), "knot-tests-" + Environment.ProcessId);
        Directory.CreateDirectory(_work);
        var watch = Stopwatch.StartNew();
        var deadline = watch.Elapsed.TotalSeconds + _budgetSeconds;

        bool wantGc = suites.Contains(Suite.Gc);
        suites.Remove(Suite.Gc);

        var cases = new List<Case>();
        foreach (var suite in suites) cases.AddRange(Discover(suite));

        if (!_quiet) {
            Console.WriteLine($"knot-tests: {cases.Count} cases, {_jobs} at a time, " +
                              $"{_timeoutSeconds} s each, {_budgetSeconds} s in all");
        }

        (int Pass, int Fail) gcChecks = (0, 0);
        if (wantGc) {
            if (!_quiet) Console.WriteLine("== the collector's own checks");
            gcChecks = Bench.Suite(_repo, _knot, _timeoutSeconds);
            if (!_quiet) Console.WriteLine();
        }

        var results = new ConcurrentBag<Result>();
        int next = -1;
        using var budget = new CancellationTokenSource();
        var worker = Task.Run(() => {
            Parallel.For(0, _jobs, new ParallelOptions { MaxDegreeOfParallelism = _jobs }, _ => {
                while (true) {
                    int index = Interlocked.Increment(ref next);
                    if (index >= cases.Count) return;
                    var one = cases[index];
                    double left = deadline - watch.Elapsed.TotalSeconds;
                    if (left <= 0.5) {
                        results.Add(new Result { Case = one, Killed = true, Detail = "not started: the budget ran out" });
                        continue;
                    }
                    int allowance = (int)Math.Min(_timeoutSeconds, Math.Max(1, left));
                    var result = RunCase(one, allowance);
                    results.Add(result);
                    if (!_quiet) Report(result);
                }
            });
        });
        if (!worker.Wait(TimeSpan.FromSeconds(_budgetSeconds + _timeoutSeconds + 5))) {
            Console.Error.WriteLine("knot-tests: a worker did not come back - giving up");
            CleanUp();
            return 1;
        }
        watch.Stop();

        // the summary is printed from the results, so it does not depend on how they finished
        var ordered = results.OrderBy(r => r.Case.Suite).ThenBy(r => r.Case.Relative, StringComparer.Ordinal).ToList();
        int pass = ordered.Count(r => r.Ok && !r.Skipped) + gcChecks.Pass;
        int failed = ordered.Count(r => !r.Ok && !r.Skipped) + gcChecks.Fail;
        int skipped = ordered.Count(r => r.Skipped);
        int killed = ordered.Count(r => r.Killed);
        int missing = cases.Count - ordered.Count;

        Console.WriteLine();
        if (wantGc) Console.WriteLine($"  {"gc",-7} {gcChecks.Pass,4} ok  {gcChecks.Fail,3} failed");
        foreach (var suite in suites) {
            var mine = ordered.Where(r => r.Case.Suite == suite).ToList();
            Console.WriteLine($"  {suite,-7} {mine.Count(r => r.Ok && !r.Skipped),4} ok  " +
                              $"{mine.Count(r => !r.Ok && !r.Skipped),3} failed  " +
                              $"{mine.Count(r => r.Skipped),3} skipped");
        }
        foreach (var bad in ordered.Where(r => !r.Ok && !r.Skipped))
            Console.WriteLine($"  FAIL {bad.Case.Relative}: {bad.Detail}");
        var slowest = ordered.Where(r => !r.Killed).OrderByDescending(r => r.Ms).Take(3).ToList();
        if (slowest.Count > 0 && !_quiet)
            Console.WriteLine("  slowest: " + string.Join(", ", slowest.Select(r => $"{r.Case.Name} {r.Ms} ms")));
        Console.WriteLine($"  total {pass} passed, {failed} failed, {skipped} skipped, {killed} killed" +
                          (missing > 0 ? $", {missing} never started" : "") +
                          $" in {watch.Elapsed.TotalSeconds:N1} s");
        if (watch.Elapsed.TotalSeconds >= _budgetSeconds)
            Console.WriteLine($"  the {_budgetSeconds} s budget was reached: the run was cut short");

        CleanUp();
        return failed > 0 || killed > 0 || missing > 0 ? 1 : 0;
    }

    // ------------------------------------------------------------------ suites

    private static IEnumerable<Case> Discover(Suite suite) {
        if (suite == Suite.Interp) {
            foreach (var c in Enumerate("cases")) yield return c;
            foreach (var c in Enumerate("errors")) yield return c;
            yield break;
        }
        foreach (var c in Enumerate("cases")) {
            // a .mode case dumps the compiler's own view; a .cskip case is a program the backend
            // does not emit yet. Neither is something to build and run.
            if (c.Mode != "run" && File.Exists(ChangeExt(c.Path, ".mode"))) continue;
            if (File.Exists(ChangeExt(c.Path, ".cskip"))) continue;
            c.Suite = suite;
            if (suite == Suite.Stress) c.Tag = "stress_" + c.Tag;
            yield return c;
        }
    }

    private static IEnumerable<Case> Enumerate(string kind) {
        string root = Path.Combine(_repo, "tests", kind);
        if (!Directory.Exists(root)) yield break;
        var files = new List<string>();
        files.AddRange(Directory.GetFiles(root, "*.knot", SearchOption.TopDirectoryOnly));
        foreach (string dir in Directory.GetDirectories(root)) {
            files.AddRange(Directory.GetFiles(dir, "*.knot", SearchOption.TopDirectoryOnly));
        }
        files.Sort(StringComparer.Ordinal);
        foreach (string file in files) {
            if (file.EndsWith(".part.knot", StringComparison.OrdinalIgnoreCase)) continue;
            string relative = Path.GetRelativePath(_repo, file).Replace('\\', '/');
            if (_filter.Length > 0 && !relative.Contains(_filter, StringComparison.OrdinalIgnoreCase)) continue;
            var one = new Case {
                Suite = Suite.Interp,
                Name = Path.GetFileName(file),
                Path = file,
                Relative = relative,
                IsErrorCase = kind == "errors",
            };
            string modeFile = ChangeExt(file, ".mode");
            if (File.Exists(modeFile)) one.Mode = File.ReadAllText(modeFile).Trim();
            string filesFile = ChangeExt(file, ".files");
            if (File.Exists(filesFile)) {
                foreach (string line in File.ReadAllLines(filesFile)) {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0) one.Inputs.Add(Path.Combine(_repo, trimmed.Replace('/', Path.DirectorySeparatorChar)));
                }
            } else {
                one.Inputs.Add(file);
            }
            one.Tag = new string(relative.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            yield return one;
        }
    }

    // ------------------------------------------------------------------- cases

    private static Result RunCase(Case one, int allowanceSeconds) {
        var watch = Stopwatch.StartNew();
        var result = new Result { Case = one };
        try {
            if (one.Suite == Suite.Interp) RunInterp(one, allowanceSeconds, result);
            else RunCBackend(one, allowanceSeconds, result);
        } catch (Exception ex) {
            result.Ok = false;
            result.Detail = "the runner itself failed: " + ex.Message;
        }
        watch.Stop();
        result.Ms = watch.ElapsedMilliseconds;
        if (result.Ms > allowanceSeconds * 1000L * 3 / 4 && !result.Killed && result.Ok)
            result.Detail = $"slow: {result.Ms} ms";
        return result;
    }

    private static void RunInterp(Case one, int allowanceSeconds, Result result) {
        if (one.IsErrorCase) {
            var (exit, _, err, killed) = Run(_knot, InterpArgs(one), _repo, allowanceSeconds * 1000);
            if (killed) { result.Killed = true; result.Detail = $"killed after {allowanceSeconds} s"; return; }
            if (exit == 0) { result.Ok = false; result.Detail = "expected a failure, the compiler succeeded"; return; }
            string errFile = ChangeExt(one.Path, ".err");
            if (!File.Exists(errFile)) { result.Ok = false; result.Detail = $"missing {Path.GetFileName(errFile)}"; return; }
            var missing = new List<string>();
            var unexpected = new List<string>();
            foreach (string raw in File.ReadAllLines(errFile)) {
                string text = raw.Trim();
                if (text.Length == 0) continue;
                if (text.StartsWith('!')) {
                    string banned = text.Substring(1).Trim();
                    if (err.Contains(banned, StringComparison.Ordinal)) unexpected.Add(banned);
                    continue;
                }
                if (!err.Contains(text, StringComparison.Ordinal)) missing.Add(text);
            }
            if (missing.Count > 0 || unexpected.Count > 0) {
                var detail = new StringBuilder();
                if (missing.Count > 0) detail.Append("missing: " + string.Join(" | ", missing));
                if (unexpected.Count > 0) detail.Append("  must not appear: " + string.Join(" | ", unexpected));
                detail.Append("  [stderr: " + FirstLine(err) + "]");
                result.Ok = false;
                result.Detail = detail.ToString();
                return;
            }
            result.Ok = true;
            return;
        }

        // a .native case needs an 'extern func', which only a native build can do
        string nativeFile = ChangeExt(one.Path, ".native");
        if (File.Exists(nativeFile)) {
            result.Skipped = true;
            result.Detail = "native build only: " + FirstLine(File.ReadAllText(nativeFile));
            return;
        }

        var run = Run(_knot, InterpArgs(one), _repo, allowanceSeconds * 1000);
        if (run.Killed) { result.Killed = true; result.Detail = $"killed after {allowanceSeconds} s"; return; }
        if (run.Exit != 0) {
            result.Ok = false;
            result.Detail = $"the compiler exited with {run.Exit}: {FirstLine(run.Err)}";
            return;
        }
        string warnFile = ChangeExt(one.Path, ".warn");
        if (File.Exists(warnFile)) {
            var missing = new List<string>();
            foreach (string raw in File.ReadAllLines(warnFile)) {
                string needle = raw.Trim();
                if (needle.Length > 0 && !run.Err.Contains(needle, StringComparison.Ordinal)) missing.Add(needle);
            }
            if (missing.Count > 0) {
                result.Ok = false;
                result.Detail = "missing warning(s): " + string.Join(" | ", missing);
                return;
            }
        } else if (run.Err.Trim().Length > 0) {
            result.Ok = false;
            result.Detail = "unexpected output on stderr: " + FirstLine(run.Err);
            return;
        }
        string expectedFile = ChangeExt(one.Path, ".out");
        if (!File.Exists(expectedFile)) {
            result.Ok = false;
            result.Detail = $"missing {Path.GetFileName(expectedFile)}";
            return;
        }
        string expected = Normalize(File.ReadAllText(expectedFile));
        if (Normalize(run.Out) != expected) {
            result.Ok = false;
            result.Detail = FirstDifference(expected, Normalize(run.Out));
            return;
        }
        result.Ok = true;
    }

    private static List<string> InterpArgs(Case one) {
        var args = new List<string>();
        foreach (string part in one.Mode.Split(' ', StringSplitOptions.RemoveEmptyEntries)) args.Add(part);
        foreach (string input in one.Inputs) args.Add(Relative(input));
        return args;
    }

    private static void RunCBackend(Case one, int allowanceSeconds, Result result) {
        string dir = Path.Combine(_work, one.Tag);
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "case.exe");
        var args = new List<string> { "build" };
        args.AddRange(one.Inputs);
        args.Add("-o");
        args.Add(exe);
        if (one.Suite == Suite.Stress) args.Add("--gc");
        var build = Run(_knot, args, _repo, allowanceSeconds * 1000);
        if (build.Killed) { result.Killed = true; result.Detail = $"build killed after {allowanceSeconds} s"; return; }
        if (build.Exit != 0 || !File.Exists(exe)) {
            result.Ok = false;
            result.Detail = $"knot build failed: {FirstLine(build.Err.Length > 0 ? build.Err : build.Out)}";
            return;
        }

        var env = new Dictionary<string, string?>();
        if (one.Suite == Suite.Stress) env["KNOT_GC_STRESS"] = "1";
        var run = Run(exe, Array.Empty<string>(), dir, allowanceSeconds * 1000, env);
        if (run.Killed) { result.Killed = true; result.Detail = $"the program was killed after {allowanceSeconds} s"; return; }
        string expectedFile = ChangeExt(one.Path, ".out");
        string expected = Normalize(File.ReadAllText(expectedFile));
        string actual = Normalize(run.Out);
        if (actual != expected) {
            result.Ok = false;
            result.Detail = FirstDifference(expected, actual) + (run.Exit != 0 ? $" (exit {run.Exit})" : "");
            return;
        }
        if (run.Err.Trim().Length > 0) {
            result.Ok = false;
            result.Detail = "unexpected output on stderr: " + FirstLine(run.Err);
            return;
        }
        result.Ok = true;
    }

    // ------------------------------------------------------------------ plumbing

    private static (int Exit, string Out, string Err, bool Killed) Run(
            string exe, IReadOnlyList<string> args, string workDir, int timeoutMs,
            Dictionary<string, string?>? env = null) {
        var psi = new ProcessStartInfo(exe) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        if (env != null) {
            foreach (var pair in env) {
                if (pair.Value == null) psi.Environment.Remove(pair.Key);
                else psi.Environment[pair.Key] = pair.Value;
            }
        }
        using var process = new Process { StartInfo = psi };
        process.Start();
        // both pipes drained at once: reading one to the end first would deadlock as soon as the
        // child fills the other
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        bool exited = process.WaitForExit(timeoutMs);
        if (!exited) {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.WaitForExit(5000);
        }
        string stdout = Settle(outTask);
        string stderr = Settle(errTask);
        return (exited ? process.ExitCode : -1, stdout, stderr, !exited);
    }

    private static string Settle(Task<string> task) {
        try { return task.Wait(5000) ? task.Result : ""; } catch { return ""; }
    }

    private static void Report(Result result) {
        lock (PrintLock) {
            if (result.Skipped) {
                Console.WriteLine($"skip {result.Case.Relative}: {result.Detail}");
            } else if (result.Ok) {
                Console.WriteLine($"ok   {result.Case.Relative}" + (result.Detail.Length > 0 ? $"  ({result.Detail})" : ""));
            } else if (result.Killed) {
                Console.WriteLine($"KILL {result.Case.Relative}: {result.Detail}");
            } else {
                Console.WriteLine($"FAIL {result.Case.Relative}: {result.Detail}");
            }
        }
    }

    private static string FirstDifference(string expected, string actual) {
        string[] exp = expected.Split('\n');
        string[] act = actual.Split('\n');
        for (int i = 0; i < Math.Max(exp.Length, act.Length); i++) {
            string e = i < exp.Length ? exp[i] : "<missing>";
            string a = i < act.Length ? act[i] : "<missing>";
            if (e != a) return $"line {i + 1}: expected [{e}] got [{a}]";
        }
        return "output differs";
    }

    private static string FirstLine(string text) {
        foreach (string line in text.Split('\n')) {
            string trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length > 200 ? trimmed.Substring(0, 200) + "..." : trimmed;
        }
        return "";
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd();

    private static string ChangeExt(string path, string ext) =>
        System.IO.Path.ChangeExtension(path, ext);

    /// <summary>A path as the compiler should see it: relative and with forward slashes, so that
    /// the golden files - which contain the positions the compiler prints - stay portable.</summary>
    private static string Relative(string path) {
        if (path.StartsWith(_repo, StringComparison.OrdinalIgnoreCase)) {
            return System.IO.Path.GetRelativePath(_repo, path).Replace('\\', '/');
        }
        return path.Replace('\\', '/');
    }

    private static string Arg(string[] args, ref int i) {
        if (i + 1 >= args.Length) {
            Console.Error.WriteLine($"knot-tests: '{args[i]}' needs a value");
            Environment.Exit(2);
        }
        return args[++i];
    }

    private static List<Suite> ParseSuites(string text) {
        var list = new List<Suite>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            switch (part.ToLowerInvariant()) {
                case "interp": case "interpreter": list.Add(Suite.Interp); break;
                case "c": case "backend": list.Add(Suite.C); break;
                case "stress": list.Add(Suite.Stress); break;
                case "gc": list.Add(Suite.Gc); break;
                case "all": list.Add(Suite.Interp); list.Add(Suite.C); list.Add(Suite.Stress); list.Add(Suite.Gc); break;
                default:
                    Console.Error.WriteLine($"knot-tests: unknown suite '{part}' (interp, c, stress, all)");
                    Environment.Exit(2);
                    break;
            }
        }
        return list;
    }

    private static string FindRepo() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            if (File.Exists(Path.Combine(dir.FullName, "knot.csproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        // the runner may have been started from somewhere inside the tree
        var here = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (here != null) {
            if (File.Exists(Path.Combine(here.FullName, "knot.csproj"))) return here.FullName;
            here = here.Parent;
        }
        return "";
    }

    private static void CleanUp() {
        if (_keep) {
            Console.WriteLine($"  kept: {_work}");
            return;
        }
        try { Directory.Delete(_work, recursive: true); } catch { /* a killed process may still hold a file */ }
    }

    private static void Help() {
        Console.WriteLine("""
            knot-tests - run the Knot test suites, one case per core

              --suite <list>    interp, c, stress, gc, all      (default: all)
              --bench           measure tests/bench instead of running a suite
              --tag <name>      with --bench: keep the numbers as tests/bench/results-<name>.txt
              --filter <text>   only cases whose path contains it
              --jobs <n>        cases to run at once            (default: one per core)
              --timeout <s>     deadline for one case           (default: 60)
              --budget <s>      deadline for the whole run      (default: 180)
              --knot <path>     the compiler to test            (default: bin\Debug\net10.0\knot.exe)
              --keep            keep the working directory
              --quiet           only the summary
            """);
    }
}
