namespace Knot.Semantics;

/// <summary>
/// The parts of Knot that have no declaration in the source: keywords, the builtin type names and
/// the builtin functions. Completion, hover and semantic highlighting all describe the same list,
/// so it lives here once - a builtin that is offered by completion but unknown to hover (or the
/// other way round) would be worse than not offering it at all.
/// </summary>
public static class LanguageSurface {
    /// <summary>Every keyword of the language, in the order completion offers them.</summary>
    public static readonly string[] Keywords = {
        "class", "func", "if", "else", "for", "range", "return", "var", "const",
        "break", "continue", "nil", "true", "false", "public", "private", "comptime", "where",
        "trait", "impl", "package", "import", "is", "static", "defer", "extern",
    };

    /// <summary>Builtin type names (the ones that are not classes or traits of the program).</summary>
    public static readonly string[] BuiltinTypes = {
        "int64", "int32", "float64", "bool", "string", "List", "Map", "Nullable", "Tuple",
    };

    public readonly record struct Builtin(string Name, string Signature, string Doc);

    /// <summary>The builtin functions the checker knows, with the signature they accept.</summary>
    public static readonly Builtin[] Builtins = {
        new("print", "print(values...) : void", "prints its arguments with no separator and no newline"),
        new("println", "println(values...) : void", "prints its arguments separated by spaces, then a newline"),
        new("len", "len(value) : int64", "length of a string, a List[T] or a Map[K, V]"),
        new("append", "append(list, value) : List[T]", "appends to a List (a nil list becomes a new one) and returns it"),
        new("has", "has(map, key) : bool", "true when the Map has that key"),
        new("delete", "delete(map, key) : void", "removes the key from the Map"),
        new("keys", "keys(map) : List[K]", "the Map's keys, in sorted order"),
        new("values", "values(map) : List[V]", "the Map's values, ordered by their keys"),
        new("str", "str(value) : string", "the printed form of any value"),
        new("parseFloat", "parseFloat(text) : float64", "the float64 a decimal number names (std/strconv.ParseFloat checks the text first)"),
        new("panic", "panic(value) : void", "stops the program with a message and a stack trace, exit code 2"),
    };

    private static readonly Dictionary<string, string> KeywordDocs = new(StringComparer.Ordinal) {
        ["class"] = "declares a class; its names are auto-properties ('public x int64')",
        ["func"] = "declares a function, or a method when it has a receiver: func (p Point) Sum() int64",
        ["trait"] = "declares a trait: method signatures (and defaults) a class can promise",
        ["impl"] = "impl Trait for Class { ... }: the methods that keep the promise",
        ["if"] = "conditional branch; 'if comptime (form)' is decided at compile time and the other branch is dropped",
        ["else"] = "the branch taken when the 'if' condition is false",
        ["for"] = "for init; cond; post { ... } - or 'for x := range y { ... }'",
        ["range"] = "iterates a List (index, element) or a Map (key, value in sorted key order)",
        ["return"] = "returns from a function; several values make a Tuple",
        ["var"] = "declares a variable with a type or an initial value",
        ["const"] = "declares a constant; it is evaluated at compile time when it can be",
        ["break"] = "leaves the innermost loop",
        ["continue"] = "starts the next iteration of the innermost loop",
        ["nil"] = "the zero value of a class, List, Map or Nullable[T]",
        ["true"] = "the boolean true",
        ["false"] = "the boolean false",
        ["public"] = "visible to other packages (default for nothing: declarations are package-private)",
        ["private"] = "keeps a member inside its package",
        ["comptime"] = "evaluates a lisp form at compile time; the value replaces the expression",
        ["where"] = "a lisp predicate over the type parameters of a generic declaration",
        ["package"] = "names the package of a file - one directory is one package",
        ["import"] = "imports another package of the module; members are used as name.Member",
        ["is"] = "'x is T' is true when the value is a T at run time; inside 'if x is T' the variable narrows to T",
        ["static"] = "static func in an 'impl Class' block: an associated function (a constructor, a factory) called as Class.name(...)",
        ["defer"] = "'defer call(...)' evaluates the arguments now and runs the call when the enclosing function returns, last in first out",
        ["extern"] = "'extern func name(params) T' declares a function C provides: int64, float64, bool, string and void map to C's own types",
    };

    private static readonly Dictionary<string, string> TypeDocs = new(StringComparer.Ordinal) {
        ["int64"] = "64-bit signed integer",
        ["int32"] = "32-bit signed integer; a rune literal (\'a\') is one",
        ["float64"] = "64-bit floating point",
        ["bool"] = "true or false",
        ["string"] = "immutable text",
        ["List"] = "List[T]: a growable array with reference semantics",
        ["Map"] = "Map[K, V]: a hash map with reference semantics; keys are int64, string or bool",
        ["Nullable"] = "Nullable[T]: T or nil, for the value types int64, float64, bool and string",
        ["Tuple"] = "Tuple[A, B, ...]: an immutable value holding its elements",
    };

    private static readonly Dictionary<string, Builtin> BuiltinByName =
        Builtins.ToDictionary(b => b.Name, StringComparer.Ordinal);

    public static bool IsKeyword(string name) => KeywordDocs.ContainsKey(name);

    public static bool IsBuiltinType(string name) => TypeDocs.ContainsKey(name);

    public static bool IsBuiltinFunction(string name) => BuiltinByName.ContainsKey(name);

    public static string? DescribeKeyword(string name) =>
        KeywordDocs.TryGetValue(name, out var doc) ? doc : null;

    public static string? DescribeBuiltinType(string name) =>
        TypeDocs.TryGetValue(name, out var doc) ? doc : null;

    public static Builtin? FindBuiltin(string name) =>
        BuiltinByName.TryGetValue(name, out var builtin) ? builtin : null;
}
