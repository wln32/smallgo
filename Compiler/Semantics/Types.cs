namespace Knot.Semantics;

public enum TypeKind {
    Int,
    /// <summary>A 32-bit signed integer: also what a rune literal ('a') is.</summary>
    Int32,
    Float,
    Bool,
    String,
    Void,
    Nil,
    Class,
    /// <summary>A trait used as a type: any value whose class implements it (dynamic dispatch).</summary>
    Trait,
    /// <summary>A function value: <c>func(int64) string</c> (first-class named functions).</summary>
    Function,
    List,
    Map,
    Nullable,
    Tuple,
    UntypedInt,
    UntypedFloat,
    Error,
}

/// <summary>A Knot type. Instances for the scalar types are shared singletons.</summary>
public sealed class SgType {
    public readonly TypeKind Kind;
    public readonly string? ClassName;

    /// <summary>Element type of <c>List[T]</c> or value type of <c>Map[K, V]</c>.</summary>
    public readonly SgType? ElemType;

    /// <summary>Key type of <c>Map[K, V]</c>.</summary>
    public readonly SgType? KeyType;

    /// <summary>Element types of <c>Tuple[...]</c>.</summary>
    public readonly IReadOnlyList<SgType>? Elements;

    /// <summary>Parameter types of a function type; null for every other kind.</summary>
    public readonly IReadOnlyList<SgType>? FunctionParams;

    /// <summary>Return type of a function type (null for a void one).</summary>
    public readonly SgType? FunctionReturn;

    /// <summary>
    /// Element names of <c>Tuple[sum int64, rest int64]</c>: nullable, and parallel to
    /// <see cref="Elements"/>. Like C#, names are only decoration — they never take part in type
    /// identity or in <see cref="SameAs"/>, they just enable <c>t.sum</c>.
    /// </summary>
    public readonly IReadOnlyList<string?>? ElementNames;

    private SgType(TypeKind kind, string? className = null, SgType? keyType = null, SgType? elemType = null,
        IReadOnlyList<SgType>? elements = null, IReadOnlyList<string?>? names = null,
        IReadOnlyList<SgType>? functionParams = null, SgType? functionReturn = null) {
        Kind = kind;
        ClassName = className;
        KeyType = keyType;
        ElemType = elemType;
        Elements = elements;
        ElementNames = names;
        FunctionParams = functionParams;
        FunctionReturn = functionReturn;
    }

    public static readonly SgType Int = new(TypeKind.Int);
    public static readonly SgType Int32 = new(TypeKind.Int32);
    public static readonly SgType Float = new(TypeKind.Float);
    public static readonly SgType Bool = new(TypeKind.Bool);
    public static readonly SgType String = new(TypeKind.String);
    public static readonly SgType Void = new(TypeKind.Void);
    public static readonly SgType Nil = new(TypeKind.Nil);
    public static readonly SgType Error = new(TypeKind.Error);
    public static readonly SgType UntypedInt = new(TypeKind.UntypedInt);
    public static readonly SgType UntypedFloat = new(TypeKind.UntypedFloat);

    public static SgType Class(string name) => new SgType(TypeKind.Class, name);

    /// <summary>
    /// <c>Show</c>: a trait used as a type. The value is some class instance that implements the
    /// trait; which class it is only matters at run time, so a call through it is dispatched on
    /// the value's own class. The trait's name lives in <see cref="ClassName"/> (it is a name,
    /// and the type has the same shape as a class type: a reference that can be nil).
    /// </summary>
    public static SgType Trait(string name) => new SgType(TypeKind.Trait, name);

    /// <summary>
    /// <c>func(int64) string</c>: a function value. A void function has no return type
    /// (null), which is also how <c>func(int64)</c> reads.
    /// </summary>
    public static SgType FunctionOf(IReadOnlyList<SgType> parameters, SgType? returnType) =>
        new SgType(TypeKind.Function, null, null, null, null, null, parameters, returnType);

    public static SgType ListOf(SgType element) => new SgType(TypeKind.List, null, null, element);

    public static SgType MapOf(SgType key, SgType value) => new SgType(TypeKind.Map, null, key, value);

    /// <summary>
    /// <c>Nullable[T]</c>: a value of type T, or nil. C# aligned — the argument must be a value
    /// type (int64, float64, bool, string), because class, List and Map values can already be nil.
    /// </summary>
    public static SgType NullableOf(SgType value) => new SgType(TypeKind.Nullable, null, null, value);

