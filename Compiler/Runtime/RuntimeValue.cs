using System.Globalization;
using System.Text;
using Knot.Diagnostics;
using Knot.Semantics;

namespace Knot.Runtime;

public enum KnKind {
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
public readonly struct KnMapKey : IEquatable<KnMapKey>, IComparable<KnMapKey> {
    public readonly KnKind Kind;
    public readonly long IntValue;
    public readonly bool BoolValue;
    public readonly string StringValue;

    private KnMapKey(KnKind kind, long i, bool b, string s) {
        Kind = kind;
        IntValue = i;
        BoolValue = b;
        StringValue = s;
    }

    public static KnMapKey Of(KnValue value, SourcePos pos) {
        switch (value.Kind) {
            case KnKind.Int: return new KnMapKey(KnKind.Int, value.IntValue, false, "");
            case KnKind.Bool: return new KnMapKey(KnKind.Bool, 0, value.BoolValue, "");
            case KnKind.String: return new KnMapKey(KnKind.String, 0, false, value.StringValue!);
            default:
                throw new KnRuntimeError(pos, $"map keys must be int64, string or bool, got {TypeWords.Describe(value.Kind)}");
        }
    }

    public bool Equals(KnMapKey other) =>
        Kind == other.Kind && IntValue == other.IntValue && BoolValue == other.BoolValue && StringValue == other.StringValue;

    public override bool Equals(object? obj) => obj is KnMapKey other && Equals(other);

    public override int GetHashCode() => Kind switch {
        KnKind.Int => IntValue.GetHashCode(),
        KnKind.Bool => BoolValue.GetHashCode(),
        _ => StringValue.GetHashCode(StringComparison.Ordinal),
    };

    public int CompareTo(KnMapKey other) {
        if (Kind != other.Kind) return ((int)Kind).CompareTo((int)other.Kind);
        switch (Kind) {
            case KnKind.Int: return IntValue.CompareTo(other.IntValue);
            case KnKind.Bool: return BoolValue.CompareTo(other.BoolValue);
            default: return string.CompareOrdinal(StringValue, other.StringValue);
        }
    }

    public KnValue ToValue() => Kind switch {
        KnKind.Int => KnValue.Int(IntValue),
        KnKind.Bool => KnValue.Bool(BoolValue),
        _ => KnValue.String(StringValue),
    };
}

internal static class TypeWords {
    public static string Describe(KnKind kind) => kind switch {
        KnKind.Int => "int64",
        KnKind.Float => "float64",
        KnKind.Bool => "bool",
        KnKind.String => "string",
        KnKind.Nil => "nil",
        KnKind.Object => "a class value",
        KnKind.List => "a List",
        KnKind.Map => "a Map",
        _ => "a value",
    };
}

/// <summary>A class instance. Every variable of a class type holds a reference to one of these.</summary>
public sealed class KnObject {
    public ClassInfo Class { get; }
    public KnValue[] Fields { get; }

    public KnObject(ClassInfo cls, KnValue[] fields) {
        Class = cls;
        Fields = fields;
    }
}

/// <summary>A runtime value of Knot v1. Reference semantics for class instances, lists and maps.</summary>
public sealed class KnValue {
    public readonly KnKind Kind;
    public readonly long IntValue;
    public readonly double FloatValue;
    public readonly bool BoolValue;
    public readonly string? StringValue;
    public readonly KnObject? ObjectValue;
    public readonly List<KnValue>? ListValue;
    public readonly Dictionary<KnMapKey, KnValue>? MapValue;

    /// <summary>Elements of a tuple value (immutable: a tuple is a value).</summary>
    public readonly KnValue[]? TupleItems;

    /// <summary>The function a function value names, and its printed name.</summary>
    public readonly Knot.Semantics.FuncInfo? FunctionValue;

    /// <summary>
    /// The captured environment of a closure (an interpreter Env: kept as object so the value model
    /// does not have to know about it). Capture is by reference - the closure shares the cells.
    /// </summary>
    public readonly object? ClosureEnv;

    private KnValue(KnKind kind, long i, double f, bool b, string? s, KnObject? o,
        List<KnValue>? list = null, Dictionary<KnMapKey, KnValue>? map = null, KnValue[]? tuple = null,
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

    public static readonly KnValue Nil = new(KnKind.Nil, 0, 0, false, null, null);
    public static readonly KnValue True = new(KnKind.Bool, 0, 0, true, null, null);
    public static readonly KnValue False = new(KnKind.Bool, 0, 0, false, null, null);

    public static KnValue Int(long value) => new(KnKind.Int, value, 0, false, null, null);

    public static KnValue Float(double value) => new(KnKind.Float, 0, value, false, null, null);

    public static KnValue Bool(bool value) => value ? True : False;

    public static KnValue String(string value) => new(KnKind.String, 0, 0, false, value, null);

    public static KnValue Object(KnObject obj) => new(KnKind.Object, 0, 0, false, null, obj);

    public static KnValue List(List<KnValue> items) => new(KnKind.List, 0, 0, false, null, null, list: items);

    public static KnValue Map(Dictionary<KnMapKey, KnValue> entries) =>
        new(KnKind.Map, 0, 0, false, null, null, map: entries);

    public static KnValue Tuple(KnValue[] items) =>
        new(KnKind.Tuple, 0, 0, false, null, null, tuple: items);

    public static KnValue Function(Knot.Semantics.FuncInfo function) =>
        new(KnKind.Function, 0, 0, false, null, null, function: function);

    public static KnValue Closure(Knot.Semantics.FuncInfo function, object env) =>
        new(KnKind.Closure, 0, 0, false, null, null, function: function, closureEnv: env);

    public static KnValue Zero(KnType type) {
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
            case KnKind.Int: return IntValue.ToString(CultureInfo.InvariantCulture);
            case KnKind.Float: return FloatValue.ToString("R", CultureInfo.InvariantCulture);
            case KnKind.Bool: return BoolValue ? "true" : "false";
            case KnKind.String: return StringValue ?? "";
            case KnKind.Nil: return "nil";
            case KnKind.Function:
            case KnKind.Closure: return $"<func {FunctionValue!.Name}>";
            case KnKind.Object: {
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
            case KnKind.List: {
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
            case KnKind.Map: {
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
            case KnKind.Tuple: {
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
    public static List<KnMapKey> SortedKeys(Dictionary<KnMapKey, KnValue> map) {
        var keys = new List<KnMapKey>(map.Keys);
        keys.Sort();
        return keys;
    }

    public override string ToString() => Display();
}

/// <summary>A runtime error, carrying the source position where it happened.</summary>
public sealed class KnRuntimeError : Exception {
    public SourcePos Pos { get; }

    public KnRuntimeError(SourcePos pos, string message) : base(message) {
        Pos = pos;
    }
}

/// <summary>
/// <c>panic(value)</c>: the program's own way of stopping. Different from a runtime error - it is
/// not a bug in the program or in the compiler, it is the program saying so - which is why it has
/// its own message ("panic:") and its own exit code (2).
/// </summary>
public sealed class KnPanic : Exception {
    public SourcePos Pos { get; }

    /// <summary>The frames that were running when the panic was raised, innermost first.</summary>
    public List<(string Name, SourcePos Position)> Trace { get; }

    public KnPanic(SourcePos pos, string message, List<(string Name, SourcePos Position)> trace) : base(message) {
        Pos = pos;
        Trace = trace;
    }
}
