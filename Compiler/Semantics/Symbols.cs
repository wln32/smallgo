using SmallGo.Diagnostics;
using SmallGo.Syntax;

namespace SmallGo.Semantics;

public sealed class FieldInfo {
    public string Name { get; }
    public SgType Type { get; set; }
    public bool IsPublic { get; }
    public int Index { get; }
    public SourcePos Pos { get; }

    public FieldInfo(string name, SgType type, bool isPublic, int index, SourcePos pos) {
        Name = name;
        Type = type;
        IsPublic = isPublic;
        Index = index;
        Pos = pos;
    }
}

public sealed class ClassInfo {
    public string Name { get; }
    public bool IsPublic { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public List<FieldInfo> Fields { get; } = new();
    public Dictionary<string, FieldInfo> FieldByName { get; } = new();
    public Dictionary<string, FuncInfo> Methods { get; } = new();
    public List<FuncInfo> MethodOrder { get; } = new();

    public ClassInfo(string name, bool isPublic, string file, SourcePos pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Pos = pos;
    }

    public bool HasMethod(string name) => Methods.ContainsKey(name);
}

public sealed class FuncInfo {
    public string Name { get; }
    public bool IsPublic { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public FuncDecl Decl { get; }
    public SgType ReturnType { get; set; } = SgType.Void;
    public SgType[] ParamTypes { get; set; } = Array.Empty<SgType>();
    public string[] ParamNames { get; set; } = Array.Empty<string>();

    /// <summary>Class that owns this method, or null for a plain function.</summary>
    public ClassInfo? Owner { get; set; }

    /// <summary>Receiver type of a method (always a class type in SmallGo).</summary>
    public SgType? ReceiverType { get; set; }

    public string? ReceiverName => Decl.Receiver?.Name;

    public FuncInfo(string name, bool isPublic, string file, SourcePos pos, FuncDecl decl) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Pos = pos;
        Decl = decl;
    }

    public bool IsMethod => Owner != null;

    /// <summary>True when this is a monomorphized copy of a generic declaration.</summary>
    public bool IsInstance { get; set; }

    public string DisplayName => Owner == null ? Name : $"{Owner.Name}.{Name}";
}

public sealed class VarInfo {
    public string Name { get; }
    public bool IsPublic { get; }
    public bool IsConst { get; }
    public string File { get; }
    public SourcePos Pos { get; }
    public TypeRef? DeclaredType { get; }
    public Expr? Init { get; }
    public SgType Type { get; set; } = SgType.Error;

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

public sealed class CheckResult {
    /// <summary>Resolved type per AST node; missing entries mean "no coercion needed".</summary>
    public Dictionary<Node, SgType> Types { get; } = new();

    /// <summary>
    /// Nodes whose value may be nil because they came out of a <c>?.</c> chain. A reference type
    /// can hold nil anyway; a value type (int64...) is only usable after <c>??</c> gives it a
    /// fallback. The interpreter uses the same set to skip the rest of a chain.
    /// </summary>
    public HashSet<Node> Nullable { get; } = new();

    /// <summary>For a <c>t.sum</c> / <c>t.Item2</c> node: which tuple element it selects.</summary>
    public Dictionary<Node, int> TupleIndices { get; } = new();

    public Dictionary<string, ClassInfo> Classes { get; } = new();
    public List<ClassInfo> ClassOrder { get; } = new();
    public Dictionary<string, FuncInfo> Functions { get; } = new();
    public Dictionary<string, VarInfo> Globals { get; } = new();
    public List<VarInfo> GlobalOrder { get; } = new();
    public List<FuncInfo> Methods { get; } = new();
}
