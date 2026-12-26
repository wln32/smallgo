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

/// <summary>
/// A runtime value of Knot v1. Reference semantics for class instances, lists and maps.
///
/// It is a reference type on purpose. A struct of the same shape was tried and measured: every
/// value it held had to be copied - on return, on assignment, into a list, into an argument array -
/// and copying 24 bytes cost more than the allocation it saved. What was worth doing is the other
/// half: the object went from 96 bytes to 40, because the seven reference fields became one and
/// the number fields became one.
///
///   Kind (4) + Number (8) + Reference (8), padded to 24 bytes of fields
///   + 16 bytes of object header = 40 bytes per value.
///
/// The number slot holds an int64, an int32 (already wrapped to 32 bits), a bool (0 or 1) and the
/// bits of a float64 - never two of them at once, and the kind says which. Reading a float out of
/// it is a reinterpretation, not a conversion: BitConverter.Int64BitsToDouble is the C# spelling
/// of Go's math.Float64frombits, and the JIT compiles it to a move.
///
/// The reference slot holds, by kind:
///
///   String    string
///   Object    KnObject - a class instance
///   List      List&lt;KnValue&gt;
///   Map       Dictionary&lt;KnMapKey, KnValue&gt;
///   Tuple     KnValue[]
///   Function  Knot.Semantics.FuncInfo
///   Closure   KnClosure - the function and the environment it captured, which travel together
///   Int, Float, Bool, Nil   nothing (null)
///
/// There is deliberately no common base class for those seven: five of them are types that exist
/// for their own reasons - a string, a list, a dictionary, an array, a FuncInfo - and giving them
/// a Knot base would mean wrapping each in a box of its own, which is an allocation plus an
/// indirection everywhere the interpreter walks a list or a map. Reading the slot as the kind
/// says is one type test, and only the kinds that carry a reference ever do it.
/// </summary>
public sealed class KnValue {
    private readonly KnKind _kind;
    private readonly ulong _number;
    private readonly object? _reference;

    private KnValue(KnKind kind, ulong number, object? reference) {
        _kind = kind;
        _number = number;
        _reference = reference;
    }

    public KnKind Kind => _kind;

    /// <summary>The int64 of an int value.</summary>
    public long IntValue => unchecked((long)_number);

    /// <summary>The float64 of a float value: the same eight bytes, read as a double.</summary>
    public double FloatValue => BitConverter.Int64BitsToDouble(unchecked((long)_number));

    /// <summary>The bool of a bool value: 1 or 0, in the number slot.</summary>
    public bool BoolValue => _number != 0;

    public string? StringValue => _reference as string;
    public KnObject? ObjectValue => _reference as KnObject;
    public List<KnValue>? ListValue => _reference as List<KnValue>;
    public Dictionary<KnMapKey, KnValue>? MapValue => _reference as Dictionary<KnMapKey, KnValue>;

    /// <summary>Elements of a tuple value (immutable: a tuple is a value).</summary>
    public KnValue[]? TupleItems => _reference as KnValue[];

    /// <summary>The function a function value names - or, for a closure, the one it runs.</summary>
    public Knot.Semantics.FuncInfo? FunctionValue =>
        _reference as Knot.Semantics.FuncInfo ?? (_reference as KnClosure)?.Function;

    /// <summary>
    /// The captured environment of a closure (an interpreter Env: kept as object so the value model
    /// does not have to know about it). Capture is by reference - the closure shares the cells.
    /// </summary>
    public object? ClosureEnv => (_reference as KnClosure)?.Environment;

    /// <summary>
    /// A closure's two halves in one reference - the function it runs and the environment it
    /// captured. They always travel together, and the value has one reference slot to hold them.
    /// </summary>
    private sealed class KnClosure {
        public readonly Knot.Semantics.FuncInfo Function;
        public readonly object Environment;

        public KnClosure(Knot.Semantics.FuncInfo function, object environment) {
            Function = function;
            Environment = environment;
        }
    }

    public static readonly KnValue Nil = new(KnKind.Nil, 0, null);
    public static readonly KnValue True = new(KnKind.Bool, 1, null);
    public static readonly KnValue False = new(KnKind.Bool, 0, null);

    /// <summary>
    /// The integers a program is most likely to hold at once - a loop counter, a length, an index -
    /// are shared instead of allocated. Only the numbers themselves are shared: a value is
    /// immutable, and nothing in this interpreter compares two values by reference (the language's
    /// == goes through AreEqual, which compares the kind and the fields), so a shared instance is
    /// indistinguishable from a fresh one.
    /// </summary>
    private static readonly KnValue[] SmallInts = CreateSmallInts();

    private static KnValue[] CreateSmallInts() {
        var values = new KnValue[256];
        for (int i = 0; i < values.Length; i++) values[i] = new KnValue(KnKind.Int, (ulong)i, null);
        return values;
    }

    public static KnValue Int(long value) =>
        (ulong)value < (ulong)SmallInts.Length
            ? SmallInts[value]
            : new KnValue(KnKind.Int, unchecked((ulong)value), null);

    public static KnValue Float(double value) =>
        new(KnKind.Float, unchecked((ulong)BitConverter.DoubleToInt64Bits(value)), null);

    public static KnValue Bool(bool value) => value ? True : False;

    public static KnValue String(string value) => new(KnKind.String, 0, value);

    public static KnValue Object(KnObject obj) => new(KnKind.Object, 0, obj);

    public static KnValue List(List<KnValue> items) => new(KnKind.List, 0, items);

    public static KnValue Map(Dictionary<KnMapKey, KnValue> entries) => new(KnKind.Map, 0, entries);

    public static KnValue Tuple(KnValue[] items) => new(KnKind.Tuple, 0, items);

    public static KnValue Function(Knot.Semantics.FuncInfo function) => new(KnKind.Function, 0, function);

    public static KnValue Closure(Knot.Semantics.FuncInfo function, object env) =>
        new(KnKind.Closure, 0, new KnClosure(function, env));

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
        switch (_kind) {
            case KnKind.Int: return IntValue.ToString(CultureInfo.InvariantCulture);
            case KnKind.Float: return FloatValue.ToString("R", CultureInfo.InvariantCulture);
            case KnKind.Bool: return _number != 0 ? "true" : "false";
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
