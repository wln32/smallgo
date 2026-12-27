// What a collector is for, measured: peak working set and wall clock, with and without --gc.
//
//   knot-tests bench                  build every program in tests/bench twice and measure it
//   knot-tests bench --tag after-gc   ... and keep the numbers in tests/bench/results-after-gc.txt
//   knot-tests --suite gc             the collector's own checks: same output with and without
//                                     collecting, a much smaller peak, a collector that says what
//                                     it did, and KNOT_GC_STRESS (collect on every allocation)
//
// Peak working set is the number that matters and it is the one a program cannot report about
// itself, so it is read from the process while it runs. Windows keeps the high-water mark, so any
// sample taken before the process is gone is the peak so far - which is why the sampler runs every
// millisecond instead of every fortieth: a program that finishes in 40 ms would otherwise be
// measured at whatever it happened to hold when the first sample landed.

using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace KnotTests;

internal sealed class RunInfo {
    public string Out = "";
    public string Err = "";
    public int Exit;
    public long PeakBytes;
    public long Ms;
    public bool Killed;
}

internal static class Bench {
    private static readonly (string Name, string[] Extra)[] Modes = {
        ("plain", Array.Empty<string>()),
        ("gc", new[] { "--gc" }),
    };

    public static RunInfo Measure(string exe, IReadOnlyList<string> args, string workDir,
                                  int timeoutSeconds, Dictionary<string, string?>? env = null) {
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
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        long peak = 0;
        var watch = Stopwatch.StartNew();
        bool killed = false;
        while (!process.HasExited) {
            if (watch.Elapsed.TotalSeconds > timeoutSeconds) {
                killed = true;
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                break;
            }
            try {
                process.Refresh();
                long now = process.PeakWorkingSet64;
                if (now > peak) peak = now;
            } catch { /* the process went away between the two calls */ }
            Thread.Sleep(1);
        }
        watch.Stop();
        if (!killed) process.WaitForExit();
        var info = new RunInfo {
            PeakBytes = peak,
            Ms = watch.ElapsedMilliseconds,
            Killed = killed,
            Exit = killed ? -1 : SafeExit(process),
        };
        info.Out = Settle(outTask);
        info.Err = Settle(errTask);
        return info;
    }

    private static int SafeExit(Process process) {
        try { return process.ExitCode; } catch { return -1; }
    }

    private static string Settle(Task<string> task) {
        try { return task.Wait(5000) ? task.Result : ""; } catch { return ""; }
    }

    private static string Trimmed(string text) => text.Replace("\r\n", "\n").TrimEnd();

    // ---------------------------------------------------------------- the benches

    public static int Run(string repo, string knot, string tag, int timeoutSeconds, string filter) {
        string root = Path.Combine(repo, "tests", "bench");
        var programs = Directory.GetFiles(root, "*.knot").OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (filter.Length > 0)
            programs = programs.Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (programs.Count == 0) {
            Console.Error.WriteLine($"bench: no programs under {root}");
            return 1;
        }
        string work = Path.Combine(Path.GetTempPath(), "knot-bench-" + Environment.ProcessId);
        Directory.CreateDirectory(work);
        var report = new StringBuilder();
        report.AppendLine($"== {tag}  (knot.exe)");
        report.AppendLine("program        build       peak MiB       ms  output");

        bool bad = false;
        foreach (string source in programs) {
            string name = Path.GetFileNameWithoutExtension(source);
            string plainOut = "";
            foreach (var (mode, extra) in Modes) {
                string exe = Path.Combine(work, $"{name}_{mode}.exe");
                var args = new List<string> { "build", source, "-o", exe };
                args.AddRange(extra);
                var build = Measure(knot, args, repo, timeoutSeconds);
                if (build.Exit != 0 || !File.Exists(exe)) {
                    string why = Trimmed(build.Err).Split('\n')[0];
                    report.AppendLine($"{name,-14} {mode,-6} {"build failed",10}  {why}");
                    bad = true;
                    continue;
                }
                var env = new Dictionary<string, string?>();
                if (mode == "gc") env["KNOT_GC_STATS"] = "1";
                var run = Measure(exe, Array.Empty<string>(), work, timeoutSeconds, env);
                if (run.Killed) { report.AppendLine($"{name,-14} {mode,-6} killed after {timeoutSeconds} s"); bad = true; continue; }
                string printed = Trimmed(run.Out).Replace("\n", " | ");
                if (mode == "plain") plainOut = printed;
                // the two builds have to compute the same thing: a collector that changes the answer
                // is a bug, and a benchmark is the last place to find out
                string mismatch = mode == "gc" && plainOut.Length > 0 && printed != plainOut ? "  OUTPUT DIFFERS" : "";
                if (mismatch.Length > 0) bad = true;
                report.AppendLine($"{name,-14} {mode,-6} {run.PeakBytes / 1048576.0,10:N1} {run.Ms,8}  {printed}{mismatch}");
                if (mode == "gc" && run.Err.Trim().Length > 0)
                    report.AppendLine($"               stats: {Trimmed(run.Err)}");
                File.Delete(exe);
            }
        }
        string text = report.ToString();
        Console.WriteLine(text);
        if (tag.Length > 0) {
            string file = Path.Combine(root, "results-" + tag + ".txt");
            File.WriteAllText(file, text);
            Console.WriteLine($"saved: {file}");
        }
        try { Directory.Delete(work, true); } catch { }
        return bad ? 1 : 0;
    }

