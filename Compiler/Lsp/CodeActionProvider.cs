using System.Text.Json.Nodes;
using Knot.Diagnostics;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot.Lsp;

/// <summary>
/// Quick fixes offered on the line the cursor is on. Each one is derived from a diagnostic the
/// compiler already produced plus the symbol table, so a fix only ever says "do the thing the
/// error message is asking for" — no guessing from text alone.
/// </summary>
public static class CodeActionProvider {
    public static JsonArray Build(Compilation compilation, string path, string source, SourcePos pos,
        Func<string, string> absolutePath, Func<Diagnostic, JsonNode> toLspDiagnostic) {
        var actions = new JsonArray();
        if (pos.Line <= 0) return actions;

        var uri = LspJson.ToUri(absolutePath(path));
        foreach (var diagnostic in compilation.Diagnostics.Sorted()) {
            if (diagnostic.Pos.File != path || diagnostic.Pos.Line != pos.Line) continue;

            if (RemoveUnusedImport(compilation, path, source, diagnostic, uri) is { } remove) actions.Add(remove);
            if (MakePublic(compilation, path, source, diagnostic, pos, uri) is { } publish) actions.Add(publish);
            if (AddMissingImport(compilation, path, source, diagnostic, uri) is { } add) actions.Add(add);
        }
        return actions;

        // ---- the three fixes -------------------------------------------------------------

        JsonNode? RemoveUnusedImport(Compilation c, string file, string text, Diagnostic diagnostic, string target) {
            if (!diagnostic.Message.StartsWith("imported package '", StringComparison.Ordinal)) return null;
            string name = ImportNameOf(diagnostic.Message);
            if (name.Length == 0) return null;

            var parsed = c.Parsed.FirstOrDefault(f => f.Path == file);
            var decl = parsed?.Imports.FirstOrDefault(i => i.Pos.Line == diagnostic.Pos.Line);
            if (decl == null) return null;

            // the whole line goes: an import is a line of its own, single or inside a group
            int start = LineStart(text, decl.Pos.Line);
            int end = LineEnd(text, decl.Pos.Line);
            return Action($"Remove unused import {name}", diagnostic, target, Range(text, start, end), "");
        }

        JsonNode? MakePublic(Compilation c, string file, string text, Diagnostic diagnostic, SourcePos cursor, string target) {
            if (!diagnostic.Message.Contains("is private to package", StringComparison.Ordinal)) return null;

            var occurrence = c.Result.OccurrenceAt(cursor) ?? c.Result.OccurrenceAt(diagnostic.Pos);
            var symbol = occurrence?.Symbol;
            if (symbol == null || symbol.IsPublic) return null;
            if (symbol.Kind is not (SymbolKind.Class or SymbolKind.Function or SymbolKind.Method
                or SymbolKind.Property or SymbolKind.Constant or SymbolKind.Variable)) return null;

            // the declaration is in the package that owns the name: usually another file, and the
            // edit has to go there
            string declarationFile = absolutePath(symbol.File);
            var declarationSource = declarationFile == absolutePath(file)
                ? text
                : ReadFile(declarationFile);
            if (declarationSource == null) return null;

            int start = OffsetOf(declarationSource, symbol.Scope);
            if (start < 0) return null;
            string head = declarationSource.Substring(start, Math.Min(8, declarationSource.Length - start));
            int replaceLength = head.StartsWith("private", StringComparison.Ordinal) ? "private".Length : 0;
            string replacement = replaceLength > 0 ? "public" : "public ";
            return Action($"Make '{symbol.Name}' public", diagnostic, LspJson.ToUri(declarationFile),
                Range(declarationSource, start, start + replaceLength), replacement);
        }

        JsonNode? AddMissingImport(Compilation c, string file, string text, Diagnostic diagnostic, string target) {
            string name = UndefinedNameOf(diagnostic.Message);
            if (name.Length == 0) return null;
            string? importPath = FindPackagePath(c, name);
            if (importPath == null) return null;

            var parsed = c.Parsed.FirstOrDefault(f => f.Path == file);
            if (parsed == null) return null;
            if (parsed.Imports.Any(i => i.Path == importPath)) return null;

            // after the last import, else after the package clause, else at the top of the file
            int insertAt = 0;
            var lastImport = parsed.Imports.LastOrDefault();
            if (lastImport != null) {
                insertAt = LineEnd(text, lastImport.Pos.Line);
            } else if (parsed.PackageNamePos.Line > 0) {
                insertAt = LineEnd(text, parsed.PackageNamePos.Line);
            }
            string prefix = insertAt > 0 && (insertAt >= text.Length || text[insertAt - 1] != '\n') ? "\n" : "";
            return Action($"Import package \"{importPath}\"", diagnostic, target,
                Range(text, insertAt, insertAt), $"{prefix}import \"{importPath}\"\n");
        }

        JsonNode Action(string title, Diagnostic diagnostic, string target, JsonObject range, string newText) => new JsonObject {
            ["title"] = title,
            ["kind"] = "quickfix",
            ["diagnostics"] = new JsonArray { toLspDiagnostic(diagnostic) },
            ["edit"] = new JsonObject {
                ["changes"] = new JsonObject {
                    [target] = new JsonArray {
                        (JsonNode)new JsonObject { ["range"] = range, ["newText"] = newText },
                    },
                },
            },
        };
    }

