using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

/// <summary>
/// A backing slot of an auto-property: the storage an instance holds. Knot has no user-visible
/// fields — these are keyed by the property that owns them and cannot be named from source.
/// </summary>
public sealed class FieldInfo {
    public string Name { get; }

    /// <summary>Symbol table entry for the property that owns this slot.</summary>
    public Symbol? Symbol { get; set; }

    public KnType Type { get; set; }
    public bool IsPublic { get; }
    public int Index { get; }
    public SourcePos Pos { get; }

    public FieldInfo(string name, KnType type, bool isPublic, int index, SourcePos pos) {
        Name = name;
        Type = type;
        IsPublic = isPublic;
        Index = index;
        Pos = pos;
    }
}

/// <summary>
/// One property of a class. An <b>auto</b> property (reading a value, <c>public x int64</c>) keeps it
/// in a backing slot; a <b>computed</b> property has no slot and is served by two hidden methods,
/// <c>x__get()</c> and <c>x__set(value)</c>, which is why nothing else in the compiler needed to
/// learn about accessors.
/// </summary>
public sealed class PropertyInfo {
    public string Name { get; }
    public Symbol? Symbol { get; set; }
    public KnType Type { get; set; }
    public bool IsPublic { get; }
    public SourcePos Pos { get; }

    /// <summary>Slot in the instance (auto-properties), or -1 when the property is computed.</summary>
    public int BackingIndex { get; }

    public bool HasGetter { get; }
    public bool HasSetter { get; }

    /// <summary>Hidden accessor methods; only set for computed properties.</summary>
    public FuncInfo? Getter { get; set; }
    public FuncInfo? Setter { get; set; }

    public PropertyInfo(string name, KnType type, bool isPublic, int backingIndex, bool hasGetter, bool hasSetter, SourcePos pos) {
        Name = name;
        Type = type;
        IsPublic = isPublic;
        BackingIndex = backingIndex;
        HasGetter = hasGetter;
        HasSetter = hasSetter;
        Pos = pos;
    }

    public bool IsAuto => BackingIndex >= 0;
}

/// <summary>
/// A class's indexer: what <c>g[i]</c> reads and writes. Like a computed property it has no
/// storage of its own — the two accessors are hidden methods <c>index__get(i)</c> and
/// <c>index__set(i, value)</c>, so the interpreter calls them like any other method.
/// </summary>
public sealed class IndexerInfo {
    public KnType ElementType { get; set; } = KnType.Error;
    public List<KnType> IndexTypes { get; } = new();
    public List<string> IndexNames { get; } = new();
    public bool IsPublic { get; }
    public SourcePos Pos { get; }
    public bool HasGetter { get; }
    public bool HasSetter { get; }

    public FuncInfo? Getter { get; set; }
    public FuncInfo? Setter { get; set; }

    public IndexerInfo(bool isPublic, bool hasGetter, bool hasSetter, SourcePos pos) {
        IsPublic = isPublic;
        HasGetter = hasGetter;
        HasSetter = hasSetter;
        Pos = pos;
    }

    public int Arity => IndexTypes.Count;
}

/// <summary>One method of a trait: the signature every implementor must provide.</summary>
public sealed class TraitMethodInfo {
    public string Name { get; }
    public Symbol? Symbol { get; set; }
    public KnType[] ParamTypes { get; set; } = Array.Empty<KnType>();
    public KnType ReturnType { get; set; } = KnType.Void;
    public SourcePos Pos { get; }

    /// <summary>Signature of the trait's default body, or null when the method is required.</summary>
    public TraitMethodDecl? Decl { get; }

    public bool HasDefault => Decl?.Body != null;

    public TraitMethodInfo(string name, TraitMethodDecl decl, SourcePos pos) {
        Name = name;
        Decl = decl;
        Pos = pos;
    }

    public string Signature =>
        $"{Name}({string.Join(", ", ParamTypes.Select(t => t.Display))}) : {ReturnType.Display}";
}

