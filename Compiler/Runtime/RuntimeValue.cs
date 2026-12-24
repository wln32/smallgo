using System.Globalization;
using System.Text;
using SmallGo.Diagnostics;
using SmallGo.Semantics;

namespace SmallGo.Runtime;

public enum SgKind {
    Int,
    Float,
    Bool,
    String,
    Nil,
    Object,
}

/// <summary>A class instance. Every variable of a class type holds a reference to one of these.</summary>
public sealed class SgObject {
    public ClassInfo Class { get; }
    public SgValue[] Fields { get; }

    public SgObject(ClassInfo cls, SgValue[] fields) {
        Class = cls;
        Fields = fields;
    }
}

/// <summary>A runtime value of SmallGo v1. Reference semantics for class instances, nil included.</summary>
public sealed class SgValue {
    public readonly SgKind Kind;
    public readonly long IntValue;
    public readonly double FloatValue;
    public readonly bool BoolValue;
    public readonly string? StringValue;
    public readonly SgObject? ObjectValue;

    private SgValue(SgKind kind, long i, double f, bool b, string? s, SgObject? o) {
        Kind = kind;
        IntValue = i;
        FloatValue = f;
        BoolValue = b;
        StringValue = s;
        ObjectValue = o;
    }

    public static readonly SgValue Nil = new(SgKind.Nil, 0, 0, false, null, null);
    public static readonly SgValue True = new(SgKind.Bool, 0, 0, true, null, null);
    public static readonly SgValue False = new(SgKind.Bool, 0, 0, false, null, null);

    public static SgValue Int(long value) => new(SgKind.Int, value, 0, false, null, null);

    public static SgValue Float(double value) => new(SgKind.Float, 0, value, false, null, null);

    public static SgValue Bool(bool value) => value ? True : False;

    public static SgValue String(string value) => new(SgKind.String, 0, 0, false, value, null);

    public static SgValue Object(SgObject obj) => new(SgKind.Object, 0, 0, false, null, obj);

    public static SgValue Zero(SgType type) {
        switch (type.Kind) {
            case TypeKind.Int: return Int(0);
            case TypeKind.Float: return Float(0);
            case TypeKind.Bool: return False;
            case TypeKind.String: return String("");
            default: return Nil;
        }
    }

    public string Display() {
        switch (Kind) {
            case SgKind.Int: return IntValue.ToString(CultureInfo.InvariantCulture);
            case SgKind.Float: return FloatValue.ToString("R", CultureInfo.InvariantCulture);
            case SgKind.Bool: return BoolValue ? "true" : "false";
            case SgKind.String: return StringValue ?? "";
            case SgKind.Nil: return "nil";
            case SgKind.Object: {
                var obj = ObjectValue!;
                var sb = new StringBuilder(obj.Class.Name);
                sb.Append('{');
                for (int i = 0; i < obj.Class.Fields.Count; i++) {
                    if (i > 0) sb.Append(", ");
                    sb.Append(obj.Class.Fields[i].Name).Append(": ").Append(obj.Fields[i].Display());
                }
                sb.Append('}');
                return sb.ToString();
            }
            default: return "<unknown>";
        }
    }

    public override string ToString() => Display();
}

/// <summary>A runtime error, carrying the source position where it happened.</summary>
public sealed class SgRuntimeError : Exception {
    public SourcePos Pos { get; }

    public SgRuntimeError(SourcePos pos, string message) : base(message) {
        Pos = pos;
    }
}