    // ------------------------------------------------------ the collector's checks

    private sealed class Checker {
        public int Pass, Fail;
        public void Check(string what, bool ok, string detail = "") {
            if (ok) { Console.WriteLine($"ok   {what}{detail}"); Pass++; }
            else { Console.WriteLine($"FAIL {what}{detail}"); Fail++; }
        }
    }

    public static (int Pass, int Fail) Suite(string repo, string knot, int timeoutSeconds) {
        var check = new Checker();
        string work = Path.Combine(Path.GetTempPath(), "knot-gc-suite-" + Environment.ProcessId);
        Directory.CreateDirectory(work);
        try {
            // Half a gigabyte of garbage with a few hundred bytes alive at a time: the string
            // doubles twelve times per round, so a round allocates ~128 KB and keeps the last one.
            string source = Path.Combine(work, "garbage.knot");
            File.WriteAllText(source, """
                package garbage

                public func main() {
                    total := 0
                    for i := 0; i < 2000; i++ {
                        s := "0123456789abcdef"
                        for k := 0; k < 12; k++ {
                            s = s + s
                        }
                        total = total + len(s)
                    }
                    println(total)
                }
                """);

            var builds = new Dictionary<string, string>();
            foreach (var (name, extra) in new[] {
                ("plain", Array.Empty<string>()),
                ("gc", new[] { "--gc" }),
            }) {
                string exe = Path.Combine(work, $"garbage_{name}.exe");
                var args = new List<string> { "build", source, "-o", exe };
                args.AddRange(extra);
                var build = Measure(knot, args, repo, timeoutSeconds);
                if (build.Exit != 0 || !File.Exists(exe)) {
                    Console.WriteLine($"FAIL knot build ({name}) failed: {Trimmed(build.Err).Split('\n')[0]}");
                    return (0, 1);
                }
                builds[name] = exe;
            }

            var plain = Measure(builds["plain"], Array.Empty<string>(), work, timeoutSeconds);
            var gc = Measure(builds["gc"], Array.Empty<string>(), work, timeoutSeconds,
                             new Dictionary<string, string?> { ["KNOT_GC_STATS"] = "1" });
            var stress = Measure(builds["gc"], Array.Empty<string>(), work, timeoutSeconds,
                                 new Dictionary<string, string?> { ["KNOT_GC_STRESS"] = "1", ["KNOT_GC_STATS"] = "1" });

            check.Check("the two builds print the same thing", Trimmed(plain.Out) == Trimmed(gc.Out),
                        $" [{Trimmed(plain.Out)}] vs [{Trimmed(gc.Out)}]");
            check.Check("collecting on every allocation prints the same thing",
                        Trimmed(plain.Out) == Trimmed(stress.Out), $" [{Trimmed(stress.Out)}]");
            check.Check("the stress build survived", !stress.Killed && stress.Exit == 0,
                        $" exit={stress.Exit} {stress.Ms} ms");

            double ratio = gc.PeakBytes > 0 ? plain.PeakBytes / (double)gc.PeakBytes : 0;
            Console.WriteLine($"leaking  peak {plain.PeakBytes / 1048576.0,8:N1} MiB  {plain.Ms,6} ms");
            Console.WriteLine($"--gc    peak {gc.PeakBytes / 1048576.0,8:N1} MiB  {gc.Ms,6} ms  ({ratio:N0}x smaller)");
            Console.WriteLine($"stress  peak {stress.PeakBytes / 1048576.0,8:N1} MiB  {stress.Ms,6} ms");
            check.Check("the peak working set drops by at least 5x", ratio >= 5, $" ({ratio:N0}x)");

            string stats = Trimmed(gc.Err);
            long collections = NumberAfter(stats, "collections");
            long freed = NumberAfter(stats, "bytes freed");
            long stressCollections = NumberAfter(Trimmed(stress.Err), "collections");
            check.Check("the collector reported what it did", stats.Length > 0, $" [{stats}]");
            check.Check("it collected more than once", collections > 1, $" ({collections})");
            check.Check("it gave memory back", freed > 0, $" ({freed} bytes)");
            check.Check("the stress build collected far more often", stressCollections > collections,
                        $" ({stressCollections} vs {collections})");
            return (check.Pass, check.Fail);
        } finally {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>The number in front of a word: "250 collections" gives 250.</summary>
    private static long NumberAfter(string text, string word) {
        int at = text.IndexOf(word, StringComparison.Ordinal);
        if (at < 0) return 0;
        int end = at;
        while (end > 0 && text[end - 1] == ' ') end--;          // the space between the two
        int start = end;
        while (start > 0 && char.IsDigit(text[start - 1])) start--;   // the digits of the number
        if (start == end) return 0;
        return long.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value : 0;
    }
}
