using System.Text;
using System.Text.Json.Nodes;

namespace Knot.Lsp;

/// <summary>
/// LSP base protocol: JSON-RPC messages framed with <c>Content-Length</c> headers over a byte
/// stream. Uses System.Text.Json only (no third party dependency).
/// </summary>
public sealed class JsonRpcConnection {
    private readonly Stream _input;
    private readonly Stream _output;

    /// <summary>
    /// Messages read by the background reader. The server loop waits on this with a timeout, so it
    /// can do timed work (a debounced recompile) while the client is silent — reading stdin cannot
    /// be interrupted, so the reading happens on its own thread.
    /// </summary>
    private readonly System.Collections.Concurrent.BlockingCollection<JsonNode?> _incoming = new();

    /// <summary>Set once the background reader reached end of stream.</summary>
    private volatile bool _readerStarted;

    public JsonRpcConnection(Stream input, Stream output) {
        _input = input;
        _output = output;
    }

    /// <summary>Starts the thread that turns the byte stream into messages on the queue.</summary>
    public void StartReader() {
        if (_readerStarted) return;
        _readerStarted = true;
        var thread = new Thread(() => {
            try {
                while (true) {
                    var message = Read();
                    _incoming.Add(message);            // null = end of stream
                    if (message == null) return;
                }
            } catch (Exception) {
                _incoming.Add(null);
            }
        }) {
            IsBackground = true,
            Name = "knot-lsp-reader",
        };
        thread.Start();
    }

    /// <summary>
    /// The next message, waiting at most <paramref name="timeout"/> for it. Returns false when the
    /// wait timed out (the queue is still open).
    /// </summary>
    public bool TryRead(TimeSpan timeout, out JsonNode? message, out bool closed) {
        message = null;
        closed = false;
        int milliseconds = (int)Math.Max(0, timeout.TotalMilliseconds);
        if (!_incoming.TryTake(out message, milliseconds)) return false;
        if (message == null) {
            closed = true;
            return true;
        }
        return true;
    }

    /// <summary>Reads one message, or null when the client closed the stream.</summary>
    public JsonNode? Read() {
        int contentLength = -1;
        var headerLine = new List<byte>();

        while (true) {
            int b = _input.ReadByte();
            if (b < 0) return null;            // stream closed
            if (b != '\n') {
                headerLine.Add((byte)b);
                continue;
            }
            string line = Encoding.ASCII.GetString(headerLine.ToArray()).TrimEnd('\r');
            headerLine.Clear();
            if (line.Length == 0) break;        // blank line: headers are done
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) {
                if (int.TryParse(line.Substring("Content-Length:".Length).Trim(), out int parsed)) {
                    contentLength = parsed;
                }
            }
        }

        if (contentLength < 0) return null;

        var body = new byte[contentLength];
        int read = 0;
        while (read < contentLength) {
            int n = _input.Read(body, read, contentLength - read);
            if (n <= 0) return null;
            read += n;
        }

        try {
            return JsonNode.Parse(Encoding.UTF8.GetString(body));
        } catch (Exception) {
            // a malformed message must not kill the server; the caller logs and continues
            return new JsonObject();
        }
    }

    public void Write(JsonNode message) {
        byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        _output.Write(header, 0, header.Length);
        _output.Write(body, 0, body.Length);
        _output.Flush();
    }

    public void Respond(JsonNode? id, JsonNode? result) {
        var message = new JsonObject {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result,
        };
        Write(message);
    }

    public void RespondError(JsonNode? id, int code, string message) {
        Write(new JsonObject {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });
    }

    public void Notify(string method, JsonNode? parameters) {
        var message = new JsonObject {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters != null) message["params"] = parameters;
        Write(message);
    }
}

/// <summary>Small helpers for reading and building the JSON shapes LSP uses.</summary>
public static class LspJson {
    public static string? Str(JsonNode? node, string name) =>
        node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(JsonNode? node, string name) =>
        node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<int>(out var i) ? i : null;

    public static bool? Bool(JsonNode? node, string name) =>
        node is JsonObject obj && obj[name] is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;

    public static JsonNode? Obj(JsonNode? node, string name) =>
        node is JsonObject obj ? obj[name] : null;

    /// <summary>Builds an LSP range from a 0-based start position plus a length in characters.</summary>
    public static JsonObject Range(int line, int character, int length) => new JsonObject {
        ["start"] = new JsonObject { ["line"] = line, ["character"] = character },
        ["end"] = new JsonObject { ["line"] = line, ["character"] = character + Math.Max(length, 1) },
    };

    public static JsonObject Location(string uri, int line, int character, int length) => new JsonObject {
        ["uri"] = uri,
        ["range"] = Range(line, character, length),
    };

    /// <summary>Converts a local path to a file:// URI (the form LSP uses).</summary>
    public static string ToUri(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    /// <summary>
    /// Converts a file:// URI back to a local path. Clients spell these two ways:
    /// <c>file:///C:/x/y.knot</c> (which <see cref="Uri.LocalPath"/> handles) and
    /// <c>file:///c%3A/x/y.knot</c> (what VS Code sends, which .NET turns into <c>/c:/x/y.knot</c>
    /// because the percent-encoded colon is data to it) — so a leading slash in front of a drive
    /// letter is dropped and the path is normalised.
    /// </summary>
    public static string? ToPath(string uri) {
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        string local;
        try {
            local = new Uri(uri).LocalPath;
        } catch (Exception) {
            return null;
        }
        if (local.Length >= 3 && local[0] == '/' && char.IsLetter(local[1]) && local[2] == ':') {
            local = local.Substring(1);   // "/c:/x/y.knot" → "c:/x/y.knot"
        }
        try {
            return Path.GetFullPath(local);
        } catch (Exception) {
            return null;
        }
    }
}
