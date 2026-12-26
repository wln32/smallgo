using System.Diagnostics;
using System.Text;

namespace Knot.Backend;

/// <summary>Everything <c>knot build</c> can be told about the C++ side.</summary>
public sealed class CBackendOptions {
    /// <summary>The C++ compiler to use; null means look for one on PATH.</summary>
    public string? Cc { get; set; }

    /// <summary>Keep the generated source instead of throwing it away, and build it unoptimised.</summary>
    public bool Debug { get; set; }

    /// <summary>Allocate through the Boehm collector instead of letting the program leak.</summary>
    public bool Gc { get; set; }

    public string? GcInclude { get; set; }
    public string? GcLib { get; set; }

    /// <summary>Where the generated .cpp goes, exactly. The runtime header is written beside it.</summary>
    public string? COutputPath { get; set; }

    /// <summary>A directory to write the generated .cpp into, named after the output file.</summary>
    public string? KeepDirectory { get; set; }

    /// <summary>Raw arguments for the C++ compiler - a shim .cpp or .o, an include directory.</summary>
    public List<string> LinkArguments { get; } = new();

    /// <summary>Libraries to link with (-l each): what an extern function's C side needs.</summary>
    public List<string> LinkLibraries { get; } = new();
}

/// <summary>
/// Turns a checked program into a native executable: emit C++, hand it to a C++ compiler.
///
/// The point of this backend is that the artifact needs nothing - no knot.exe, no .NET, no
/// runtime library. The front end is untouched by it: lexing, parsing, comptime, type checking
/// and monomorphization all happened before, so the emitter is a faithful translation of a
/// program whose every expression already has a known type.
/// </summary>
public static class CBackend {
    public static int Build(Compilation compilation, string outputPath, CBackendOptions options,
        TextWriter @out, TextWriter err) {
        string generatedName = Path.GetFileNameWithoutExtension(outputPath) + ".cpp";
        string directory;
        string sourceFile;
        if (options.COutputPath != null) {
            sourceFile = Path.GetFullPath(options.COutputPath);
            directory = Path.GetDirectoryName(sourceFile) ?? ".";
        } else {
            directory = options.KeepDirectory ?? Path.Combine(Path.GetTempPath(), "knot-cpp-" + Environment.ProcessId);
            sourceFile = Path.Combine(directory, generatedName);
        }
        Directory.CreateDirectory(directory);
        string headerFile = Path.Combine(directory, KnotRuntimeCpp.FileName);

        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(headerFile, KnotRuntimeCpp.Source, utf8);
        File.WriteAllText(sourceFile, CppEmitter.Emit(compilation, options.Debug), utf8);

        string output = Path.GetFullPath(outputPath);
        string? outputDirectory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        string compiler = options.Cc ?? FindCompiler() ?? "g++";
        var arguments = new List<string> {
            options.Debug ? "-O0" : "-O2",
            // signed overflow has to wrap: int64 arithmetic in Knot is unchecked, and without
            // this the compiler is allowed to assume it never happens
            "-fwrapv",
            "-std=c++20",
            "-w",
            "-o", output,
            sourceFile,
        };
        if (options.Debug) {
            arguments.Add("-g");
            arguments.Add("-DKNOT_DEBUG");
        }
        if (options.Gc) {
            // the two allocators in knot_rt.hpp switch to GC_MALLOC/GC_MALLOC_ATOMIC, and main
            // calls GC_INIT() before anything else runs
            arguments.Add("-DKNOT_GC");
            if (options.GcInclude != null) arguments.Add("-I" + options.GcInclude);
            if (options.GcLib != null) arguments.Add("-L" + options.GcLib);
            arguments.Add("-lgc");
        }
        foreach (string argument in options.LinkArguments) {
            // A .c shim has to be compiled as C: g++ would take it for C++ and mangle exactly the
            // names the generated 'extern "C"' declarations are looking for.
            if (argument.EndsWith(".c", StringComparison.OrdinalIgnoreCase) && File.Exists(argument)) {
                arguments.Add("-x");
                arguments.Add("c");
                arguments.Add(argument);
                arguments.Add("-x");
                arguments.Add("none");
            } else {
                arguments.Add(argument);
            }
        }
        foreach (string library in options.LinkLibraries) arguments.Add("-l" + library);

        if (options.KeepDirectory != null || options.COutputPath != null) @out.WriteLine($"knot: wrote {sourceFile}");

        var info = new ProcessStartInfo(compiler) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = directory,
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);

        Process? process;
        try {
            process = Process.Start(info);
        } catch (Exception ex) {
            err.WriteLine($"knot: cannot run the C++ compiler '{compiler}': {ex.Message}");
            err.WriteLine("knot: pass --cc <path-to-g++> or put g++ on PATH");
            return 1;
        }
        if (process == null) {
            err.WriteLine($"knot: cannot start the C++ compiler '{compiler}'");
            return 1;
        }

        // both pipes are drained at once: reading one to the end first would deadlock as soon as
        // the compiler writes more than a pipe buffer to the other
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        string stdout = stdoutTask.Result;
        string stderr = stderrTask.Result;

        if (process.ExitCode != 0) {
            err.WriteLine($"knot: the C++ compiler failed ({compiler})");
            if (stdout.Length > 0) err.Write(stdout);
            if (stderr.Length > 0) err.Write(stderr);
            if (options.Gc && (stderr.Contains("gc.h") || stderr.Contains("gc_"))) {
                err.WriteLine("knot: --gc needs the Boehm collector (bdwgc): gc.h and libgc");
                err.WriteLine("knot: or point at them with --gc-include <dir> and --gc-lib <dir>");
            }
            if (stderr.Contains("conflicting") || stderr.Contains("undefined reference")) {
                // the C side of an 'extern func' is a declaration like any other, so the two sides
                // have to agree about it - and the fix is different in each of the two cases
                err.WriteLine("knot: an 'extern func' becomes a declaration the C++ compiler can see, so the");
                err.WriteLine("knot: name has to mean the same thing on both sides (int64_t, double, int,");
                err.WriteLine("knot: const char*). If a header already declares it differently, give your own");
                err.WriteLine("knot: function a name of its own - 'extern func k_abs(x int64) int64 as \"k_abs\"' -");
                err.WriteLine("knot: and pass the C file that provides it with --link-arg shim.c");
            }
            err.WriteLine($"knot: the generated source is in {sourceFile}");
            return 1;
        }
        if (stderr.Length > 0) err.Write(stderr);

        if (options.KeepDirectory == null && options.COutputPath == null) {
            try { Directory.Delete(directory, recursive: true); } catch (Exception) { /* best effort */ }
        }
        @out.WriteLine($"knot: built {output}");
        return 0;
    }

    /// <summary>
    /// A C++ compiler, not a C one: the runtime uses exceptions for panic and defer, and RTTI for
    /// 'x is T', so the generated source is C++17.
    /// </summary>
    private static string? FindCompiler() {
        foreach (string name in new[] { "g++", "x86_64-w64-mingw32-g++", "clang++", "c++" }) {
            string? path = FindOnPath(name);
            if (path != null) return path;
        }
        return null;
    }

    private static string? FindOnPath(string name) {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] suffixes = OperatingSystem.IsWindows() ? new[] { ".exe", ".bat", ".cmd", "" } : new[] { "" };
        foreach (string directory in pathEnv.Split(Path.PathSeparator)) {
            if (directory.Length == 0) continue;
            foreach (string suffix in suffixes) {
                string candidate = Path.Combine(directory, name + suffix);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}
