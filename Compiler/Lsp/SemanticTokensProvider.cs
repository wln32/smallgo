using System.Text.Json.Nodes;
using Knot.Diagnostics;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot.Lsp;

/// <summary>
/// Semantic highlighting: the token stream the editor colours instead of guessing from a grammar.
/// Everything here comes from the symbol table — every recorded name occurrence knows what it
/// resolved to, so "is this a class or a variable" is answered by the compiler, not by a regex.
///
/// Only name-like tokens are produced. Keywords, strings, numbers and comments stay with the
/// TextMate grammar (they are lexical, and a grammar is better at them than a per-keystroke pass).
/// </summary>
public static class SemanticTokensProvider {
    // the legend is part of the protocol: the client maps these indices back to its own theme
    private const int TypeNamespace = 0;
    private const int TypeClass = 1;
    private const int TypeMethod = 2;
    private const int TypeProperty = 3;
    private const int TypeFunction = 4;
    private const int TypeVariable = 5;
    private const int TypeTypeParameter = 6;
    private const int TypeKeyword = 7;

    private const int ModDeclaration = 1 << 0;
    private const int ModDefinition = 1 << 1;
    private const int ModReadonly = 1 << 2;

    public static readonly string[] TokenTypes = {
        "namespace", "class", "method", "property", "function", "variable", "typeParameter", "keyword",
    };

    public static readonly string[] TokenModifiers = { "declaration", "definition", "readonly" };

    public static JsonObject Legend() => new() {
        ["tokenTypes"] = new JsonArray(TokenTypes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        ["tokenModifiers"] = new JsonArray(TokenModifiers.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
    };

    public static JsonObject Build(Compilation compilation, string path, string source) {
        var result = compilation.Result;
        var tokens = new List<(int Line, int Character, int Length, int Type, int Modifiers)>();
        var seen = new HashSet<(int, int)>();

        // ---- names: declarations and uses, typed by the symbol they resolved to
        if (result.NamesByFile.TryGetValue(path, out var occurrences)) {
            foreach (var occurrence in occurrences) {
                var symbol = occurrence.Symbol;
                if (symbol == null) {
                    // 'this' and 'value' are contextual and carry no symbol: they are still variables
                    if (occurrence.Name is "this" or "value") {
                        Add(occurrence.Position, occurrence.Length, TypeVariable, 0);
                    }
                    continue;                                  // other unresolved names: the grammar colours them
                }
                int type = TokenTypeOf(symbol);
                int modifiers = 0;
                if (occurrence.IsDeclaration) modifiers |= ModDeclaration | ModDefinition;
                if (symbol.Kind == SymbolKind.Constant) modifiers |= ModReadonly;
                Add(occurrence.Position, occurrence.Length, type, modifiers);
            }
        }

        // ---- package names: the "shapes" of shapes.Point and the path of an import
        foreach (var package in result.PackageNameRefs) {
            if (package.File != path) continue;
            Add(package.Position, package.Length, TypeNamespace, package.DeclaredAt.Line > 0 ? ModDefinition : 0);
        }

        // ---- the language surface: keywords, builtin types and builtin functions have no
        // declaration, so they never show up as an occurrence. The lexer knows what the words are.
        foreach (var token in KeywordTokens(path, source)) {
            Add(token.Position, token.Length, token.Type, 0);
        }

        // ---- encode: the protocol wants (deltaLine, deltaStart, length, type, modifiers) sorted
        tokens.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Character.CompareTo(b.Character));
        var data = new JsonArray();
        int previousLine = 0;
        int previousCharacter = 0;
        bool first = true;
        foreach (var token in tokens) {
            int line = token.Line - 1;
            int character = token.Character - 1;
            if (line < 0 || character < 0) continue;
            int deltaLine = first ? line : line - previousLine;
            int deltaStart = deltaLine == 0 ? character - previousCharacter : character;
            if (!first && deltaLine == 0 && deltaStart < 0) continue;   // out of order: skip rather than break the stream
            // the cast picks JsonArray.Add(JsonNode); Add<T> would need serializer metadata,
            // which NativeAOT trims away
            data.Add((JsonNode)deltaLine);
            data.Add((JsonNode)deltaStart);
            data.Add((JsonNode)Math.Max(token.Length, 1));
            data.Add((JsonNode)token.Type);
            data.Add((JsonNode)token.Modifiers);
            previousLine = line;
            previousCharacter = character;
            first = false;
        }

        return new JsonObject {
            ["resultId"] = $"{path}:{source.Length}",
            ["data"] = data,
        };

        void Add(SourcePos position, int length, int type, int modifiers) {
            if (position.Line <= 0 || position.Column <= 0 || length <= 0) return;
            if (!seen.Add((position.Line, position.Column))) return;   // monomorphized copies repeat positions
            tokens.Add((position.Line, position.Column, length, type, modifiers));
        }
    }

    /// <summary>
    /// Keyword tokens, builtin type names and builtin function names, straight from the lexer: no
    /// declaration exists for any of them, so the symbol table has nothing to say about them.
    /// A word that already got a token from an occurrence (a same-named local, say) is skipped by
    /// the caller's position set.
    /// </summary>
    private static IEnumerable<(SourcePos Position, int Length, int Type)> KeywordTokens(string path, string source) {
        var tokens = new List<(SourcePos, int, int)>();
        if (source.Length == 0) return tokens;

        var lexer = new Lexer(path, source, new DiagnosticBag());
        foreach (var token in lexer.Tokenize()) {
            if (token.Kind is TokenKind.Identifier) {
                if (LanguageSurface.IsBuiltinType(token.Text)) {
                    tokens.Add((token.Pos, token.Text.Length, TypeClass));
                } else if (LanguageSurface.IsBuiltinFunction(token.Text)) {
                    tokens.Add((token.Pos, token.Text.Length, TypeFunction));
                }
                continue;
            }
            // every keyword - the newest ones (static, defer, extern) sit after 'is' in the token
            // enum, so the range has to reach the last of them
            if (token.Kind is >= TokenKind.Class and <= TokenKind.Extern) {
                tokens.Add((token.Pos, token.Text.Length, TypeKeyword));
            }
        }
        return tokens;
    }

    private static int TokenTypeOf(Symbol symbol) {
        switch (symbol.Kind) {
            case SymbolKind.Class: return TypeClass;
            case SymbolKind.Property: return TypeProperty;
            case SymbolKind.Method: return TypeMethod;
            case SymbolKind.Function: return TypeFunction;
            case SymbolKind.Constant: return TypeVariable;
            case SymbolKind.Parameter: return TypeVariable;
            case SymbolKind.Variable: return TypeVariable;
            case SymbolKind.TypeParameter: return TypeTypeParameter;
            case SymbolKind.Trait: return TypeClass;
            default: return TypeVariable;
        }
    }
}
