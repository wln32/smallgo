using System.Text.Json.Nodes;
using Knot.Diagnostics;
using Knot.Semantics;

namespace Knot.Lsp;

/// <summary>
/// A small language server for Knot. Transport, document sync, diagnostics and three queries
/// (hover, definition, document symbols). Everything it answers comes from the same compiler
/// pipeline the CLI uses — see <see cref="Driver.Compile"/>.
/// </summary>
public sealed class LspServer {
    private readonly JsonRpcConnection _connection;
    private readonly TextWriter _log;
    private readonly DocumentStore _documents = new();
    private readonly CompileOptions _options;

    private Compilation? _compilation;
    private bool _shutdownRequested;
    private bool _exitRequested;

    /// <summary>The document being worked on: its folder defines the program.</summary>
    private string? _activePath;

    /// <summary>Files we published diagnostics for, so files leaving the program get cleared.</summary>
    private readonly HashSet<string> _published = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Compile results of programs that did not change, and the parse trees behind them.</summary>
    private readonly CompilationCache _cache;

    /// <summary>Every node's span per file, so a diagnostic can mark the whole construct.</summary>
    private Dictionary<string, Dictionary<int, Knot.Syntax.NodeSpans.Span>> _spans =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The text of each compiled file: spans are trimmed against it.</summary>
    private Dictionary<string, string> _sources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Wait this long after the last keystroke before compiling again.</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(200);

    private bool _dirty;
    private DateTime _compileAt;

    public LspServer(JsonRpcConnection connection, TextWriter log) {
        _connection = connection;
        _log = log;
        // never let the compiler write to stdout: that stream carries the protocol
        _options = CompileOptions.Silent();
        _options.MaxComptimeSteps = 1_000_000;
        _options.ParseCache = new Knot.Modules.ParseCache();
        _cache = new CompilationCache(_documents);
    }

    public int Run() {
        _connection.StartReader();
        while (!_exitRequested) {
            // typing is debounced: compile once the keyboard has been quiet for a moment. Edits
            // never make a request wait for that — a request flushes the change first.
            if (_dirty && DateTime.UtcNow >= _compileAt) FlushPending();

            TimeSpan wait = _dirty
                ? _compileAt - DateTime.UtcNow
                : TimeSpan.FromMilliseconds(250);
            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;

            JsonNode? message;
            bool closed;
            try {
                if (!_connection.TryRead(wait, out message, out closed)) continue;   // timed out
            } catch (Exception ex) {
                Log($"read failed: {ex.Message}");
                break;
            }
            if (closed) break;                     // client closed the stream

            JsonNode? id = LspJson.Obj(message, "id");
            string? method = LspJson.Str(message, "method");
            JsonNode? parameters = LspJson.Obj(message, "params");

            if (method == null) continue; // a response to us: nothing to do

            try {
                Dispatch(method, id, parameters);
            } catch (Exception ex) {
                Log($"{method} failed: {ex}");
                if (id != null) _connection.RespondError(id, -32603, $"internal error: {ex.Message}");
            }
        }
        // LSP: exiting after a proper shutdown is a success, otherwise it is an error
        return _exitRequested && !_shutdownRequested ? 1 : 0;
    }

    /// <summary>A change is waiting: compile it now. Requests call this so they never see a stale program.</summary>
    private void FlushPending() {
        if (!_dirty) return;
        _dirty = false;
        Recompile();
    }

    private void Dispatch(string method, JsonNode? id, JsonNode? parameters) {
        switch (method) {
            case "initialize":
                HandleInitialize(id, parameters);
                break;
            case "initialized":
                break;
            case "shutdown":
                _shutdownRequested = true;
                _connection.Respond(id, null);
                break;
            case "exit":
                _exitRequested = true;
                break;
            case "textDocument/didOpen":
                HandleDidOpen(parameters);
                break;
            case "textDocument/didChange":
                HandleDidChange(parameters);
                break;
            case "textDocument/didClose":
                HandleDidClose(parameters);
                break;
            case "textDocument/didSave":
                Recompile();
                break;
            case "textDocument/hover":
                HandleHover(id, parameters);
                break;
            case "textDocument/completion":
                HandleCompletion(id, parameters);
                break;
            case "textDocument/definition":
                HandleDefinition(id, parameters);
                break;
            case "textDocument/references":
                HandleReferences(id, parameters);
                break;
            case "textDocument/prepareRename":
                HandlePrepareRename(id, parameters);
                break;
            case "textDocument/rename":
                HandleRename(id, parameters);
                break;
            case "textDocument/foldingRange":
                HandleFoldingRange(id, parameters);
                break;
            case "textDocument/semanticTokens/full":
                HandleSemanticTokens(id, parameters);
                break;
            case "textDocument/codeAction":
                HandleCodeAction(id, parameters);
                break;
            case "textDocument/documentSymbol":
                HandleDocumentSymbol(id, parameters);
                break;
            default:
                // a request we do not know must be answered, a notification silently dropped
                if (id != null) _connection.RespondError(id, -32601, $"method not found: {method}");
                break;
        }
    }

