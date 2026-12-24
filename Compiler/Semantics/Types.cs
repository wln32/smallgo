namespace SmallGo.Semantics;

public enum TypeKind {
    Int,
    Float,
    Bool,
    String,
    Void,
    Nil,
    Class,
    UntypedInt,
    UntypedFloat,
    Error,
}

/// <summary>A SmallGo type. Instances for the scalar types are shared singletons.</summary>
public sealed class SgType {
    public readonly TypeKind Kind;
    public readonly string? ClassName;

    private SgType(TypeKind kind, string? className = null) {
        Kind = kind;
        ClassName = className;
    }

    public static readonly SgType Int = new(TypeKind.Int);
    public static readonly SgType Float = new(TypeKind.Float);
    public static readonly SgType Bool = new(TypeKind.Bool);
    public static readonly SgType String = new(TypeKind.String);
    public static readonly SgType Void = new(TypeKind.Void);
    public static readonly SgType Nil = new(TypeKind.Nil);
    public static readonly SgType Error = new(TypeKind.Error);
    public static readonly SgType UntypedInt = new(TypeKind.UntypedInt);
    public static readonly SgType UntypedFloat = new(TypeKind.UntypedFloat);

    public static SgType Class(string name) => new SgType(TypeKind.Class, name);

    public bool IsUntyped => Kind is TypeKind.UntypedInt or TypeKind.UntypedFloat;

    public bool IsNumeric => Kind is TypeKind.Int or TypeKind.Float or TypeKind.UntypedInt or TypeKind.UntypedFloat;

    public bool IsClass => Kind == TypeKind.Class;

    public string Display {
        get {
            switch (Kind) {
                case TypeKind.Int: return "int64";
                case TypeKind.Float: return "float64";
                case TypeKind.Bool: return "bool";
                case TypeKind.String: return "string";
                case TypeKind.Void: return "void";
                case TypeKind.Nil: return "nil";
                case TypeKind.Class: return ClassName!;
                case TypeKind.UntypedInt: return "untyped int";
                case TypeKind.UntypedFloat: return "untyped float";
                default: return "<error>";
            }
        }
    }

    public bool SameAs(SgType other) => Kind == other.Kind && ClassName == other.ClassName;

    public override string ToString() => Display;
}