/// <summary>A trait: a named set of method signatures, some of them with default bodies.</summary>
public sealed class TraitInfo {
    public string Name { get; }
    public Symbol? Symbol { get; set; }
    public bool IsPublic { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public List<TraitMethodInfo> Methods { get; } = new();
    public Dictionary<string, TraitMethodInfo> MethodByName { get; } = new();

    /// <summary>
    /// The template this instance came from, or null for a trait that was declared as itself.
    /// Two instances of the same template are two different traits here, but one class can only
    /// ever implement one of them - see <c>RegisterImpl</c>.
    /// </summary>
    public TraitDecl? Template { get; set; }

    /// <summary>The concrete type arguments of this instantiation, e.g. [int64] for Iterator[int64].</summary>
    public List<KnType> TypeArguments { get; } = new();

    /// <summary>
    /// The traits this one builds on, resolved: <c>trait Both: Base</c> has Base here. A class that
    /// implements this trait has to implement them too, and a bound `T: Base` accepts it.
    /// </summary>
    public List<TraitInfo> Supertraits { get; } = new();

    public TraitInfo(string name, bool isPublic, string file, SourcePos pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Pos = pos;
    }

    /// <summary>
    /// The method of this trait - or of a trait it builds on: a <c>Both</c> value has Base's methods
    /// too. <paramref name="owner"/> is the trait that declared it, which is what a call is
    /// dispatched through.
    /// </summary>
    public TraitMethodInfo? MethodOf(string name, out TraitInfo owner) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TraitInfo>();
        queue.Enqueue(this);
        while (queue.Count > 0) {
            var trait = queue.Dequeue();
            if (!seen.Add(trait.Name)) continue;
            if (trait.MethodByName.TryGetValue(name, out var method)) {
                owner = trait;
                return method;
            }
            foreach (var super in trait.Supertraits) queue.Enqueue(super);
        }
        owner = this;
        return null;
    }
}

/// <summary>One <c>impl Trait for Class</c> block: what a class promised and where it said so.</summary>
public sealed class ImplInfo {
    public TraitInfo Trait { get; }
    public ClassInfo Class { get; }
    public SourcePos Pos { get; }
    public string File { get; }

    public ImplInfo(TraitInfo trait, ClassInfo cls, SourcePos pos, string file) {
        Trait = trait;
        Class = cls;
        Pos = pos;
        File = file;
    }
}

public sealed class ClassInfo {
    public string Name { get; }

    /// <summary>Symbol table entry for this class (null for compiler generated instances).</summary>
    public Symbol? Symbol { get; set; }

    /// <summary>The declared template this instance came from, if any.</summary>
    public ClassDecl? Template { get; set; }

    /// <summary>
    /// The concrete types a template was instantiated with, in the template's parameter order -
    /// empty for a class that is not an instance. A call of a generic method needs them to fill
    /// the class's own type parameters before the ones written at the call site.
    /// </summary>
    public List<KnType> TypeArguments { get; } = new();

    public bool IsPublic { get; }
    public string File { get; }
    public SourcePos Pos { get; }

    /// <summary>Backing slots, in declaration order: what an instance actually stores.</summary>
    public List<FieldInfo> Fields { get; } = new();

    /// <summary>Slot lookup by name (auto-properties only).</summary>
    public Dictionary<string, FieldInfo> FieldByName { get; } = new();

    /// <summary>Every property in declaration order (auto and computed).</summary>
    public List<PropertyInfo> Properties { get; } = new();
    public Dictionary<string, PropertyInfo> PropertyByName { get; } = new();

    public Dictionary<string, FuncInfo> Methods { get; } = new();

    /// <summary>The class's indexer, if it declares one.</summary>
    public IndexerInfo? Indexer { get; set; }

    /// <summary>Traits this class implements, in declaration order.</summary>
    public List<ImplInfo> Impls { get; } = new();

    /// <summary>The impl of one trait, or null when the class does not implement it.</summary>
    public ImplInfo? ImplOf(string traitName) => Impls.FirstOrDefault(i => i.Trait.Name == traitName);
    public List<FuncInfo> MethodOrder { get; } = new();

    public ClassInfo(string name, bool isPublic, string file, SourcePos pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Pos = pos;
    }

    public bool HasMethod(string name) => Methods.ContainsKey(name);

    /// <summary>True when the class has a property with a hand-written accessor.</summary>
    public bool HasComputedProperty => Properties.Any(p => !p.IsAuto);
}

public sealed class FuncInfo {
    public string Name { get; }

    /// <summary>Symbol table entry for this function/method (null for monomorphized copies).</summary>
    public Symbol? Symbol { get; set; }

    /// <summary>Symbols of the declared parameters, in order.</summary>
    public List<Symbol> ParameterSymbols { get; } = new();

    public bool IsPublic { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public FuncDecl Decl { get; }
    public KnType ReturnType { get; set; } = KnType.Void;
    public KnType[] ParamTypes { get; set; } = Array.Empty<KnType>();
    public string[] ParamNames { get; set; } = Array.Empty<string>();

    /// <summary>Class that owns this method, or null for a plain function.</summary>
    public ClassInfo? Owner { get; set; }

    /// <summary>Receiver type of a method (always a class type in Knot).</summary>
    public KnType? ReceiverType { get; set; }

    public string? ReceiverName => Decl.Receiver?.Name;

    public FuncInfo(string name, bool isPublic, string file, SourcePos pos, FuncDecl decl) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Pos = pos;
        Decl = decl;
    }