    /// <summary>
    /// <c>Tuple[A, B, ...]</c> — C# <c>ValueTuple</c> aligned: an immutable value holding its
    /// elements, compared element by element. <paramref name="names"/> is decoration only.
    /// </summary>
    public static SgType TupleOf(IReadOnlyList<SgType> elements, IReadOnlyList<string?>? names = null) =>
        new SgType(TypeKind.Tuple, null, null, null, elements, names);

    public bool IsTuple => Kind == TypeKind.Tuple;

    /// <summary>
    /// Class, trait, list and map values all carry a reference and have nil as their zero value
    /// (a trait value is a class instance seen through its trait, so it is nil-able too).
    /// </summary>
    public bool IsReference => Kind is TypeKind.Class or TypeKind.Trait or TypeKind.List or TypeKind.Map or TypeKind.Function;

    /// <summary>True for <c>Nullable[T]</c>.</summary>
    public bool IsNullableType => Kind == TypeKind.Nullable;

    /// <summary>The <c>T</c> of <c>Nullable[T]</c> (null for any other type).</summary>
    public SgType? Underlying => Kind == TypeKind.Nullable ? ElemType : null;

    public bool IsUntyped => Kind is TypeKind.UntypedInt or TypeKind.UntypedFloat;

    public bool IsNumeric => Kind is TypeKind.Int or TypeKind.Int32 or TypeKind.Float or TypeKind.UntypedInt or TypeKind.UntypedFloat;

    public bool IsClass => Kind == TypeKind.Class;

    /// <summary>True for a trait used as a type (dynamic dispatch), not for a constraint.</summary>
    public bool IsTrait => Kind == TypeKind.Trait;

    /// <summary>True for a function type (a function value), not for a function declaration.</summary>
    public bool IsFunction => Kind == TypeKind.Function;

    /// <summary>The trait's name of a trait type, null for every other kind.</summary>
    public string? TraitName => Kind == TypeKind.Trait ? ClassName : null;

    public string Display {
        get {
            switch (Kind) {
                case TypeKind.Int: return "int64";
                case TypeKind.Int32: return "int32";
                case TypeKind.Float: return "float64";
                case TypeKind.Bool: return "bool";
                case TypeKind.String: return "string";
                case TypeKind.Void: return "void";
                case TypeKind.Nil: return "nil";
                case TypeKind.Class: return ClassName!;
                case TypeKind.Trait: return ClassName!;
                case TypeKind.Function:
                    return $"func({string.Join(", ", FunctionParams!.Select(p => p.Display))})" +
                           (FunctionReturn != null && FunctionReturn.Kind != TypeKind.Void ? " " + FunctionReturn.Display : "");
                case TypeKind.List: return $"List[{ElemType!.Display}]";
                case TypeKind.Map: return $"Map[{KeyType!.Display}, {ElemType!.Display}]";
                case TypeKind.Nullable: return $"Nullable[{ElemType!.Display}]";
                case TypeKind.Tuple: return $"Tuple[{string.Join(", ", Elements!.Select(e => e.Display))}]";
                case TypeKind.UntypedInt: return "untyped int";
                case TypeKind.UntypedFloat: return "untyped float";
                default: return "<error>";
            }
        }
    }

    public bool SameAs(SgType other) {
        if (Kind != other.Kind) return false;
        if (ClassName != other.ClassName) return false;
        if ((ElemType == null) != (other.ElemType == null)) return false;
        if (ElemType != null && !ElemType.SameAs(other.ElemType!)) return false;
        if ((KeyType == null) != (other.KeyType == null)) return false;
        if (KeyType != null && !KeyType.SameAs(other.KeyType!)) return false;
        if ((FunctionParams == null) != (other.FunctionParams == null)) return false;
        if (FunctionParams != null) {
            if (FunctionParams.Count != other.FunctionParams!.Count) return false;
            for (int i = 0; i < FunctionParams.Count; i++) {
                if (!FunctionParams[i].SameAs(other.FunctionParams[i])) return false;
            }
            if (!(FunctionReturn ?? Void).SameAs(other.FunctionReturn ?? Void)) return false;
        }
        // element names are decoration: Tuple[a int64] and Tuple[int64] are the same type
        if ((Elements == null) != (other.Elements == null)) return false;
        if (Elements != null) {
            if (Elements.Count != other.Elements!.Count) return false;
            for (int i = 0; i < Elements.Count; i++) {
                if (!Elements[i].SameAs(other.Elements[i])) return false;
            }
        }
        return true;
    }

    public override string ToString() => Display;
}
