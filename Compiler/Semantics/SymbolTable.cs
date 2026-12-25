using Knot.Diagnostics;

namespace Knot.Semantics;

public enum SymbolKind {
    Class,
    Property,
    Method,
    Function,
    Parameter,
    Variable,
    Constant,
    TypeParameter,
    Trait,
}

/// <summary>
/// A declared name. The symbol table lives in <see cref="CheckResult"/> and is what an editor
/// needs for go-to-definition, find-references, rename and completion.
/// </summary>
public sealed class Symbol {
    public string Name { get; }
    public SymbolKind Kind { get; }
    public SgType Type { get; set; } = SgType.Error;

    /// <summary>Position of the declared identifier itself (not the whole declaration).</summary>
    public SourcePos Declaration { get; }

    /// <summary>Start of the enclosing declaration/statement — used for outline views.</summary>
    public SourcePos Scope { get; }

    /// <summary>End of the whole declaration (exclusive), for outline ranges and folding.</summary>
    public SourcePos DeclaredEnd { get; set; }

    /// <summary>Class that owns a field or method, or callable that owns a parameter/local.</summary>
    public Symbol? Owner { get; set; }

    public bool IsPublic { get; }
    public string File => Declaration.File;

    /// <summary>Every place the name is used (not including the declaration itself).</summary>
    public HashSet<SourcePos> References { get; } = new();

    public Symbol(string name, SymbolKind kind, SourcePos declaration, SourcePos scope, bool isPublic = false) {
        Name = name;
        Kind = kind;
        Declaration = declaration;
        Scope = scope;
        IsPublic = isPublic;
    }

    public override string ToString() => $"{Kind} {Name} : {Type.Display}";
}

/// <summary>
/// One occurrence of a name in the source: a declaration or a use. Recorded with the exact
/// identifier position and length so an editor can map a cursor offset to a symbol directly,
/// without walking the AST.
/// </summary>
public sealed class NameOccurrence {
    public string Name { get; }
    public SourcePos Position { get; }
    public int Length { get; }
    public Symbol? Symbol { get; set; }
    public bool IsDeclaration { get; }

    public NameOccurrence(string name, SourcePos position, bool isDeclaration) {
        Name = name;
        Position = position;
        Length = name.Length;
        IsDeclaration = isDeclaration;
    }

    public bool Contains(SourcePos pos) =>
        pos.File == Position.File && pos.Offset >= Position.Offset && pos.Offset < Position.Offset + Length;

    public override string ToString() =>
        $"{Position}: {(IsDeclaration ? "decl" : "use")} {Name} -> {(Symbol == null ? "<unresolved>" : Symbol.ToString())}";
}