    // ------------------------------------------------------------- lifecycle

    private void HandleInitialize(JsonNode? id, JsonNode? parameters) {
        // the workspace folder tells us which .knot files belong to the program
        string? rootUri = LspJson.Str(parameters, "rootUri");
        string? rootPath = rootUri == null ? null : LspJson.ToPath(rootUri);
        if (rootPath == null && parameters is JsonObject obj && obj["workspaceFolders"] is JsonArray folders && folders.Count > 0) {
            string? folderUri = LspJson.Str(folders[0], "uri");
            rootPath = folderUri == null ? null : LspJson.ToPath(folderUri);
        }
        _documents.SetWorkspace(rootPath);
        var settings = LspJson.Obj(parameters, "initializationOptions");
        string? scope = LspJson.Str(settings, "scope");
        if (scope != null) {
            // a client says "package"; the store calls that "directory"
            _documents.Scope = scope == "package" ? "directory" : scope;
        }

        var capabilities = new JsonObject {
            // 1 = full sync: Knot compiles the whole program on every change
            ["textDocumentSync"] = 1,
            ["hoverProvider"] = true,
            ["definitionProvider"] = true,
            ["documentSymbolProvider"] = true,
            ["completionProvider"] = new JsonObject {
                ["triggerCharacters"] = new JsonArray { (JsonNode)".", (JsonNode)"?" },
                ["resolveProvider"] = false,
            },
            ["referencesProvider"] = true,
            ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
            ["foldingRangeProvider"] = true,
            ["semanticTokensProvider"] = new JsonObject {
                ["legend"] = SemanticTokensProvider.Legend(),
                ["full"] = true,
            },
            ["codeActionProvider"] = new JsonObject {
                ["codeActionKinds"] = new JsonArray { (JsonNode)"quickfix" },
            },
        };
        _connection.Respond(id, new JsonObject {
            ["capabilities"] = capabilities,
            ["serverInfo"] = new JsonObject {
                ["name"] = "knot",
                ["version"] = Comptime.ComptimeHost.CompilerVersion,
            },
        });
    }

    // ---------------------------------------------------------- documents

    private void HandleDidOpen(JsonNode? parameters) {
        var document = LspJson.Obj(parameters, "textDocument");
        string? uri = LspJson.Str(document, "uri");
        string? text = LspJson.Str(document, "text");
        string? path = uri == null ? null : LspJson.ToPath(uri);
        if (path == null) {
            Log($"didOpen: cannot turn '{uri}' into a local path");
            return;
        }

        _documents.Open(path, text ?? "");
        Log($"didOpen {path}");
        // a standard library copy the editor was pointed at is not a program of its own: the
        // package is already compiled into whichever program imported it, and switching to the
        // copy would compile that one file alone - which is how hovering a parameter inside it
        // used to answer nothing
        string? stdPackage = Knot.Stdlib.Stdlib.DisplayPathOf(path);
        if (stdPackage != null) {
            Log($"{path} is the standard library package {stdPackage}: keeping the current program");
            return;
        }
        _activePath = path;
        Recompile();
    }

    private void HandleDidChange(JsonNode? parameters) {
        var document = LspJson.Obj(parameters, "textDocument");
        string? uri = LspJson.Str(document, "uri");
        string? path = uri == null ? null : LspJson.ToPath(uri);
        var changes = parameters is JsonObject obj && obj["contentChanges"] is JsonArray array ? array : null;
        if (path == null || changes == null || changes.Count == 0) return;

        // textDocumentSync = 1 (full): the last change carries the whole buffer
        string text = LspJson.Str(changes[changes.Count - 1], "text") ?? "";
        _documents.Change(path, text);
        if (Knot.Stdlib.Stdlib.DisplayPathOf(path) != null) {
            // the compiled copy is the one embedded in this executable: an edit to the file the
            // editor opened changes nothing, and must not take the program down with it
            Log($"{path} is a written-out standard library copy: the edit is ignored");
            return;
        }
        _activePath = path;
        // typing is debounced (see Run): compile after a short quiet period, or immediately when a
        // request needs the result
        _dirty = true;
        _compileAt = DateTime.UtcNow + Debounce;
    }

    private void HandleDidClose(JsonNode? parameters) {
        var document = LspJson.Obj(parameters, "textDocument");
        string? uri = LspJson.Str(document, "uri");
        string? path = uri == null ? null : LspJson.ToPath(uri);
        if (path == null) return;

        _documents.Close(path);
        if (_activePath == Path.GetFullPath(path)) _activePath = _documents.OpenPaths.FirstOrDefault();
        _dirty = false;
        Recompile();
    }

