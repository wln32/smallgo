using System.Text.Json.Nodes;
using Knot.Diagnostics;
using Knot.Semantics;

namespace Knot.Lsp;

/// <summary>
/// Find references / rename for one symbol. Both need the same thing: every source position of
/// the symbol. The checker already recorded them (<see cref="Symbol.References"/>), so this is
/// pure translation into LSP shapes.
/// </summary>
public static class ReferencesProvider {
    /// <summary>Words a rename may not produce.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) {
        "class", "func", "if", "else", "for", "range", "return", "var", "const",
        "break", "continue", "nil", "true", "false", "public", "private", "comptime", "where", "trait", "impl",
        "int64", "float64", "bool", "string", "List", "Map", "Nullable", "Tuple",
    };

    /// <summary>
    /// Every source position of a symbol. Generic bodies are checked once per instantiation with
    /// the same source positions, so the same position can be reported several times; a rename
    /// or a reference list must mention each place once.
    /// </summary>
    public static List<SourcePos> Positions(Symbol symbol, bool includeDeclaration) {
        var seen = new HashSet<(string File, int Offset)>();
        var positions = new List<SourcePos>();

        if (includeDeclaration) Add(symbol.Declaration);
        foreach (var reference in symbol.References) Add(reference);

        positions.Sort((a, b) => a.File == b.File ? a.Offset.CompareTo(b.Offset) : string.CompareOrdinal(a.File, b.File));
        return positions;

        void Add(SourcePos pos) {
            if (pos.Line <= 0) return;
            if (seen.Add((pos.File, pos.Offset))) positions.Add(pos);
        }
    }

    /// <summary>
    /// The <c>textDocument/references</c> answer: one location per occurrence.
    /// <paramref name="uriOf"/> turns a file path of the compilation into a document URI — the
    /// server resolves module-relative paths there, so occurrences in imported packages work too.
    /// </summary>
    public static JsonArray Locations(Symbol symbol, bool includeDeclaration, Func<string, string> uriOf) {
        var locations = new JsonArray();
        foreach (var pos in Positions(symbol, includeDeclaration)) {
            locations.Add(LspJson.Location(uriOf(pos.File), Line(pos), Column(pos), symbol.Name.Length));
        }
        return locations;
    }

    /// <summary>
    /// The <c>textDocument/prepareRename</c> answer: the range the editor highlights and the
    /// text it pre-fills. It covers the occurrence under the cursor, not the declaration —
    /// that is what the user is looking at.
    /// </summary>
    public static JsonObject PrepareRename(NameOccurrence occurrence) => new() {
        ["range"] = LspJson.Range(Line(occurrence.Position), Column(occurrence.Position), occurrence.Length),
        ["placeholder"] = occurrence.Symbol?.Name ?? occurrence.Name,
    };

    /// <summary>
    /// The <c>textDocument/rename</c> answer: one edit per occurrence, grouped by file. Returns
    /// null when the symbol cannot be renamed; <paramref name="error"/> then says why.
    /// </summary>
    public static JsonObject? Rename(Symbol symbol, string newName, out string? error) {
        error = ValidateName(newName);
        if (error != null) return null;
        if (symbol.Name == newName) {
            error = $"'{symbol.Name}' is already the name";
            return null;
        }

        var byFile = new Dictionary<string, JsonArray>(StringComparer.OrdinalIgnoreCase);
        foreach (var pos in Positions(symbol, includeDeclaration: true)) {
            if (!byFile.TryGetValue(pos.File, out var edits)) {
                edits = new JsonArray();
                byFile[pos.File] = edits;
            }
            edits.Add((JsonNode)new JsonObject {
                ["range"] = LspJson.Range(Line(pos), Column(pos), symbol.Name.Length),
                ["newText"] = newName,
            });
        }

        var changes = new JsonObject();
        foreach (var (file, edits) in byFile) changes[LspJson.ToUri(file)] = edits;
        return new JsonObject { ["changes"] = changes };
    }

    /// <summary>Null when <paramref name="name"/> is a usable Knot identifier, else the reason.</summary>
    public static string? ValidateName(string name) {
        if (name.Length == 0) return "the new name is empty";
        if (!IsStart(name[0])) return $"'{name}' is not an identifier: it must start with a letter or '_'";
        for (int i = 1; i < name.Length; i++) {
            if (!IsPart(name[i])) return $"'{name}' is not an identifier: '{name[i]}' cannot appear in a name";
        }
        if (Reserved.Contains(name)) return $"'{name}' is a reserved word in Knot";
        return null;
    }

    private static bool IsStart(char c) => c == '_' || char.IsLetter(c);
    private static bool IsPart(char c) => c == '_' || c == '?' || char.IsLetterOrDigit(c);

    private static int Line(SourcePos pos) => Math.Max(0, pos.Line - 1);
    private static int Column(SourcePos pos) => Math.Max(0, pos.Column - 1);
}