    public bool IsMethod => Owner != null;

    /// <summary>
    /// True for <c>static func</c> in an <c>impl Class</c> block: the function belongs to the class
    /// but has no receiver, so it is called as <c>Class.name(...)</c> and behaves like a free
    /// function everywhere else (<see cref="IsMethod"/> is still true: it has an owner).
    /// </summary>
    public bool IsStatic { get; set; }

    /// <summary>True for a method that has a receiver (<c>this</c>).</summary>
    public bool IsInstanceMethod => IsMethod && !IsStatic;

    /// <summary>
    /// True for an <c>extern func</c>: C provides it, so there is no body to check and no body to
    /// emit - only a call to make.
    /// </summary>
    public bool IsExtern { get; set; }

    /// <summary>The C symbol an extern function calls: its Knot name, or what <c>as "..."</c> said.</summary>
    public string? ExternName { get; set; }

    /// <summary>True when this is a monomorphized copy of a generic declaration.</summary>
    public bool IsInstance { get; set; }

    /// <summary>
    /// How many leading parameters are the receiver, passed like any other argument: a method
    /// that is a family of functions carries it ('Box.Map[T, U](b Box[T], this Box[T], f …)').
    /// The author never wrote it, so a signature an editor shows leaves it out.
    /// </summary>
    public int ReceiverSlots { get; set; }

    /// <summary>
    /// The signature of this copy, as the author would have written it with the type arguments
    /// filled in: 'func(f func(int64) string) string'. The receivers it is passed are left out.
    /// </summary>
    public string ConcreteSignature() {
        var parts = new List<string>();
        for (int i = ReceiverSlots; i < ParamTypes.Length; i++) {
            string name = i < ParamNames.Length ? ParamNames[i] : "";
            parts.Add(name.Length == 0 ? ParamTypes[i].Display : $"{name} {ParamTypes[i].Display}");
        }
        string text = "func(" + string.Join(", ", parts) + ")";
        return ReturnType.Kind == TypeKind.Void ? text : text + " " + ReturnType.Display;
    }

    /// <summary>
    /// True for the hidden methods a property accessor becomes (<c>x__get</c> / <c>x__set</c>).
    /// They are real methods to the checker and the interpreter, but they must never show up in an
    /// editor outline, in `knot symbols` or in completions.
    /// </summary>
    public bool IsSynthetic { get; set; }

    /// <summary>How to name a synthetic accessor in a diagnostic, e.g. <c>property 'x' getter</c>.</summary>
    public string? SyntheticLabel { get; set; }

    /// <summary>Why the null-check in <see cref="DisplayName"/>: a static function's name is already 'Class.name'.</summary>
    public string DisplayName => Owner == null || IsStatic ? Name : $"{Owner.Name}.{Name}";
}

public sealed class VarInfo {
    public string Name { get; }

    /// <summary>Symbol table entry for this global variable/constant.</summary>
    public Symbol? Symbol { get; set; }

    public bool IsPublic { get; }
    public bool IsConst { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public TypeRef? DeclaredType { get; }
    public Expr? Init { get; }
    public KnType Type { get; set; } = KnType.Error;

    /// <summary>True once the initializer has been checked (globals initialize in source order).</summary>
    public bool Checked { get; set; }

    public VarInfo(string name, bool isPublic, bool isConst, string file, SourcePos pos, TypeRef? declaredType, Expr? init) {
        Name = name;
        IsPublic = isPublic;
        IsConst = isConst;
        File = file;
        Pos = pos;
        DeclaredType = declaredType;
        Init = init;
    }
}

/// <summary>
/// One <c>x is T</c>: the type it tests for, and - when the static type already decided the answer -
/// the result, so neither the interpreter nor the C backend has to look at run-time values.
/// </summary>
public sealed class IsCheck {
    public KnType Type { get; set; } = KnType.Bool;
    public bool Static { get; set; }
    public bool Result { get; set; }

    public IsCheck(KnType type) {
        Type = type;
    }
}
/// <summary>
/// One <c>for ... range it</c> over an iterator: what <c>Next()</c> yields, and whether the loop
/// writes two names to destructure a Tuple element.
/// </summary>
public sealed class RangeIterator {
    /// <summary>The element type - the <c>T</c> of <c>func Next() (T, bool)</c>.</summary>
    public KnType Element { get; set; } = KnType.Error;

