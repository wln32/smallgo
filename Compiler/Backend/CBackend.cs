using System.Diagnostics;
using System.Text;

namespace Knot.Backend;

/// <summary>
/// Drives the C backend: emit the program, write it next to the runtime header, and hand both to a
/// C compiler. The output is a native executable that needs nothing but libc - which is the point
/// of the backend: a Knot program can now leave knot.exe behind.
/// </summary>
public static class CBackend {
    public static string RuntimeHeaderName => "knot_rt.h";

    /// <summary>
    /// Builds <paramref name="compilation"/> into an executable. Returns the process exit code;
    /// compiler output goes to <paramref name="err"/> (and to <paramref name="out"/> on success).
    /// </summary>
    public static int Build(Compilation compilation, string outputPath, string? cc, string? keepDirectory,
        string? cOutputPath, TextWriter @out, TextWriter err) {
        if (compilation.Result.HasClosures) {
            // C2 taught the interpreter closures (a literal plus the scope it captured). A closure
            // needs a heap cell per captured variable, which the C backend does not emit yet.
            err.WriteLine("knot: closures are not supported by the C backend yet - run the program with 'knot run'");
            return 1;
        }

        // Where the generated C goes: --c-out names the file itself, --keep-c names a directory,
        // and with neither it lives in a temp directory that is removed once gcc is done.
        string directory;
        string cFile;
        if (cOutputPath != null) {
            cFile = Path.GetFullPath(cOutputPath);
            directory = Path.GetDirectoryName(cFile) ?? ".";
        } else {
            directory = keepDirectory ?? Path.Combine(Path.GetTempPath(), "knot-c-" + Environment.ProcessId);
            cFile = Path.Combine(directory, Path.GetFileNameWithoutExtension(outputPath) + ".c");
        }
        Directory.CreateDirectory(directory);
        string headerFile = Path.Combine(directory, RuntimeHeaderName);

        File.WriteAllText(headerFile, KnotRuntimeC.Source, new UTF8Encoding(false));
        File.WriteAllText(cFile, CEmitter.Emit(compilation), new UTF8Encoding(false));

        string output = Path.GetFullPath(outputPath);
        string? outputDirectory = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        string compiler = cc ?? FindCCompiler() ?? "gcc";
        var arguments = new List<string> {
            "-O2", "-std=c99", "-w",
            "-o", output,
            cFile,
            "-lm",
        };

        if (keepDirectory != null || cOutputPath != null) @out.WriteLine($"knot: wrote {cFile}");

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
            err.WriteLine($"knot: the generated source is in {cFile}");
            return 1;
        }
        if (stderr.Length > 0) err.Write(stderr);

        if (keepDirectory == null && cOutputPath == null) {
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
