using System.Text.Json.Nodes;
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
    // keywords, builtin types and builtin functions all come from LanguageSurface: the same list
    // hover and semantic highlighting describe
    private static string[] Keywords => LanguageSurface.Keywords;

    private static string[] BuiltinTypes => LanguageSurface.BuiltinTypes;

    // CompletionItemKind values from the LSP spec
    private const int KindMethod = 2;
    private const int KindFunction = 3;
    private const int KindField = 5;
    private const int KindVariable = 6;
    private const int KindClass = 7;
    private const int KindInterface = 8;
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
            // "Point." — the receiver is a class name, so offer its static functions
            if (AddStaticMembers(items, compilation, qualifier)) return items;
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
    /// <para>
    /// Scanned by hand rather than with <c>Regex</c>: this is the only regular expression in the
    /// compiler, and linking System.Text.RegularExpressions into the language server for it costs
    /// 150 KB of native code (the engine plus its frozen tables) - more than the whole completion
    /// provider that uses it. The grammar is <c>import [alias] "path</c>, with the cursor after
    /// the closing quote absent (the path is still being typed).
    /// </para>
    /// </summary>
    private static bool ImportPathAt(string source, int offset, out int pathStart) {
        pathStart = offset;
        int lineStart = offset > 0 ? source.LastIndexOf('\n', offset - 1) + 1 : 0;
        int i = lineStart;
        while (i < offset && (source[i] == ' ' || source[i] == '\t')) i++;
        if (!SkipWord(source, ref i, offset, "import")) return false;
        if (i >= offset || source[i] != ' ' && source[i] != '\t') return false;
        while (i < offset && (source[i] == ' ' || source[i] == '\t')) i++;

        // an optional alias, then the opening quote
        if (i < offset && source[i] != '"') {
            if (!IsNameStart(source[i])) return false;
            while (i < offset && IsNameChar(source[i])) i++;
            if (i >= offset || source[i] != ' ' && source[i] != '\t') return false;
            while (i < offset && (source[i] == ' ' || source[i] == '\t')) i++;
        }
        if (i >= offset || source[i] != '"') return false;
        i++;
        pathStart = i;
        // nothing but the path may follow: the quote after the cursor is not typed yet
        while (i < offset && source[i] != '"') i++;
        return i == offset;
    }

    /// <summary>True when the text at <paramref name="i"/> is <paramref name="word"/> as a whole word.</summary>
    private static bool SkipWord(string source, ref int i, int limit, string word) {
        if (i + word.Length > limit) return false;
        for (int k = 0; k < word.Length; k++) {
            if (source[i + k] != word[k]) return false;
        }
        int end = i + word.Length;
        if (end < limit && IsNameChar(source[end])) return false;
        i = end;
        return true;
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';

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
        // the standard library is not a directory of the module: it ships inside the compiler, and
        // it is offered here for the same reason - this is where a package is named
        foreach (var package in Knot.Stdlib.Stdlib.Packages) {
            var item = Item(package.ImportPath, KindModule, "standard library");
            item["textEdit"] = new JsonObject { ["range"] = range.DeepClone(), ["newText"] = package.ImportPath };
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
                    items.Add(Item(symbol.Name, KindClass, symbol.DisplayType));
                    break;
                case SymbolKind.Trait:
                    items.Add(Item(symbol.Name, KindInterface, symbol.DisplayType));
                    break;
                case SymbolKind.Function:
                    items.Add(Item(symbol.Name, KindFunction, symbol.DisplayType));
                    break;
                case SymbolKind.Constant:
                    items.Add(Item(symbol.Name, KindConstant, symbol.DisplayType));
                    break;
                case SymbolKind.Variable:
                    items.Add(Item(symbol.Name, KindVariable, symbol.DisplayType));
                    break;
            }
        }
    }

    /// <summary>
    /// Fallback for "p." while the statement does not parse yet (nothing typed after the dot): the
    /// checker never saw that receiver, so scan the identifier in front of the dot and look up the
    /// visible symbol with that name.
    /// </summary>
    private static KnType? ReceiverTypeFromName(Compilation compilation, string path, string source, int dotOffset, int offset) {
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
    public static KnType? ReceiverTypeAt(Compilation compilation, string path, int dotOffset) {
        var result = compilation.Result;
        Node? best = null;
        foreach (var (node, info) in result.Annotated) {
            if (info.Type == null || node.Pos.File != path) continue;
            int start = node.Pos.Offset;
            int end = node.End.Offset > start ? node.End.Offset : start;
            if (end != dotOffset || start >= end) continue;
            if (best == null || start > best.Pos.Offset) best = node;
        }
        return best == null ? null : result.TypeOf(best);
    }

    /// <summary>
    /// <c>Point.</c>: the receiver is a class name, so the members on offer are the class's static
    /// functions (constructors and factories). True when the class was found.
    /// </summary>
    private static bool AddStaticMembers(JsonArray items, Compilation compilation, string? className) {
        if (string.IsNullOrEmpty(className)) return false;
        bool found = false;
        foreach (var (_, fn) in compilation.Result.Functions) {
            if (!fn.IsStatic || fn.Owner == null) continue;
            string owner = SimpleName(fn.Owner.Name);
            if (!string.Equals(owner, className, StringComparison.Ordinal)) continue;
            found = true;
            items.Add(Item(SimpleName(fn.Name), KindMethod, $"static {SimpleName(fn.Name)}({Params(fn)}) : {fn.ReturnType.Display}"));
        }
        return found;
    }

    private static string SimpleName(string qualified) {
        int dot = qualified.LastIndexOf('.');
        return dot >= 0 ? qualified.Substring(dot + 1) : qualified;
    }

    private static void AddMembers(JsonArray items, CheckResult result, KnType receiver) {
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
            // a method that declares type parameters of its own ('b.Map[string](f)') is a family of
            // functions: the receiver fills in the owner's type arguments, so the detail spells
            // them in and leaves only the method's own ('func(f func(int64) U) U')
            if (result.MethodTemplates.TryGetValue(result.OwnerKeyOf(cls), out var generic)) {
                foreach (var method in generic) {
                    items.Add(Item(method.Name, KindMethod, TemplateDetail(method, cls.TypeArguments)));
                }
            }
            // extension methods of every generic trait the class implements (e.g. impl Iterator[T])
            foreach (var impl in cls.Impls) {
                if (impl.Trait.Template is { } tmpl &&
                    result.MethodTemplates.TryGetValue(result.OwnerKeyOf(tmpl), out var ext)) {
                    foreach (var method in ext) {
                        items.Add(Item(method.Name, KindMethod, TemplateDetail(method, impl.Trait.TypeArguments)));
                    }
                }
            }
            return;
        }

        // a trait-typed receiver exposes the trait's methods, plus its template's extension methods
        if (receiver.IsTrait && receiver.TraitName != null &&
            result.Traits.TryGetValue(receiver.TraitName, out var trait)) {
            foreach (var method in trait.Methods) {
                items.Add(Item(method.Name, KindMethod,
                    $"{method.Name}({string.Join(", ", method.ParamTypes.Select(p => p.Display))}) : {method.ReturnType.Display}"));
            }
            if (trait.Template != null &&
                result.MethodTemplates.TryGetValue(result.OwnerKeyOf(trait.Template), out var ext)) {
                foreach (var method in ext) {
                    items.Add(Item(method.Name, KindMethod, TemplateDetail(method, trait.TypeArguments)));
                }
            }
            return;
        }

        if (receiver.IsNullableType) {
            items.Add(Item("HasValue", KindField, "bool"));
            items.Add(Item("Value", KindField, receiver.Underlying!.Display));
            return;
        }

        // a builtin type - List, Map, string, int64 …: the methods its impl block in the standard
        // library declares. They belong to no class, so the owner's name is the key.
        string? builtin = receiver.Kind switch {
            TypeKind.List => "List",
            TypeKind.Map => "Map",
            TypeKind.String or TypeKind.Int or TypeKind.Int32 or TypeKind.Float or TypeKind.Bool => receiver.Display,
            _ => null,
        };
        if (builtin != null) {
            if (result.MethodTemplates.TryGetValue(builtin, out var builtinMethods)) {
                // the receiver knows what the container holds, so 'xs.Map' on a List[int64] can say
                // 'func(f func(int64) U) List[U]' instead of the template it was written with
                var ownerArgs = receiver.Kind switch {
                    TypeKind.List => new List<KnType> { receiver.ElemType! },
                    TypeKind.Map => new List<KnType> { receiver.KeyType!, receiver.ElemType! },
                    _ => new List<KnType>(),
                };
                foreach (var method in builtinMethods) {
                    items.Add(Item(method.Name, KindMethod, TemplateDetail(method, ownerArgs)));
                }
            }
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

    /// <summary>
    /// A method template's signature as this receiver makes it. The template's type-parameter list
    /// starts with the owner's ('func[T, U](f func(T) U) U' for 'Box[T].Map[U]'), so the owner's
    /// arguments are filled in and dropped from the list, and whatever the method declares itself
    /// stays open: 'func[U](f func(int64) U) U'.
    /// </summary>
    private static string TemplateDetail(Symbol method, IReadOnlyList<KnType> ownerArgs) {
        string text = method.DisplayType;
        if (ownerArgs.Count == 0) return text;
        int open = text.IndexOf('[');
        int close = text.IndexOf(']');
        if (open < 0 || close < open) return text;
        var names = text.Substring(open + 1, close - open - 1)
                        .Split(',').Select(n => n.Trim()).ToList();
        if (names.Count < ownerArgs.Count) return text;
        var filled = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < ownerArgs.Count; i++) filled[names[i]] = ownerArgs[i].Display;
        string body = SubstituteNames(text.Substring(close + 1), filled);
        var own = names.Skip(ownerArgs.Count).ToList();
        string head = text.Substring(0, open) + (own.Count > 0 ? "[" + string.Join(", ", own) + "]" : "");
        return head + body;
    }

    /// <summary>
    /// The same text with whole identifiers replaced - 'func(T) U' with T filled in is
    /// 'func(int64) U'. Identifiers only: a name inside a longer one is a different name, and the
    /// punctuation of a signature is not a name at all.
    /// </summary>
    private static string SubstituteNames(string text, Dictionary<string, string> replacements) {
        var sb = new System.Text.StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length) {
            if (!char.IsLetter(text[i]) && text[i] != '_') { sb.Append(text[i++]); continue; }
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            string word = text.Substring(start, i - start);
            sb.Append(replacements.TryGetValue(word, out var name) ? name : word);
        }
        return sb.ToString();
    }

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
            // a type parameter is in scope only inside the generic declaration that declares it
            if (symbol.Kind == SymbolKind.TypeParameter) {
                // the editor's path and the compiler's differ in casing on Windows, so compare
                // the way every other file lookup here does
                if (symbol.Owner == null || !string.Equals(symbol.Owner.File, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (offset < symbol.Owner.Declaration.Offset) continue;
                if (symbol.Owner.DeclaredEnd.Line > 0 && offset > symbol.Owner.DeclaredEnd.Offset) continue;
                items.Add(Item(symbol.Name, KindTypeParameter, $"type parameter of {symbol.Owner.Name}"));
                continue;
            }
            if (symbol.Kind is SymbolKind.Parameter or SymbolKind.Variable && symbol.Owner == callable) {
                // a local is only visible after it was declared
                if (symbol.Declaration.Offset > offset) continue;
                items.Add(Item(symbol.Name, KindVariable, symbol.DisplayType));
                continue;
            }
            if (symbol.Owner != null) continue;                 // members belong to '.' completion
            switch (symbol.Kind) {
                case SymbolKind.Class:
                    items.Add(Item(symbol.Name, KindClass, symbol.DisplayType));
                    break;
                case SymbolKind.Trait:
                    items.Add(Item(symbol.Name, KindInterface, symbol.DisplayType));
                    break;
                case SymbolKind.Function:
                    items.Add(Item(symbol.Name, KindFunction, symbol.DisplayType));
                    break;
                case SymbolKind.Variable:
                    items.Add(Item(symbol.Name, KindVariable, symbol.DisplayType));
                    break;
                case SymbolKind.Constant:
                    items.Add(Item(symbol.Name, KindConstant, symbol.DisplayType));
                    break;
            }
        }

        foreach (var typeName in BuiltinTypes) {
            items.Add(Item(typeName, KindTypeParameter, LanguageSurface.DescribeBuiltinType(typeName) ?? "builtin type"));
        }
        // builtin functions: print, len, append, ... with the signature they accept
        foreach (var builtin in LanguageSurface.Builtins) {
            items.Add(Item(builtin.Name, KindFunction, builtin.Signature));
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
