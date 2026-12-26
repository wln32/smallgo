using System.Globalization;
using System.Text;
using Knot.Diagnostics;
using Knot.Semantics;

namespace Knot.Runtime;

public enum SgKind {
    Int,
    Float,
    Bool,
    String,
    Nil,
    Object,
    List,
    Map,
    Tuple,
    /// <summary>A function value: a named function passed around as a value (C1).</summary>
    Function,
    /// <summary>A closure: a function literal plus the environment it captured by reference.</summary>
    Closure,
}

/// <summary>A map key: int64, string or bool. Ordered so that <c>keys</c> is deterministic.</summary>
public readonly struct SgMapKey : IEquatable<SgMapKey>, IComparable<SgMapKey> {
    public readonly SgKind Kind;
    public readonly long IntValue;
    public readonly bool BoolValue;
    public readonly string StringValue;

    private SgMapKey(SgKind kind, long i, bool b, string s) {
        Kind = kind;
        IntValue = i;
        BoolValue = b;
        StringValue = s;
    }

    public static SgMapKey Of(SgValue value, SourcePos pos) {
        switch (value.Kind) {
            case SgKind.Int: return new SgMapKey(SgKind.Int, value.IntValue, false, "");
            case SgKind.Bool: return new SgMapKey(SgKind.Bool, 0, value.BoolValue, "");
            case SgKind.String: return new SgMapKey(SgKind.String, 0, false, value.StringValue!);
            default:
                throw new SgRuntimeError(pos, $"map keys must be int64, string or bool, got {TypeWords.Describe(value.Kind)}");
        }
    }

    public bool Equals(SgMapKey other) =>
        Kind == other.Kind && IntValue == other.IntValue && BoolValue == other.BoolValue && StringValue == other.StringValue;

    public override bool Equals(object? obj) => obj is SgMapKey other && Equals(other);

    public override int GetHashCode() => Kind switch {
        SgKind.Int => IntValue.GetHashCode(),
        SgKind.Bool => BoolValue.GetHashCode(),
        _ => StringValue.GetHashCode(StringComparison.Ordinal),
    };

    public int CompareTo(SgMapKey other) {
        if (Kind != other.Kind) return ((int)Kind).CompareTo((int)other.Kind);
        switch (Kind) {
            case SgKind.Int: return IntValue.CompareTo(other.IntValue);
            case SgKind.Bool: return BoolValue.CompareTo(other.BoolValue);
            default: return string.CompareOrdinal(StringValue, other.StringValue);
        }
    }

    public SgValue ToValue() => Kind switch {
        SgKind.Int => SgValue.Int(IntValue),
        SgKind.Bool => SgValue.Bool(BoolValue),
        _ => SgValue.String(StringValue),
    };
}

internal static class TypeWords {
    public static string Describe(SgKind kind) => kind switch {
        SgKind.Int => "int64",
        SgKind.Float => "float64",
        SgKind.Bool => "bool",
        SgKind.String => "string",
        SgKind.Nil => "nil",
        SgKind.Object => "a class value",
        SgKind.List => "a List",
        SgKind.Map => "a Map",
        _ => "a value",
    };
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

/// <summary>A runtime value of Knot v1. Reference semantics for class instances, lists and maps.</summary>
public sealed class SgValue {
    public readonly SgKind Kind;
    public readonly long IntValue;
    public readonly double FloatValue;
    public readonly bool BoolValue;
    public readonly string? StringValue;
    public readonly SgObject? ObjectValue;
    public readonly List<SgValue>? ListValue;
    public readonly Dictionary<SgMapKey, SgValue>? MapValue;

    /// <summary>Elements of a tuple value (immutable: a tuple is a value).</summary>
    public readonly SgValue[]? TupleItems;

    /// <summary>The function a function value names, and its printed name.</summary>
    public readonly Knot.Semantics.FuncInfo? FunctionValue;

    /// <summary>
    /// The captured environment of a closure (an interpreter Env: kept as object so the value model
    /// does not have to know about it). Capture is by reference - the closure shares the cells.
    /// </summary>
    public readonly object? ClosureEnv;

    private SgValue(SgKind kind, long i, double f, bool b, string? s, SgObject? o,
        List<SgValue>? list = null, Dictionary<SgMapKey, SgValue>? map = null, SgValue[]? tuple = null,
        Knot.Semantics.FuncInfo? function = null, object? closureEnv = null) {
        Kind = kind;
        IntValue = i;
        FloatValue = f;
        BoolValue = b;
        StringValue = s;
        ObjectValue = o;
        ListValue = list;
        MapValue = map;
        TupleItems = tuple;
        FunctionValue = function;
        ClosureEnv = closureEnv;
    }