    /// <summary>
    /// True for <c>for k, v := range it</c> when the element is a <c>Tuple[A, B]</c>: the two
    /// names are that tuple's two elements. False means the loop writes at most one name and it
    /// gets the element itself.
    /// </summary>
    public bool Destructured { get; set; }
}

/// <summary>
/// What the checker learned about one node beyond its own shape. It is written while checking and
/// only read afterwards, so all of it lives in one record: adding a fact is a field here, not
/// another dictionary that three consumers each have to remember to consult - which is how
/// <c>Types</c>, <c>Nullable</c>, <c>PackageRefs</c>, <c>IsChecks</c>, <c>RangeIterators</c>,
/// <c>Literals</c> and <c>TupleIndices</c> used to grow, one per feature.
/// </summary>
public sealed class NodeInfo {
    /// <summary>The type the node was checked to have. Null while it is not known yet.</summary>
    public KnType? Type { get; set; }

    /// <summary>
    /// For a package-qualified node (<c>shapes.Distance(..)</c>, <c>shapes.Limit</c>): the name it
    /// resolves to inside the program. The interpreter needs it because "shapes" is not a value.
    /// </summary>
    public string? PackageRef { get; set; }

    /// <summary>For an <c>is</c> expression: what it tests, and whether the checker answered it.</summary>
    public IsCheck? Is { get; set; }

    /// <summary>
    /// For a <c>for ... range</c> that walks an <c>Iterator</c> rather than a List or a Map: what
    /// <c>Next()</c> yields. A loop with no record here is a container loop.
    /// </summary>
    public RangeIterator? Range { get; set; }

    /// <summary>The anonymous function behind a function literal - it has no name to be in Functions.</summary>
    public FuncInfo? Literal { get; set; }

    /// <summary>For a <c>t.sum</c> / <c>t.Item2</c> node: which tuple element it selects, else -1.</summary>
    public int TupleIndex { get; set; } = -1;

    /// <summary>
    /// True when the value may be nil because it came out of a <c>?.</c> chain. A reference type
    /// can hold nil anyway; a value type (int64...) is only usable after <c>??</c> gives it a
    /// fallback. The interpreter uses the same fact to skip the rest of a chain.
    /// </summary>
    public bool Nullable { get; set; }
}

public sealed class CheckResult {
    private readonly Dictionary<Node, NodeInfo> _nodes = new();

    /// <summary>What is known about a node, or null when the checker recorded nothing about it.</summary>
    public NodeInfo? Of(Node node) => _nodes.TryGetValue(node, out var info) ? info : null;

    /// <summary>The record for a node, created on first use. This is the checker's way in.</summary>
    public NodeInfo For(Node node) {
        if (!_nodes.TryGetValue(node, out var info)) {
            info = new NodeInfo();
            _nodes[node] = info;
        }
        return info;
    }

    /// <summary>Every node the checker has something to say about, for a backend's one-time pass.</summary>
    public IEnumerable<KeyValuePair<Node, NodeInfo>> Annotated => _nodes;

    // ---- the questions the backends and the editor ask -------------------------------------

    public KnType? TypeOf(Node node) => Of(node)?.Type;
    public string? PackageRefOf(Node node) => Of(node)?.PackageRef;
    public bool IsNullable(Node node) => Of(node)?.Nullable ?? false;
    public int TupleIndexOf(Node node) => Of(node)?.TupleIndex ?? -1;
    public IsCheck? IsCheckAt(Node node) => Of(node)?.Is;
    public RangeIterator? RangeIteratorAt(Node node) => Of(node)?.Range;
    public FuncInfo? LiteralAt(Node node) => Of(node)?.Literal;

    /// <summary>Every function literal of the program, in the order they were checked.</summary>
    public IEnumerable<FuncInfo> Literals => _nodes.Values.Where(i => i.Literal != null).Select(i => i.Literal!);

    /// <summary>True when the program has a function literal, i.e. a closure.</summary>
    public bool HasClosures => _nodes.Values.Any(i => i.Literal != null);

    /// <summary>
    /// Every place a package name is written (<c>shapes</c> in <c>shapes.Point</c>, and the path of
    /// an <c>import</c>): what hover and go-to-definition need on a name that is not a value.
    /// </summary>
    public List<PackageReference> PackageNameRefs { get; } = new();

    /// <summary>The package reference covering a source position, if any.</summary>
    public PackageReference? PackageRefAt(SourcePos pos) {
        foreach (var reference in PackageNameRefs) {
            if (reference.File != pos.File) continue;
            if (pos.Offset >= reference.Position.Offset && pos.Offset < reference.Position.Offset + reference.Length) {
                return reference;
            }
        }
        return null;
    }