    /// <summary>The package name out of `imported package 'shapes' is not used`.</summary>
    private static string ImportNameOf(string message) {
        const string marker = "imported package '";
        int at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return "";
        int end = message.IndexOf('\'', at + marker.Length);
        return end < 0 ? "" : message.Substring(at + marker.Length, end - at - marker.Length);
    }

    /// <summary>
    /// The name an "undefined" diagnostic is about: <c>undefined: shapes</c>, or the qualifier the
    /// type checker mentions in <c>… (no package named 'shapes' is imported in this file)</c>.
    /// </summary>
    private static string UndefinedNameOf(string message) {
        const string prefix = "undefined: ";
        if (message.StartsWith(prefix, StringComparison.Ordinal)) {
            string rest = message.Substring(prefix.Length);
            int end = 0;
            while (end < rest.Length && (char.IsLetterOrDigit(rest[end]) || rest[end] == '_' || rest[end] == '?')) end++;
            return rest.Substring(0, end);
        }
        const string marker = "(no package named '";
        int at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return "";
        int close = message.IndexOf('\'', at + marker.Length);
        return close < 0 ? "" : message.Substring(at + marker.Length, close - at - marker.Length);
    }

    private static string? ReadFile(string path) {
        try {
            return File.ReadAllText(path);
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// Looks for a package of the module whose directory is called <paramref name="name"/>: that is
    /// the package an unqualified "undefined: shapes" most likely wanted.
    /// </summary>
    private static string? FindPackagePath(Compilation compilation, string name) {
        var module = compilation.Packages?.Module;
        if (module == null || name.Length == 0) return null;
        try {
            foreach (var directory in Directory.EnumerateDirectories(module.Root, name, SearchOption.AllDirectories)) {
                string leaf = Path.GetFileName(directory.TrimEnd('\\', '/'));
                if (!string.Equals(leaf, name, StringComparison.Ordinal)) continue;
                if (HasSkippedSegment(directory)) continue;
                if (!Directory.EnumerateFiles(directory, "*.knot", SearchOption.TopDirectoryOnly).Any()) continue;
                return Knot.Modules.ModuleLoader.ImportPathFor(module, directory);
            }
        } catch (Exception) {
            // an unreadable directory just means no fix
        }
        return null;
    }

    private static bool HasSkippedSegment(string directory) {
        string sep = Path.DirectorySeparatorChar.ToString();
        return directory.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}.git{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}.vs{sep}", StringComparison.OrdinalIgnoreCase);
    }

    // ---- offsets and ranges -----------------------------------------------------------

    /// <summary>Offset of the first character of a 1-based line.</summary>
    private static int LineStart(string source, int line) {
        int current = 1;
        for (int i = 0; i < source.Length; i++) {
            if (current == line) return i;
            if (source[i] == '\n') current++;
        }
        return current == line ? source.Length : -1;
    }

    /// <summary>Offset just past the newline of a 1-based line (the start of the next line).</summary>
    private static int LineEnd(string source, int line) {
        int current = 1;
        for (int i = 0; i < source.Length; i++) {
            if (source[i] != '\n') continue;
            current++;
            if (current > line) return i + 1;
        }
        return source.Length;
    }

    /// <summary>The offset of a source position inside the given text (-1 when it is elsewhere).</summary>
    private static int OffsetOf(string source, SourcePos pos) {
        if (pos.Line <= 0) return -1;
        int start = LineStart(source, pos.Line);
        if (start < 0) return -1;
        int offset = start + Math.Max(0, pos.Column - 1);
        return offset <= source.Length ? offset : -1;
    }

    private static JsonObject Range(string source, int start, int end) {
        var (startLine, startCharacter) = PositionOf(source, start);
        var (endLine, endCharacter) = PositionOf(source, end);
        return new JsonObject {
            ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
            ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
        };
    }

    /// <summary>An offset as a 0-based (line, character) pair.</summary>
    private static (int Line, int Character) PositionOf(string source, int offset) {
        int line = 0;
        int lineStart = 0;
        int limit = Math.Min(Math.Max(offset, 0), source.Length);
        for (int i = 0; i < limit; i++) {
            if (source[i] != '\n') continue;
            line++;
            lineStart = i + 1;
        }
        return (line, Math.Max(offset, 0) - lineStart);
    }
}