    public static readonly SgValue Nil = new(SgKind.Nil, 0, 0, false, null, null);
    public static readonly SgValue True = new(SgKind.Bool, 0, 0, true, null, null);
    public static readonly SgValue False = new(SgKind.Bool, 0, 0, false, null, null);

    public static SgValue Int(long value) => new(SgKind.Int, value, 0, false, null, null);

    public static SgValue Float(double value) => new(SgKind.Float, 0, value, false, null, null);

    public static SgValue Bool(bool value) => value ? True : False;

    public static SgValue String(string value) => new(SgKind.String, 0, 0, false, value, null);

    public static SgValue Object(SgObject obj) => new(SgKind.Object, 0, 0, false, null, obj);

    public static SgValue List(List<SgValue> items) => new(SgKind.List, 0, 0, false, null, null, list: items);

    public static SgValue Map(Dictionary<SgMapKey, SgValue> entries) =>
        new(SgKind.Map, 0, 0, false, null, null, map: entries);

    public static SgValue Tuple(SgValue[] items) =>
        new(SgKind.Tuple, 0, 0, false, null, null, tuple: items);

    public static SgValue Function(Knot.Semantics.FuncInfo function) =>
        new(SgKind.Function, 0, 0, false, null, null, function: function);

    public static SgValue Closure(Knot.Semantics.FuncInfo function, object env) =>
        new(SgKind.Closure, 0, 0, false, null, null, function: function, closureEnv: env);

    public static SgValue Zero(SgType type) {
        switch (type.Kind) {
            case TypeKind.Int: return Int(0);
            case TypeKind.Int32: return Int(0);
            case TypeKind.Float: return Float(0);
            case TypeKind.Bool: return False;
            case TypeKind.String: return String("");
            default: return Nil;
        }
    }

    public string Display() => Display(0);

    private string Display(int depth) {
        switch (Kind) {
            case SgKind.Int: return IntValue.ToString(CultureInfo.InvariantCulture);
            case SgKind.Float: return FloatValue.ToString("R", CultureInfo.InvariantCulture);
            case SgKind.Bool: return BoolValue ? "true" : "false";
            case SgKind.String: return StringValue ?? "";
            case SgKind.Nil: return "nil";
            case SgKind.Function:
            case SgKind.Closure: return $"<func {FunctionValue!.Name}>";
            case SgKind.Object: {
                var obj = ObjectValue!;
                if (depth > 8) return obj.Class.Name + "{...}";
                var sb = new StringBuilder(obj.Class.Name);
                sb.Append('{');
                for (int i = 0; i < obj.Class.Fields.Count; i++) {
                    if (i > 0) sb.Append(", ");
                    sb.Append(obj.Class.Fields[i].Name).Append(": ").Append(obj.Fields[i].Display(depth + 1));
                }
                sb.Append('}');
                return sb.ToString();
            }
            case SgKind.List: {
                if (depth > 8) return "[...]";
                var items = ListValue!;
                var sb = new StringBuilder("[");
                for (int i = 0; i < items.Count; i++) {
                    if (i > 0) sb.Append(", ");
                    sb.Append(items[i].Display(depth + 1));
                }
                sb.Append(']');
                return sb.ToString();
            }
            case SgKind.Map: {
                if (depth > 8) return "{...}";
                var map = MapValue!;
                var sb = new StringBuilder("{");
                bool first = true;
                foreach (var key in SortedKeys(map)) {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(key.ToValue().Display(depth + 1)).Append(": ").Append(map[key].Display(depth + 1));
                }
                sb.Append('}');
                return sb.ToString();
            }
            case SgKind.Tuple: {
                if (depth > 8) return "(...)";
                var items = TupleItems!;
                var sb = new StringBuilder("(");
                for (int i = 0; i < items.Length; i++) {
                    if (i > 0) sb.Append(", ");
                    sb.Append(items[i].Display(depth + 1));
                }
                sb.Append(')');
                return sb.ToString();
            }
            default: return "<unknown>";
        }
    }

    /// <summary>Keys in a deterministic order (int64 ascending, then bool, then string by ordinal).</summary>
    public static List<SgMapKey> SortedKeys(Dictionary<SgMapKey, SgValue> map) {
        var keys = new List<SgMapKey>(map.Keys);
        keys.Sort();
        return keys;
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

/// <summary>
/// <c>panic(value)</c>: the program's own way of stopping. Different from a runtime error - it is
/// not a bug in the program or in the compiler, it is the program saying so - which is why it has
/// its own message ("panic:") and its own exit code (2).
/// </summary>
public sealed class SgPanic : Exception {
    public SourcePos Pos { get; }

    /// <summary>The frames that were running when the panic was raised, innermost first.</summary>
    public List<(string Name, SourcePos Position)> Trace { get; }

    public SgPanic(SourcePos pos, string message, List<(string Name, SourcePos Position)> trace) : base(message) {
        Pos = pos;
        Trace = trace;
    }
}
