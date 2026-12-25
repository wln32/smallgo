using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot.Lsp;

/// <summary>
/// Builds completion items for one position. Two contexts:
/// <list type="bullet">
/// <item><c>p.</c> / <c>p?.</c> — members of the receiver's type (needs the type the checker
/// recorded for the expression ending right before the dot).</item>
/// <item>anything else — locals and parameters of the enclosing callable, globals, functions,
/// classes, builtin type names and keywords.</item>
/// </list>
/// </summary>
public static class CompletionProvider {
    private static readonly string[] Keywords = {
        "class", "func", "if", "else", "for", "range", "return", "var", "const",
        "break", "continue", "nil", "true", "false", "public", "private", "comptime", "where", "trait", "impl",
    };

    private static readonly string[] BuiltinTypes = {
        "int64", "float64", "bool", "string", "List", "Map", "Nullable", "Tuple",
    };

    // CompletionItemKind values from the LSP spec
    private const int KindMethod = 2;
    private const int KindFunction = 3;
    private const int KindField = 5;
    private const int KindVariable = 6;
    private const int KindClass = 7;
    private const int KindModule = 9;
    private const int KindProperty = 10;
    private const int KindKeyword = 14;
    private const int KindConstant = 21;
    private const int KindTypeParameter = 25;

    public static JsonArray Build(Compilation compilation, string path, string source, int offset) {
        var items = new JsonArray();
        var result = compilation.Result;

        // member completion: the character right before the cursor is '.', which is either
        // "p." or the dot of "p?."
        if (offset > 0 && offset <= source.Length && source[offset - 1] == '.') {
            int dotOffset = offset - 1;
            var receiver = ReceiverTypeAt(compilation, path, dotOffset)
                           ?? ReceiverTypeFromName(compilation, path, source, dotOffset, offset);
            if (receiver != null) {
                AddMembers(items, result, receiver);
                return items;
            }
            // "shapes." — the receiver is an imported package, so offer what it exports
            string? qualifier = NameBeforeDot(source, dotOffset);
            var import = qualifier == null ? null : FindImport(compilation, path, qualifier);
            if (import != null) {
                AddPackageMembers(items, compilation, import);
                return items;
            }
        }

        // inside an import path: offer the packages of the module
        if (ImportPathAt(source, offset, out int pathStart) && AddImportPaths(items, compilation, source, pathStart, offset)) {
            return items;
        }

        AddGeneral(items, compilation, result, path, offset);
        return items;
    }

    /// <summary>
    /// True when the cursor sits inside the quoted path of an <c>import</c> line, with
    /// <paramref name="pathStart"/> at the first character inside the quotes.
    /// </summary>
    private static bool ImportPathAt(string source, int offset, out int pathStart) {
        pathStart = offset;
        int lineStart = offset > 0 ? source.LastIndexOf('\n', offset - 1) + 1 : 0;
        string line = source.Substring(lineStart, offset - lineStart);
        var match = Regex.Match(line, "^\\s*import\\s+(?:[A-Za-z_][A-Za-z0-9_]*\\s+)?\"([^\"]*)$");
        if (!match.Success) return false;
        pathStart = lineStart + match.Groups[0].Length - match.Groups[1].Length;
        return true;
    }

