using System.Diagnostics;
using System.Text;

namespace Knot.Backend;

/// <summary>Everything <c>knot build</c> lets the caller choose about the C compilation.</summary>
public sealed class CBackendOptions {
    /// <summary>The C compiler to run; null means "look for gcc, clang or cc on PATH".</summary>
    public string? Cc { get; set; }

    /// <summary>Keep the generated C in this directory instead of a temp one.</summary>
    public string? KeepDirectory { get; set; }

    /// <summary>Write the generated C to exactly this file.</summary>
    public string? COutputPath { get; set; }

    /// <summary>Allocate through the Boehm collector (<c>-DKNOT_GC -lgc</c>).</summary>
    public bool Gc { get; set; }

    /// <summary>
    /// A debug build: <c>-O0 -g -DKNOT_DEBUG</c>, which keeps the call stack so a panic prints a
    /// trace. The default is a release build - <c>-O2</c>, no stack, no symbols.
    /// </summary>
    public bool Debug { get; set; }

    /// <summary>Extra directory searched for <c>gc.h</c>.</summary>
    public string? GcInclude { get; set; }

    /// <summary>Extra directory searched for <c>libgc</c>.</summary>
    public string? GcLib { get; set; }
}

/// <summary>
/// Drives the C backend: emit the program, write it next to the runtime header, and hand both to a
/// C compiler. The output is a native executable that needs nothing but libc - which is the point
/// of the backend: a Knot program can now leave knot.exe behind. With <see cref="CBackendOptions.Gc"/>
/// it links the Boehm collector instead, trading that "nothing but libc" property for a program
/// whose memory does not grow without bound while it runs.
/// </summary>
public static class CBackend {
    public static string RuntimeHeaderName => "knot_rt.h";

    /// <summary>
    /// Builds <paramref name="compilation"/> into an executable. Returns the process exit code;
    /// compiler output goes to <paramref name="err"/> (and to <paramref name="out"/> on success).
    /// </summary>
    public static int Build(Compilation compilation, string outputPath, CBackendOptions options,
        TextWriter @out, TextWriter err) {
        // Closures are fine here since C3: every captured variable becomes a heap cell that the
        // closure and the enclosing function share, so capture stays by reference.

        // Where the generated C goes: --c-out names the file itself, --keep-c names a directory,
        // and with neither it lives in a temp directory that is removed once gcc is done.
        string directory;
        string cFile;
        if (options.COutputPath != null) {
            cFile = Path.GetFullPath(options.COutputPath);
            directory = Path.GetDirectoryName(cFile) ?? ".";
        } else {
            directory = options.KeepDirectory ?? Path.Combine(Path.GetTempPath(), "knot-c-" + Environment.ProcessId);
            cFile = Path.Combine(directory, Path.GetFileNameWithoutExtension(outputPath) + ".c");
        }
        Directory.CreateDirectory(directory);
        string headerFile = Path.Combine(directory, RuntimeHeaderName);

        File.WriteAllText(headerFile, KnotRuntimeC.Source, new UTF8Encoding(false));
        File.WriteAllText(cFile, CEmitter.Emit(compilation), new UTF8Encoding(false));

        string output = Path.GetFullPath(outputPath);
        string? outputDirectory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        string compiler = options.Cc ?? FindCCompiler() ?? "gcc";
        var arguments = new List<string> {
            options.Debug ? "-O0" : "-O2", "-std=c99", "-w",
            "-o", output,
            cFile,
            "-lm",
        };
        if (options.Debug) {
            // a debug build keeps the call stack so a panic can print a trace; a release build has
            // neither the array nor the calls (SG_ENTER/SG_LEAVE compile to nothing)
            arguments.Add("-g");
            arguments.Add("-DKNOT_DEBUG");
        }
        if (options.Gc) {
            // Boehm GC: the generated source switches kn_alloc/kn_grow over to GC_MALLOC/GC_REALLOC
            // and calls GC_INIT() first thing in main; -lgc is the static bdwgc library.
            arguments.Add("-DKNOT_GC");
            if (options.GcInclude != null) arguments.Add("-I" + options.GcInclude);
            if (options.GcLib != null) arguments.Add("-L" + options.GcLib);
            arguments.Add("-lgc");
        }

        if (options.KeepDirectory != null || options.COutputPath != null) @out.WriteLine($"knot: wrote {cFile}");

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
            err.WriteLine($"knot: cannot run the C compiler '{compiler}': {ex.Message}");
            err.WriteLine("knot: pass --cc <path-to-gcc> or put gcc on PATH");
            return 1;
        }
        if (process == null) {
            err.WriteLine($"knot: cannot start the C compiler '{compiler}'");
            return 1;
        }

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0) {
            err.WriteLine($"knot: the C compiler failed ({compiler})");
            if (stdout.Length > 0) err.Write(stdout);
            if (stderr.Length > 0) err.Write(stderr);
            if (options.Gc && (stderr.Contains("gc.h") || stderr.Contains("gc_"))) {
                err.WriteLine("knot: --gc needs the Boehm collector (bdwgc); install gc.h and libgc");
                err.WriteLine("knot: or point at them with --gc-include <dir> and --gc-lib <dir>");
            }
            err.WriteLine($"knot: the generated source is in {cFile}");
            return 1;
        }
        if (stderr.Length > 0) err.Write(stderr);

        if (options.KeepDirectory == null && options.COutputPath == null) {
            try { Directory.Delete(directory, recursive: true); } catch (Exception) { /* best effort */ }
        }
        @out.WriteLine($"knot: built {output}");
        return 0;
    }

    private static string? FindCCompiler() {
        foreach (string name in new[] { "gcc", "x86_64-w64-mingw32-gcc", "clang", "cc" }) {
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
