using Knot.Lsp;

namespace Knot.Cli;

/// <summary>
/// Entry point of <c>knot-lsp.exe</c>: the language server on stdin/stdout, Content-Length
/// framed JSON-RPC. It used to be <c>knot lsp</c>; keeping the server in its own executable is
/// what lets the compiler CLI stay free of System.Text.Json and the LSP loop.
/// </summary>
internal static class LspMain {
    private const string Version = "knot-lsp 0.1.0";

    private static int Main(string[] args) {
        // 'knot-lsp lsp' is accepted so an old editor configuration keeps working
        foreach (var arg in args) {
            switch (arg) {
                case "version":
                case "--version":
                    Console.WriteLine(Version);
                    return 0;
                case "help":
                case "--help":
                case "-h":
                    PrintUsage();
                    return 0;
            }
        }

        // stdout carries the protocol: nothing may ever write to it but the connection
        var connection = new JsonRpcConnection(Console.OpenStandardInput(), Console.OpenStandardOutput());
        return new LspServer(connection, Console.Error).Run();
    }

    private static void PrintUsage() => Console.WriteLine(
        """
        knot-lsp - the Knot language server (LSP over stdin/stdout)

        usage:
          knot-lsp              serve LSP on stdin/stdout (what an editor spawns)
          knot-lsp version      print the version

        This is a separate program from knot.exe on purpose: the compiler CLI does not link
        System.Text.Json or the LSP loop. Editors should start knot-lsp, not "knot lsp".
        """);
}