    /// <summary>Every package of the module as an import path ("app/shapes"), for an import line.</summary>
    private static bool AddImportPaths(JsonArray items, Compilation compilation, string source, int start, int end) {
        var graph = compilation.Packages;
        if (graph == null) return false;
        if (OffsetToLspPosition(source, start) is not { } from || OffsetToLspPosition(source, end) is not { } to) return false;

        var range = new JsonObject {
            ["start"] = new JsonObject { ["line"] = from.Line, ["character"] = from.Character },
            ["end"] = new JsonObject { ["line"] = to.Line, ["character"] = to.Character },
        };

        foreach (var (importPath, count) in ModulePackages(graph)) {
            var item = Item(importPath, KindModule, count == 1 ? "package (1 file)" : $"package ({count} files)");
            item["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = importPath };
            items.Add(item);
        }
        return items.Count > 0;
    }

    /// <summary>Directories of the module that hold .knot files, as import paths.</summary>
    private static List<(string ImportPath, int Files)> ModulePackages(Knot.Modules.PackageGraph graph) {
        var found = new List<(string, int)>();
        try {
            foreach (var directory in Directory.EnumerateDirectories(graph.Module.Root, "*", SearchOption.AllDirectories)) {
                if (IsSkippedDirectory(directory)) continue;
                int count = Directory.EnumerateFiles(directory, "*.knot", SearchOption.TopDirectoryOnly).Count();
                if (count == 0) continue;
                found.Add((Knot.Modules.ModuleLoader.ImportPathFor(graph.Module, directory), count));
            }
            int rootCount = Directory.EnumerateFiles(graph.Module.Root, "*.knot", SearchOption.TopDirectoryOnly).Count();
            if (rootCount > 0) found.Add((graph.Module.Path, rootCount));
        } catch (Exception) {
            // an unreadable directory just means fewer suggestions
        }
        found.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return found;
    }

    private static bool IsSkippedDirectory(string directory) {
        string sep = Path.DirectorySeparatorChar.ToString();
        return directory.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}.git{sep}", StringComparison.OrdinalIgnoreCase)
               || directory.Contains($"{sep}.vs{sep}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An offset in the buffer as a 0-based (line, character) pair.</summary>
    private static (int Line, int Character)? OffsetToLspPosition(string source, int offset) {
        if (offset < 0 || offset > source.Length) return null;
        int line = 0;
        int lineStart = 0;
        for (int i = 0; i < offset; i++) {
            if (source[i] != '\n') continue;
            line++;
            lineStart = i + 1;
        }
        return (line, offset - lineStart);
    }

    /// <summary>The identifier in front of a dot ("p" in "p."), or null.</summary>
    private static string? NameBeforeDot(string source, int dotOffset) {
        int end = dotOffset;
        if (end > 0 && source[end - 1] == '?') end--;          // "p?." → the name is "p"
        int start = end;
        while (start > 0 && IsNameChar(source[start - 1])) start--;
        return start >= end ? null : source.Substring(start, end - start);
    }

    /// <summary>The package an import binding of this file names, or null.</summary>
    private static Knot.Modules.ResolvedImport? FindImport(Compilation compilation, string path, string binding) {
        var graph = compilation.Packages;
        if (graph == null) return null;
        string full;
        try {
            full = Path.GetFullPath(path);
        } catch (Exception) {
            return null;
        }
        foreach (var package in graph.Order) {
            if (!package.SourcePaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase))) continue;
            return package.Imports.FirstOrDefault(i => i.Binding == binding);
        }
        return null;
    }

    /// <summary>Completion after "shapes.": the public declarations of the imported package.</summary>
    private static void AddPackageMembers(JsonArray items, Compilation compilation,
        Knot.Modules.ResolvedImport import) {
        var graph = compilation.Packages;
        if (graph == null) return;
        var paths = new HashSet<string>(
            import.Target.SourcePaths.Select(p => graph.Display(p)), StringComparer.OrdinalIgnoreCase);

        foreach (var symbol in compilation.Result.Symbols) {
            if (!symbol.IsPublic || symbol.Owner != null) continue;   // members come from '.', not the package
            if (!paths.Contains(symbol.File)) continue;
            switch (symbol.Kind) {
                case SymbolKind.Class:
                    items.Add(Item(symbol.Name, KindClass, symbol.Type.Display));
                    break;
                case SymbolKind.Function:
                    items.Add(Item(symbol.Name, KindFunction, symbol.Type.Display));
                    break;
                case SymbolKind.Constant:
                    items.Add(Item(symbol.Name, KindConstant, symbol.Type.Display));
                    break;
                case SymbolKind.Variable:
                    items.Add(Item(symbol.Name, KindVariable, symbol.Type.Display));
                    break;
            }
        }
    }

    /// <summary>
    /// Fallback for "p." while the statement does not parse yet (nothing typed after the dot): the
    /// checker never saw that receiver, so scan the identifier in front of the dot and look up the
    /// visible symbol with that name.
    /// </summary>
    private static SgType? ReceiverTypeFromName(Compilation compilation, string path, string source, int dotOffset, int offset) {
        int end = dotOffset;
        if (end > 0 && source[end - 1] == '?') end--;          // "p?." → the name is "p"
        int start = end;
        while (start > 0 && IsNameChar(source[start - 1])) start--;
        if (start >= end) return null;

        string name = source.Substring(start, end - start);
        var result = compilation.Result;
        Symbol? best = null;

        foreach (var symbol in result.Symbols) {
            if (symbol.Name != name) continue;
            if (symbol.Kind is not (SymbolKind.Parameter or SymbolKind.Variable or SymbolKind.Constant)) continue;
            if (symbol.Declaration.Offset > offset) continue;   // not declared yet at this point
            if (best == null || symbol.Declaration.Offset > best.Declaration.Offset) best = symbol;
        }
        return best?.Type;
    }

    private static bool IsNameChar(char c) => c == '_' || c == '?' || char.IsLetterOrDigit(c);

    /// <summary>
    /// The type of the expression that ends at <paramref name="dotOffset"/> (the dot of a member
    /// access). Nodes carry end positions, so the tightest node ending there is the receiver.
    /// </summary>
    public static SgType? ReceiverTypeAt(Compilation compilation, string path, int dotOffset) {
        var result = compilation.Result;
        Node? best = null;
        foreach (var node in result.Types.Keys) {
            if (node.Pos.File != path) continue;
            int start = node.Pos.Offset;
            int end = node.End.Offset > start ? node.End.Offset : start;
            if (end != dotOffset || start >= end) continue;
            if (best == null || start > best.Pos.Offset) best = node;
        }
        if (best == null) return null;
        return result.Types.TryGetValue(best, out var type) ? type : null;
    }