    /// <summary>
    /// Recompiles the program and publishes diagnostics for every known file. Nothing is compiled
    /// when the program is identical to one that was already compiled — switching tabs or saving
    /// without editing then costs a few stats.
    /// </summary>
    private void Recompile() {
        var cached = _cache.TryGet(_activePath, Log);
        if (cached != null) {
            Log("reusing the cached compilation");
            _compilation = cached;
            BuildSpans();
            PublishDiagnostics();
            return;
        }
        try {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _compilation = Driver.Compile(_documents.Snapshot(_activePath), _options);
            watch.Stop();
            var parses = _options.ParseCache!;
            Log($"compiled {_compilation.Parsed.Count} file(s) in {watch.ElapsedMilliseconds} ms " +
                $"(parsed {parses.ParseCount}, reused {parses.HitCount})");
        } catch (Exception ex) {
            // a compiler bug must not take the server down
            Log($"compile failed: {ex}");
            _compilation = null;
            return;
        }
        _cache.Remember(_activePath, _compilation);
        BuildSpans();
        PublishDiagnostics();
    }

    /// <summary>Indexes every node's source span, so a diagnostic can underline a whole construct.</summary>
    private void BuildSpans() {
        _spans = _compilation == null
            ? new Dictionary<string, Dictionary<int, Knot.Syntax.NodeSpans.Span>>(StringComparer.OrdinalIgnoreCase)
            : Knot.Syntax.NodeSpans.Build(_compilation.Parsed);
        _sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_compilation == null) return;
        foreach (var file in _compilation.Parsed) _sources[file.Path] = file.Source;
    }

    // ---------------------------------------------------------- diagnostics

    private void PublishDiagnostics() {
        var compilation = _compilation;
        if (compilation == null) return;

        var byFile = new Dictionary<string, List<Diagnostic>>();
        foreach (var diagnostic in compilation.Diagnostics.Sorted()) {
            // a diagnostic without a position (an import that cannot be resolved, a broken
            // knot.mod) is shown on the document the user is working on
            string file = diagnostic.Pos.Line <= 0 && _activePath != null ? _activePath : EditorPath(diagnostic.Pos.File);
            if (!byFile.TryGetValue(file, out var list)) {
                list = new List<Diagnostic>();
                byFile[file] = list;
            }
            list.Add(diagnostic);
        }

        // every file of the program gets a publish, so an empty array clears stale squiggles
        var paths = new HashSet<string>(_documents.ProgramPaths(_activePath), StringComparer.OrdinalIgnoreCase);
        foreach (var path in byFile.Keys) paths.Add(path);

        foreach (var path in paths) {
            var items = new JsonArray();
            if (byFile.TryGetValue(path, out var diagnostics)) {
                foreach (var diagnostic in diagnostics) items.Add(ToLspDiagnostic(diagnostic));
            }
            Publish(path, items);
            _published.Add(path);
        }

        // files that dropped out of the program (folder changed, document closed) are cleared
        foreach (var path in _published.ToList()) {
            if (paths.Contains(path)) continue;
            Publish(path, new JsonArray());
            _published.Remove(path);
        }
    }

    /// <summary>
    /// A file path as an absolute one. Files the compiler discovered inside an imported package
    /// are reported relative to the module root (so command line output stays portable), which
    /// has to be resolved before it can become an editor URI or be compared with a document path.
    /// </summary>
    private string AbsolutePath(string file) {
        if (Path.IsPathRooted(file)) return file;
        string root = _compilation?.Packages?.Module.Root ?? Directory.GetCurrentDirectory();
        try {
            return Path.GetFullPath(Path.Combine(root, file));
        } catch (Exception) {
            return file;
        }
    }

    /// <summary>
    /// The path the editor knows a compiled file by. A standard library file has no path of its own
    /// - it is embedded in this executable - so the editor was pointed at the copy the compiler
    /// wrote out for it (see <see cref="Knot.Stdlib.Stdlib.PathOnDisk"/>); everything else is the
    /// file the compilation read. Requests arrive with these paths, so every lookup that goes from
    /// a document to a compiled file has to go through here.
    /// </summary>
    private string EditorPath(string file) =>
        Knot.Stdlib.Stdlib.PathOnDisk(file) ?? AbsolutePath(file);

    /// <summary>The URI of a file a feature points at: see <see cref="EditorPath"/>.</summary>
    private string UriFor(string file) => LspJson.ToUri(EditorPath(file));

    /// <summary>
    /// Two paths that name the same file. Clients spell the drive letter their own way (VS Code
    /// sends <c>file:///c%3A/...</c>, Path APIs produce <c>C:\...</c>), and a file's path is only
    /// ever compared with another, so the platform's own rules for ignoring case decide.
    /// </summary>
    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void Publish(string path, JsonArray items) {
        _connection.Notify("textDocument/publishDiagnostics", new JsonObject {
            ["uri"] = UriFor(path),
            ["diagnostics"] = items,
        });
    }

    /// <summary>
    /// The editor range of a diagnostic. The tightest AST node that starts at the diagnostic's
    /// position wins (that is the construct the message talks about); a node's span is trimmed of
    /// the trailing whitespace it inherited from "the next token", and a diagnostic with no node at
    /// all keeps the identifier it points at, or one character.
    /// </summary>
    private JsonObject DiagnosticRange(SourcePos pos) {
        int length = 1;
        var occurrence = _compilation?.Result.OccurrenceAt(pos);
        if (occurrence != null) length = occurrence.Length;
        string? fileSource = _sources.TryGetValue(pos.File, out var fileText) ? fileText : null;

        if (_spans.TryGetValue(pos.File, out var spans) && spans.TryGetValue(pos.Offset, out var span) &&
            span.End.Offset > pos.Offset) {
            string? source = fileSource;
            int endOffset = span.End.Offset;
            if (source != null) {
                // a span ends where the next token starts, which may be a newline away
                while (endOffset > span.Start.Offset && endOffset <= source.Length && char.IsWhiteSpace(source[endOffset - 1])) {
                    endOffset--;
                }
            }
            if (endOffset > span.Start.Offset) {
                // the span may reach back past the reported position: 'b.secret' for a message about
                // the member, which is reported at the dot
                var (startLine, startCharacter) = OffsetToLineCharacter(source, span.Start, Math.Min(span.Start.Offset, pos.Offset));
                var (endLine, endCharacter) = OffsetToLineCharacter(source, span.End, endOffset);
                return new JsonObject {
                    ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
                    ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
                };
            }
        }
        // no node and no recorded name (a duplicate declaration never got a symbol): the identifier
        // written at that position is still the thing the message is about
        if (fileSource != null) {
            int end = pos.Offset;
            while (end < fileSource.Length && (char.IsLetterOrDigit(fileSource[end]) || fileSource[end] == '_' || fileSource[end] == '?')) {
                end++;
            }
            if (end > pos.Offset) length = end - pos.Offset;
        }
        return LspJson.Range(Math.Max(0, pos.Line - 1), Math.Max(0, pos.Column - 1), length);
    }

    /// <summary>
    /// An offset as a 0-based (line, character). The hint is the position the compiler recorded, so
    /// no scanning is needed unless the span was trimmed back off its own end.
    /// </summary>
    private static (int Line, int Character) OffsetToLineCharacter(string? source, SourcePos hint, int offset) {
        if (offset == hint.Offset) return (Math.Max(0, hint.Line - 1), Math.Max(0, hint.Column - 1));
        int line = 0;
        int lineStart = 0;
        for (int i = 0; i < offset && source != null && i < source.Length; i++) {
            if (source[i] != '\n') continue;
            line++;
            lineStart = i + 1;
        }
        return (line, offset - lineStart);
    }

    private JsonNode ToLspDiagnostic(Diagnostic diagnostic) {
        SourcePos pos = diagnostic.Pos;
        int line = Math.Max(0, pos.Line - 1);
        int character = Math.Max(0, pos.Column - 1);

        // underline the construct the message is about: the whole `comptime (…)`, the whole
        // `p.hidden`, the whole offending expression — not just its first character
        var range = DiagnosticRange(pos);

        var message = diagnostic.Message;
        if (!string.IsNullOrEmpty(diagnostic.Context)) message += $"\n({diagnostic.Context})";

        return new JsonObject {
            ["range"] = range,
            ["severity"] = diagnostic.Severity == Severity.Error ? 1 : 2,
            ["source"] = "knot",
            ["message"] = message!,
        };
    }

    // --------------------------------------------------------------- queries

    /// <summary>
    /// Makes sure a request's file is part of the current program. The editor never says which tab
    /// the user switched to (and switching tabs sends nothing at all), so the document a request is
    /// about becomes the active one and the program is rebuilt around it — otherwise hovering a
    /// second package would answer "not part of the current program".
    /// </summary>
    private bool EnsureCompiled(string? path) {
        FlushPending();                                    // a pending edit is compiled first
        if (path == null) return false;
        if (InProgram(path)) return true;
        // a written-out standard library copy is never a program root: it answers from the program
        // that imported it, and when nothing did, there is nothing to compile for it
        if (Knot.Stdlib.Stdlib.DisplayPathOf(path) != null) return false;
        if (!_documents.IsOpen(path)) return false;        // not a buffer: nothing we can compile for
        if (_activePath == path) return false;             // already tried this one
        _activePath = path;
        Log($"switching the program to {path}");
        Recompile();
        return InProgram(path);
    }

    private bool InProgram(string path) =>
        _compilation != null && _compilation.Parsed.Any(f => SamePath(EditorPath(f.Path), path));

    /// <summary>Resolves a request's (path, position) into a source position of the current compile.</summary>
    private (string? Path, SourcePos Pos) ResolvePosition(JsonNode? parameters) {
        var document = LspJson.Obj(parameters, "textDocument");
        string? uri = LspJson.Str(document, "uri");
        string? path = uri == null ? null : LspJson.ToPath(uri);
        var position = LspJson.Obj(parameters, "position");
        if (path == null || position == null) return (null, SourcePos.None);

        int line = LspJson.Int(position, "line") ?? 0;
        int character = LspJson.Int(position, "character") ?? 0;

        // use the text that was actually compiled: it may be an open buffer, not the file on disk
        EnsureCompiled(path);
        var parsed = _compilation?.Parsed.FirstOrDefault(f => SamePath(EditorPath(f.Path), path));
        if (parsed == null) {
            Log($"{path} is not part of the current program ({_compilation?.Parsed.Count ?? 0} file(s))");
            return (path, SourcePos.None);
        }
        return (path, new LineIndex(parsed.Source).ToSourcePos(parsed.Path, line, character));
    }

    private void HandleHover(JsonNode? id, JsonNode? parameters) {
        var (path, pos) = ResolvePosition(parameters);
        var occurrence = _compilation?.Result.OccurrenceAt(pos);
        var symbol = occurrence?.Symbol;
        if (occurrence == null || symbol == null) {
            // a package name is not a value: hover explains which package it is
            var package = _compilation?.Result.PackageRefAt(pos);
            if (package != null) {
                _connection.Respond(id, new JsonObject {
                    ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = PackageHover(package) },
                    ["range"] = PositionRange(package.Position, package.Length),
                });
                return;
            }
            // a keyword, a builtin function or a builtin type: they have no declaration in the
            // source, so there is no symbol to describe - the language surface describes them
            if (BuiltinHover(path, pos) is { } builtin) {
                _connection.Respond(id, new JsonObject {
                    ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = builtin.Value },
                    ["range"] = PositionRange(builtin.Start, builtin.Length),
                });
                return;
            }
            _connection.Respond(id, null);
            return;
        }

        string kind = symbol.Kind.ToString().ToLowerInvariant();
        string owner = symbol.Owner != null ? $" in {symbol.Owner.Name}" : "";
        // an 'extern func' is provided by C: say so, and name the C symbol it calls
        string externNote = "";
        var externFunction = symbol.Kind == SymbolKind.Function
            ? _compilation?.Result.Functions.Values.FirstOrDefault(f => f.IsExtern && ReferenceEquals(f.Symbol, symbol))
            : null;
        if (externFunction != null) {
            string cName = externFunction.ExternName ?? externFunction.Name;
            externNote = cName == externFunction.Name
                ? ", extern: C provides it"
                : $", extern: C symbol '{cName}'";
        }
        // a type parameter is its own kind of thing: 'T : type parameter of Iterator', not 'T : <error>'
        string typeText = symbol.Kind == SymbolKind.TypeParameter ? "type parameter" : symbol.DisplayType;
        // A use of a template is not the template: 'Add(2, 3)' is 'Add[int64]' - the type arguments
        // written out or inferred - and the members of 'Box[int64]' have that instance's types.
        // The occurrence points at the declaration so that definition and rename keep working;
        // what the use became is what an editor should show.
        string instanceNote = "";
        if (occurrence.Instance is { } instance && ConcreteUse(symbol, instance) is { } concrete) {
            typeText = concrete;
            // 'iter.Iterator.Where[int64, iter.ListIter[int64]]' becomes 'Where[int64, …]': the
            // package prefix goes, and the dot inside a type argument is not a package separator
            int bracket = instance.IndexOf('[');
            string instanceHead = bracket < 0 ? instance : instance.Substring(0, bracket);
            string instanceName = instanceHead.Substring(instanceHead.LastIndexOf('.') + 1) +
                                  (bracket < 0 ? "" : instance.Substring(bracket));
            var classes = _compilation?.Result.Classes;
            if (symbol.Kind is SymbolKind.Property or SymbolKind.Method && classes?.TryGetValue(instance, out var ownerClass) == true) {
                owner = $" in {ownerClass.Name}";       // 'v in Box[int64]', not 'v in Box'
            }
            if (symbol.Kind is SymbolKind.Function or SymbolKind.Method) {
                // a member of a class instance is made concrete by the class ('Box[int64]'); a
                // generic function or method is an instance of its own ('Map[int64, string]')
                instanceNote = symbol.Kind == SymbolKind.Method && classes?.ContainsKey(instance) == true
                    ? $"\nthe template is `{symbol.Name} : {symbol.DisplayType}`"
                    : $"\ninstantiated as `{instanceName}` from `{symbol.Name} : {symbol.DisplayType}`";
            }
        }
        // where the declaration lives, when that is not the file being read: for a name that came
        // from another package - or from the standard library, which has no file of its own - this
        // is the difference between "declared at line 245" and knowing what you are looking at
        string declaredIn = "";
        if (symbol.Declaration.File.Length > 0 &&
            !string.Equals(symbol.Declaration.File, occurrence.Position.File, StringComparison.OrdinalIgnoreCase)) {
            declaredIn = Knot.Stdlib.Stdlib.IsStdPath(symbol.Declaration.File)
                ? $", in the standard library ({symbol.Declaration.File})"
                : $", in {symbol.Declaration.File}";
        }
        string value = $"```knot\n{symbol.Name} : {typeText}\n```\n" +
                       $"{kind}{owner} — declared at line {symbol.Declaration.Line}{declaredIn}{externNote}{instanceNote}";

        _connection.Respond(id, new JsonObject {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = value },
            ["range"] = RangeOf(occurrence),
        });
    }

    /// <summary>
    /// What a use of a template resolved to, in the words an editor shows: the signature of the
    /// instance for a generic function or method ('func(a int64, b int64) int64'), the instance
    /// itself for a generic class, and the instance's type for a member read through it. Null
    /// when the instance has nothing to add - the declaration is the whole answer.
    /// </summary>
    private string? ConcreteUse(Symbol symbol, string instance) {
        var result = _compilation?.Result;
        if (result == null) return null;
        if (result.Functions.TryGetValue(instance, out var function)) return function.ConcreteSignature();
        if (!result.Classes.TryGetValue(instance, out var cls)) return null;
        switch (symbol.Kind) {
            case SymbolKind.Class:
                return "class " + cls.Name;
            case SymbolKind.Property:
                return cls.PropertyByName.TryGetValue(symbol.Name, out var property) ? property.Type.Display : null;
            case SymbolKind.Method:
                return cls.Methods.TryGetValue(symbol.Name, out var method) ? method.ConcreteSignature() : null;
        }
        return null;
    }

    /// <summary>
    /// Hover for a name that has no declaration: a keyword, a builtin function or a builtin type.
    /// The word under the cursor is taken from the source, since there is no symbol to ask.
    /// </summary>
    private (string Value, SourcePos Start, int Length)? BuiltinHover(string? path, SourcePos pos) {
        if (path == null || pos.Line <= 0) return null;
        if (!_sources.TryGetValue(pos.File, out var source)) return null;

        int offset = OffsetOf(source, pos);
        if (offset < 0 || offset > source.Length) return null;
        // the cursor has to be on a word: sitting on the '[' of 'Map[U]' is not a use of anything,
        // and walking back to 'Map' there would answer with the builtin type of that name
        if (offset < source.Length && !IsWordChar(source[offset])) return null;
        int start = offset < source.Length ? offset : offset - 1;
        while (start > 0 && IsWordChar(source[start - 1])) start--;
        int end = start;
        while (end < source.Length && IsWordChar(source[end])) end++;
        if (start >= end) return null;

        string word = source.Substring(start, end - start);
        string? value = null;
        if (LanguageSurface.DescribeKeyword(word) is { } keyword) {
            value = $"```knot\n{word}\n```\nkeyword — {keyword}";
        } else if (LanguageSurface.FindBuiltin(word) is { } builtin) {
            value = $"```knot\n{builtin.Signature}\n```\nbuiltin function — {builtin.Doc}";
        } else if (LanguageSurface.DescribeBuiltinType(word) is { } type) {
            value = $"```knot\n{word}\n```\nbuiltin type — {type}";
        }
        if (value == null) return null;

        var startPos = PositionAt(source, start);
        return (value, startPos, end - start);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>The source offset a 1-based line/column points at.</summary>
    private static int OffsetOf(string source, SourcePos pos) {
        int line = 1;
        int at = 0;
        while (line < pos.Line && at < source.Length) {
            if (source[at] == '\n') line++;
            at++;
        }
        return Math.Min(source.Length, at + Math.Max(0, pos.Column - 1));
    }

    /// <summary>The 1-based position of a source offset.</summary>
    private static SourcePos PositionAt(string source, int offset) {
        int line = 1;
        int column = 1;
        for (int i = 0; i < offset && i < source.Length; i++) {
            if (source[i] == '\n') { line++; column = 1; } else { column++; }
        }
        return new SourcePos("", line, column, offset);
    }
    private static string PackageHover(PackageReference package) {
        string where = package.DeclaredAt.Line > 0
            ? $"declared at line {package.DeclaredAt.Line}"
            : "no package clause";
        string files = package.FileCount == 1 ? "1 file" : $"{package.FileCount} files";
        return $"```knot\npackage {package.PackageName}\n```\n" +
               $"import path `{package.ImportPath}` — {files}, {where}";
    }

    private void HandleCompletion(JsonNode? id, JsonNode? parameters) {
        var (path, pos) = ResolvePosition(parameters);
        var parsed = path == null ? null : _compilation?.Parsed.FirstOrDefault(f => SamePath(EditorPath(f.Path), path));
        if (path == null || parsed == null || _compilation == null) {
            _connection.Respond(id, new JsonObject { ["isIncomplete"] = false, ["items"] = new JsonArray() });
            return;
        }

        var items = CompletionProvider.Build(_compilation, parsed.Path, parsed.Source, pos.Offset);
        _connection.Respond(id, new JsonObject {
            ["isIncomplete"] = false,
            ["items"] = items,
        });
    }

    private void HandleDefinition(JsonNode? id, JsonNode? parameters) {
        var (_, pos) = ResolvePosition(parameters);
        var symbol = _compilation?.Result.OccurrenceAt(pos)?.Symbol;
        if (symbol == null) {
            // a package name jumps to the 'package X' clause of the package it names
            var package = _compilation?.Result.PackageRefAt(pos);
            if (package != null && package.FirstFile.Length > 0) {
                var target = package.DeclaredAt.Line > 0 ? package.DeclaredAt : SourcePos.None;
                string file = target.Line > 0 ? target.File : package.FirstFile;
                _connection.Respond(id, LspJson.Location(
                    UriFor(file),
                    Math.Max(0, target.Line - 1),
                    Math.Max(0, target.Column - 1),
                    package.PackageName.Length));
                return;
            }
            _connection.Respond(id, null);
            return;
        }
        var declaration = symbol.Declaration;
        _connection.Respond(id, LspJson.Location(
            UriFor(declaration.File),
            Math.Max(0, declaration.Line - 1),
            Math.Max(0, declaration.Column - 1),
            symbol.Name.Length));
    }

    private void HandleReferences(JsonNode? id, JsonNode? parameters) {
        var (_, pos) = ResolvePosition(parameters);
        var symbol = _compilation?.Result.OccurrenceAt(pos)?.Symbol;
        if (symbol == null) {
            _connection.Respond(id, new JsonArray());
            return;
        }

        // context.includeDeclaration tells us whether the declaration belongs in the list
        bool includeDeclaration = LspJson.Bool(LspJson.Obj(parameters, "context"), "includeDeclaration") ?? true;
        _connection.Respond(id, ReferencesProvider.Locations(symbol, includeDeclaration, UriFor));
    }

    /// <summary>
    /// True when a symbol belongs to the standard library. Its source ships inside this executable
    /// rather than in a file the program owns, so it must not be renamed: the edits would be sent
    /// to a file the editor is not editing, and the next compiler would not have them anyway.
    /// </summary>
    private static bool IsStdlibSymbol(Symbol? symbol) =>
        symbol != null && Knot.Stdlib.Stdlib.IsStdPath(symbol.Declaration.File);

    private void HandlePrepareRename(JsonNode? id, JsonNode? parameters) {
        var (_, pos) = ResolvePosition(parameters);
        var occurrence = _compilation?.Result.OccurrenceAt(pos);
        // null tells the editor that this position cannot be renamed
        _connection.Respond(id,
            occurrence?.Symbol == null || IsStdlibSymbol(occurrence.Symbol)
                ? null
                : ReferencesProvider.PrepareRename(occurrence!));
    }

    private void HandleRename(JsonNode? id, JsonNode? parameters) {
        var (_, pos) = ResolvePosition(parameters);
        var symbol = _compilation?.Result.OccurrenceAt(pos)?.Symbol;
        if (symbol == null) {
            _connection.RespondError(id, -32602, "there is no known symbol at this position");
            return;
        }

        if (IsStdlibSymbol(symbol)) {
            _connection.RespondError(id, -32602, "a standard library symbol cannot be renamed");
            return;
        }

        string newName = LspJson.Str(parameters, "newName") ?? "";
        var edit = ReferencesProvider.Rename(symbol, newName, out string? error);
        if (edit == null) {
            _connection.RespondError(id, -32602, error ?? "cannot rename this symbol");
            return;
        }
        _connection.Respond(id, edit);
    }

    /// <summary>
    /// The compiled document a document-level request is about. It also makes that document the
    /// active one (see <see cref="EnsureCompiled"/>), so a request on a tab the editor never told
    /// us about still finds its program.
    /// </summary>
    private (string? Path, Knot.Syntax.ParsedFile? Parsed) DocumentOf(JsonNode? parameters) {
        var document = LspJson.Obj(parameters, "textDocument");
        string? uri = LspJson.Str(document, "uri");
        string? path = uri == null ? null : LspJson.ToPath(uri);
        if (path == null) return (null, null);
        EnsureCompiled(path);
        return (path, _compilation?.Parsed.FirstOrDefault(f => SamePath(EditorPath(f.Path), path)));
    }

    private void HandleFoldingRange(JsonNode? id, JsonNode? parameters) {
        var (_, parsed) = DocumentOf(parameters);
        if (parsed == null) {
            _connection.Respond(id, new JsonArray());
            return;
        }
        // fold the text the editor shows, not the AST: a half-typed file still folds
        _connection.Respond(id, FoldingRangeProvider.Build(parsed.Source));
    }

    private void HandleSemanticTokens(JsonNode? id, JsonNode? parameters) {
        var (_, parsed) = DocumentOf(parameters);
        if (parsed == null || _compilation == null) {
            _connection.Respond(id, new JsonObject { ["data"] = new JsonArray() });
            return;
        }
        _connection.Respond(id, SemanticTokensProvider.Build(_compilation, parsed.Path, parsed.Source));
    }

    private void HandleCodeAction(JsonNode? id, JsonNode? parameters) {
        // a code action request carries a range, not a position; the fixes are per line, so the
        // start of the range is what the cursor is on
        var (_, parsed) = DocumentOf(parameters);
        if (parsed == null || _compilation == null) {
            _connection.Respond(id, new JsonArray());
            return;
        }

        var start = LspJson.Obj(LspJson.Obj(parameters, "range"), "start");
        int line = LspJson.Int(start, "line") ?? 0;
        int character = LspJson.Int(start, "character") ?? 0;
        var pos = new LineIndex(parsed.Source).ToSourcePos(parsed.Path, line, character);

        var actions = CodeActionProvider.Build(_compilation, parsed.Path, parsed.Source, pos, EditorPath, ToLspDiagnostic);
        _connection.Respond(id, actions);
    }

    private void HandleDocumentSymbol(JsonNode? id, JsonNode? parameters) {
        var (path, parsed) = DocumentOf(parameters);
        if (path == null || parsed == null || _compilation == null) {
            _connection.Respond(id, new JsonArray());
            return;
        }

        // every symbol declared in this file, nested through Owner (class → field/method,
        // callable → parameter/local)
        var inFile = _compilation.Result.Symbols.Where(s => SamePath(EditorPath(s.File), path)).ToList();
        var included = new HashSet<Symbol>(inFile);
        var children = new Dictionary<Symbol, List<Symbol>>();
        foreach (var symbol in inFile) {
            if (symbol.Owner == null || !included.Contains(symbol.Owner)) continue;
            if (!children.TryGetValue(symbol.Owner, out var list)) {
                list = new List<Symbol>();
                children[symbol.Owner] = list;
            }
            list.Add(symbol);
        }

        var roots = inFile.Where(s => s.Owner == null || !included.Contains(s.Owner))
            .OrderBy(s => s.Declaration.Offset)
            .ToList();

        var result = new JsonArray();
        foreach (var symbol in roots) result.Add(SymbolNode(symbol, children));
        _connection.Respond(id, result);
    }

    private JsonNode SymbolNode(Symbol symbol, Dictionary<Symbol, List<Symbol>> children) {
        // the declaration's full span makes the outline range sensible; the identifier itself is
        // the selection range
        var node = new JsonObject {
            ["name"] = symbol.Name,
            ["detail"] = symbol.Kind == SymbolKind.TypeParameter ? "type parameter" : symbol.DisplayType,
            ["kind"] = LspSymbolKind(symbol.Kind),
            // a span that ends before it starts (or in another file) would be an invalid range:
            // the declaration's own name is the honest answer then
            ["range"] = symbol.DeclaredEnd.Line > 0 && SamePath(symbol.DeclaredEnd.File, symbol.Scope.File)
                ? SpanRange(symbol.Scope, symbol.DeclaredEnd)
                : PositionRange(symbol.Declaration, symbol.Name.Length),
            ["selectionRange"] = PositionRange(symbol.Declaration, symbol.Name.Length),
        };
        if (children.TryGetValue(symbol, out var nested) && nested.Count > 0) {
            var array = new JsonArray();
            foreach (var child in nested.OrderBy(s => s.Declaration.Offset)) {
                array.Add(SymbolNode(child, children));
            }
            node["children"] = array;
        }
        return node;
    }

    private static int LspSymbolKind(SymbolKind kind) {
        switch (kind) {
            case SymbolKind.Class: return 5;          // Class
            case SymbolKind.Method: return 6;         // Method
            case SymbolKind.Property: return 7;       // Property
            case SymbolKind.Function: return 12;      // Function
            case SymbolKind.Variable: return 13;      // Variable
            case SymbolKind.Constant: return 14;      // Constant
            case SymbolKind.Parameter: return 13;     // Variable
            case SymbolKind.TypeParameter: return 26; // TypeParameter
            case SymbolKind.Trait: return 11;         // Interface
            default: return 13;
        }
    }

    private static JsonObject RangeOf(NameOccurrence occurrence) =>
        PositionRange(occurrence.Position, occurrence.Length);

    private static JsonObject PositionRange(SourcePos pos, int length) =>
        LspJson.Range(Math.Max(0, pos.Line - 1), Math.Max(0, pos.Column - 1), length);

    /// <summary>An LSP range from two source positions (start inclusive, end exclusive).</summary>
    private static JsonObject SpanRange(SourcePos start, SourcePos end) => new JsonObject {
        ["start"] = new JsonObject { ["line"] = Math.Max(0, start.Line - 1), ["character"] = Math.Max(0, start.Column - 1) },
        ["end"] = new JsonObject { ["line"] = Math.Max(0, end.Line - 1), ["character"] = Math.Max(0, end.Column - 1) },
    };

    // ---------------------------------------------------------------- helpers

    private void Log(string message) {
        try {
            _log.WriteLine($"[knot-lsp] {message}");
            _log.Flush();
        } catch (Exception) {
            // logging must never fail the server
        }
    }
}