    // ---- symbol table (for editors: definition / references / rename / completion)

    /// <summary>Every declared name, in declaration order.</summary>
    public List<Symbol> Symbols { get; } = new();

    /// <summary>Every name occurrence (declaration or use), sorted by file and offset.</summary>
    public List<NameOccurrence> Names { get; } = new();

    /// <summary>Occurrences by file, for editor lookups.</summary>
    public Dictionary<string, List<NameOccurrence>> NamesByFile { get; } = new();

    /// <summary>The occurrence at a source position, if any (used by go-to-definition etc.).</summary>
    public NameOccurrence? OccurrenceAt(SourcePos pos) {
        if (!NamesByFile.TryGetValue(pos.File, out var list)) return null;
        foreach (var occurrence in list) {
            if (occurrence.Contains(pos)) return occurrence;
        }
        return null;
    }

    /// <summary>All references of a symbol, declaration included (what "find references" shows).</summary>
    public List<SourcePos> AllOccurrencesOf(Symbol symbol) {
        var result = new List<SourcePos> { symbol.Declaration };
        result.AddRange(symbol.References);
        result.Sort((a, b) => a.File == b.File ? a.Offset.CompareTo(b.Offset) : string.CompareOrdinal(a.File, b.File));
        return result;
    }

    /// <summary>The package the program starts in: its declarations are stored unqualified.</summary>
    public string EntryPackage { get; set; } = "main";

    /// <summary>Package of every file, so a runtime can resolve a name relative to where it is used.</summary>
    public Dictionary<string, string> PackageOfFile { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ClassInfo> Classes { get; } = new();
    public List<ClassInfo> ClassOrder { get; } = new();
    public Dictionary<string, TraitInfo> Traits { get; } = new();

    /// <summary>
    /// Every method that is a family of functions rather than one, by the owner's stored name:
    /// 'List' → Contains, Map, …, 'string' → Split, Trim, …, 'Box' → Map, Pair. They belong to no
    /// <see cref="ClassInfo.Methods"/>, so the editor asks for them by owner - the same way it asks
    /// a class for its properties and plain methods.
    /// </summary>
    public Dictionary<string, List<Symbol>> MethodTemplates { get; } = new();

    /// <summary>
    /// The name a class's methods with type parameters are registered under: the template's name
    /// for an instance (its methods come from the template) and the class's own name otherwise,
    /// qualified by the package the way every other stored name of the program is.
    /// </summary>
    public string OwnerKeyOf(ClassInfo cls) {
        string name = cls.Template?.Name ?? cls.Name;
        string file = cls.Template?.File ?? cls.File;
        string package = PackageOfFile.TryGetValue(file, out var p) ? p : "";
        return package.Length == 0 || package == EntryPackage ? name : package + "." + name;
    }

    /// <summary>The stored name a trait template's extension methods are registered under.</summary>
    public string OwnerKeyOf(TraitDecl trait) {
        string package = PackageOfFile.TryGetValue(trait.File, out var p) ? p : "";
        return package.Length == 0 || package == EntryPackage ? trait.Name : package + "." + trait.Name;
    }
    public Dictionary<string, FuncInfo> Functions { get; } = new();
    public Dictionary<string, VarInfo> Globals { get; } = new();
    public List<VarInfo> GlobalOrder { get; } = new();
    public List<FuncInfo> Methods { get; } = new();
}

/// <summary>
/// One written use of a package name: a qualifier in code (<c>shapes</c> in <c>shapes.Point</c>) or
/// the path of an import declaration. A package is not a value, so this carries what an editor
/// shows instead: its name, its import path and where its <c>package</c> clause lives.
/// </summary>
public sealed class PackageReference {
    /// <summary>File the name was written in.</summary>
    public string File { get; init; } = "";

    /// <summary>Where the name (or path) starts.</summary>
    public SourcePos Position { get; init; }

    /// <summary>Length of the written text, for hover ranges.</summary>
    public int Length { get; init; }

    /// <summary>What was written: the alias, the package name, or the import path.</summary>
    public string Written { get; init; } = "";

    /// <summary>The package's declared name.</summary>
    public string PackageName { get; init; } = "";

    /// <summary>Its import path ("app/shapes").</summary>
    public string ImportPath { get; init; } = "";

    /// <summary>How many files the package has.</summary>
    public int FileCount { get; init; }

    /// <summary>Position of the <c>package X</c> clause in that package (Line 0 when undeclared).</summary>
    public SourcePos DeclaredAt { get; init; }

    /// <summary>A file of the package, for a definition target when there is no clause to jump to.</summary>
    public string FirstFile { get; init; } = "";
}