    private static void AddMembers(JsonArray items, CheckResult result, SgType receiver) {
        if (receiver.Kind == TypeKind.Class && receiver.ClassName != null &&
            result.Classes.TryGetValue(receiver.ClassName, out var cls)) {
            foreach (var property in cls.Properties) {
                string accessors = property.HasGetter && property.HasSetter ? "get, set"
                    : property.HasGetter ? "get" : "set";
                string storage = property.IsAuto ? "auto" : "computed";
                items.Add(Item(property.Name, KindProperty, $"{property.Type.Display} — {storage}, {accessors}"));
            }
            foreach (var method in cls.MethodOrder) {
                if (method.IsSynthetic) continue;      // hidden property accessors
                items.Add(Item(method.Name, KindMethod, $"{method.Name}({Params(method)}) : {method.ReturnType.Display}"));
            }
            return;
        }

        if (receiver.IsNullableType) {
            items.Add(Item("HasValue", KindField, "bool"));
            items.Add(Item("Value", KindField, receiver.Underlying!.Display));
            return;
        }

        if (receiver.IsTuple) {
            for (int i = 0; i < receiver.Elements!.Count; i++) {
                items.Add(Item($"Item{i + 1}", KindField, receiver.Elements[i].Display));
                string? name = receiver.ElementNames != null && i < receiver.ElementNames.Count ? receiver.ElementNames[i] : null;
                if (name != null) items.Add(Item(name, KindField, receiver.Elements[i].Display));
            }
        }
    }

    private static string Params(FuncInfo method) =>
        string.Join(", ", method.ParamTypes.Select(p => p.Display));

    private static void AddGeneral(JsonArray items, Compilation compilation, CheckResult result, string path, int offset) {
        // imported packages: "shapes." then offers their exports, and the binding itself is a name
        var graph = compilation.Packages;
        if (graph != null) {
            foreach (var package in graph.Order) {
                foreach (var import in package.Imports) {
                    if (!string.Equals(graph.Display(import.File), path, StringComparison.OrdinalIgnoreCase)) continue;
                    items.Add(Item(import.Binding, KindModule, $"package {import.Target.ImportPath}"));
                }
            }
        }

        // the callable the cursor is in: the closest declaration before it in this file
        Symbol? callable = null;
        foreach (var symbol in result.Symbols) {
            if (symbol.File != path) continue;
            if (symbol.Kind is not (SymbolKind.Function or SymbolKind.Method)) continue;
            if (symbol.Declaration.Offset > offset) continue;
            if (callable == null || symbol.Declaration.Offset > callable.Declaration.Offset) callable = symbol;
        }

        foreach (var symbol in result.Symbols) {
            if (symbol.Kind is SymbolKind.Parameter or SymbolKind.Variable && symbol.Owner == callable) {
                // a local is only visible after it was declared
                if (symbol.Declaration.Offset > offset) continue;
                items.Add(Item(symbol.Name, KindVariable, symbol.Type.Display));
                continue;
            }
            if (symbol.Owner != null) continue;                 // members belong to '.' completion
            switch (symbol.Kind) {
                case SymbolKind.Class:
                    items.Add(Item(symbol.Name, KindClass, symbol.Type.Display));
                    break;
                case SymbolKind.Function:
                    items.Add(Item(symbol.Name, KindFunction, symbol.Type.Display));
                    break;
                case SymbolKind.Variable:
                    items.Add(Item(symbol.Name, KindVariable, symbol.Type.Display));
                    break;
                case SymbolKind.Constant:
                    items.Add(Item(symbol.Name, KindConstant, symbol.Type.Display));
                    break;
            }
        }

        foreach (var typeName in BuiltinTypes) {
            items.Add(Item(typeName, KindTypeParameter, "builtin type"));
        }
        foreach (var keyword in Keywords) {
            items.Add(Item(keyword, KindKeyword, "keyword"));
        }
    }

    // NOTE: returns JsonNode, not JsonObject, on purpose. JsonArray.Add<T>(T) is the reflection
    // overload (it calls JsonSerializer and needs JsonTypeInfo metadata), and overload resolution
    // picks it whenever the argument's static type is a *derived* JsonNode. NativeAOT trims that
    // metadata away, so every Add() argument has to be typed JsonNode to bind the plain overload.
    private static JsonNode Item(string label, int kind, string detail) => new JsonObject {
        ["label"] = label,
        ["kind"] = kind,
        ["detail"] = detail,
    };
}
