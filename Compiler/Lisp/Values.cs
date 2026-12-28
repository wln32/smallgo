using System.Globalization;
using System.Text;

namespace Knot.Lisp;

/// <summary>Raised for any compile-time lisp error; the driver turns it into a Knot diagnostic.</summary>
public sealed class LispException : Exception {
    public LispException(string message) : base(message) { }
}

public abstract class LVal {
    public abstract string Print(bool write = false);

    public override string ToString() => Print(true);
}

public sealed class LNil : LVal {
    public static readonly LNil Instance = new();

    private LNil() { }

    public override string Print(bool write = false) => "()";
}

public sealed class LBool : LVal {
    public static readonly LBool True = new(true);
    public static readonly LBool False = new(false);

    public readonly bool Value;

    private LBool(bool value) {
        Value = value;
    }

    public static LBool Of(bool b) => b ? True : False;

    public override string Print(bool write = false) => Value ? "#t" : "#f";
}

public sealed class LInt : LVal {
    public readonly long Value;

    public LInt(long value) {
        Value = value;
    }

    public override string Print(bool write = false) => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed class LFloat : LVal {
    public readonly double Value;

    public LFloat(double value) {
        Value = value;
    }

    public override string Print(bool write = false) => Value.ToString("R", CultureInfo.InvariantCulture);
}

public sealed class LString : LVal {
    public readonly string Value;

    public LString(string value) {
        Value = value;
    }

    public override string Print(bool write = false) {
        if (!write) return Value;
        var sb = new StringBuilder("\"");
        foreach (char c in Value) {
            switch (c) {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}

public sealed class LSym : LVal {
    public readonly string Name;

    public LSym(string name) {
        Name = name;
    }

    public override string Print(bool write = false) => Name;
}

public sealed class LPair : LVal {
    public readonly LVal Car;
    public readonly LVal Cdr;

    public LPair(LVal car, LVal cdr) {
        Car = car;
        Cdr = cdr;
    }

    public override string Print(bool write = false) {
        var sb = new StringBuilder("(");
        LVal cur = this;
        bool first = true;
        while (true) {
            if (cur is LPair p) {
                if (!first) sb.Append(' ');
                sb.Append(p.Car.Print(write));
                first = false;
                cur = p.Cdr;
                continue;
            }
            if (cur is LNil) break;
            sb.Append(" . ").Append(cur.Print(write));
            break;
        }
        sb.Append(')');
        return sb.ToString();
    }
}

/// <summary>
/// A vector: an array of values that is not a cons chain. 'list' still builds pairs, so
/// 'car'/'cdr'/quasiquote keep meaning what they meant; this is what a '[1 2 3]' literal and a
/// host answer produce. Every sequence builtin accepts it, because they all reach the items
/// through <see cref="LValOps.TryToArray"/>.
/// </summary>
public sealed class LList : LVal {
    public readonly LVal[] Items;

    public LList(LVal[] items) {
        Items = items;
    }

    public int Count => Items.Length;

    public override string Print(bool write = false) =>
        "[" + string.Join(" ", Items.Select(i => i.Print(write))) + "]";
}

/// <summary>
/// An association table: keys are compared the way 'equal?' compares them, and the order pairs
/// were written in is kept, so printing is stable. It does not change once built - '(map-set m k
/// v)' answers a new map - which is what lets a map be a key of another map.
/// </summary>
public sealed class LMap : LVal {
    private readonly LVal[] _keys;
    private readonly Dictionary<LVal, LVal> _byKey;

    public LMap(IEnumerable<(LVal Key, LVal Value)> pairs) {
        var keys = new List<LVal>();
        _byKey = new Dictionary<LVal, LVal>(LValKeyComparer.Instance);
        foreach (var (key, value) in pairs) {
            if (!_byKey.ContainsKey(key)) keys.Add(key);
            _byKey[key] = value;
        }
        _keys = keys.ToArray();
    }

    public int Count => _keys.Length;
    public IReadOnlyList<LVal> Keys => _keys;

    public bool TryGet(LVal key, out LVal value) => _byKey.TryGetValue(key, out value!);
    public bool ContainsKey(LVal key) => _byKey.ContainsKey(key);
    public LVal ValueOf(LVal key) => _byKey[key];

    public IEnumerable<(LVal Key, LVal Value)> Pairs => _keys.Select(k => (k, _byKey[k]));

    public override string Print(bool write = false) =>
        "{" + string.Join(" ", _keys.Select(k => k.Print(write) + " " + _byKey[k].Print(write))) + "}";
}

/// <summary>
/// How a map finds its keys: by value, the same way 'equal?' compares - so '{"a" 1}' and a second
/// '{"a" 1}' are one key, and 2 and 2.0 are as equal as they are to '='.
/// </summary>
public sealed class LValKeyComparer : IEqualityComparer<LVal> {
    public static readonly LValKeyComparer Instance = new();

    public bool Equals(LVal? x, LVal? y) => LValOps.Equal(x!, y!);

    public int GetHashCode(LVal value) => LValOps.Hash(value);
}

public sealed class LClosure : LVal {
    public readonly LSym[] Params;
    public readonly LSym? RestParam;
    public readonly LVal[] Body;
    public readonly LispEnv Env;
    public readonly string Name;

    public LClosure(LSym[] parameters, LSym? restParam, LVal[] body, LispEnv env, string name) {
        Params = parameters;
        RestParam = restParam;
        Body = body;
        Env = env;
        Name = name;
    }

    public override string Print(bool write = false) => $"#<procedure {Name}>";
}

public delegate LVal LispBuiltinFn(LispEvaluator ev, LVal[] args);

public sealed class LBuiltin : LVal {
    public readonly string Name;
    public readonly LispBuiltinFn Fn;
    public readonly int MinArgs;
    public readonly int MaxArgs; // -1 = variadic

    public LBuiltin(string name, int minArgs, int maxArgs, LispBuiltinFn fn) {
        Name = name;
        MinArgs = minArgs;
        MaxArgs = maxArgs;
        Fn = fn;
    }

    public override string Print(bool write = false) => $"#<builtin {Name}>";
}

public static class LValOps {
    public static LVal List(params LVal[] items) => List((IEnumerable<LVal>)items);

    public static LVal List(IEnumerable<LVal> items) {
        var arr = items as LVal[] ?? items.ToArray();
        LVal result = LNil.Instance;
        for (int i = arr.Length - 1; i >= 0; i--) result = new LPair(arr[i], result);
        return result;
    }

    public static LVal ListFrom(string[] items) =>
        List(items.Select(s => (LVal)new LString(s)));

    /// <summary>
    /// A sequence of the same kind as the one it was made from: a vector stays a vector, a list
    /// stays a list. 'reverse', 'sort', 'take', 'filter' and the rest answer with this, so the
    /// shape of the answer is the shape of the question.
    /// </summary>
    public static LVal Like(LVal from, IEnumerable<LVal> items) =>
        from is LList ? new LList(items.ToArray()) : List(items);

    /// <summary>
    /// Converts a sequence to an array: a proper list (a chain of pairs ending in nil) or a
    /// vector. Everything that walks a sequence goes through here, so both kinds are accepted
    /// wherever a list is.
    /// </summary>
    public static bool TryToArray(LVal v, out LVal[] items) {
        if (v is LList vector) {
            items = vector.Items;
            return true;
        }
        var list = new List<LVal>();
        LVal cur = v;
        while (true) {
            if (cur is LNil) {
                items = list.ToArray();
                return true;
            }
            if (cur is LPair p) {
                list.Add(p.Car);
                cur = p.Cdr;
                continue;
            }
            items = Array.Empty<LVal>();
            return false;
        }
    }

    /// <summary>'list?': a chain of pairs, not a vector - '(vector? x)' is the other question.</summary>
    public static bool IsProperList(LVal v) => v is LNil || v is LPair;

    /// <summary>
    /// A hash that agrees with <see cref="Equal"/>: values that compare equal hash alike, which is
    /// what a map key needs. Numbers hash as doubles so that 2 and 2.0 land in the same bucket.
    /// </summary>
    public static int Hash(LVal v) {
        switch (v) {
            case LNil: return 0;
            case LBool b: return b.Value ? 1 : 2;
            case LInt i: return ((double)i.Value).GetHashCode();
            case LFloat f: return ((double)f.Value).GetHashCode();
            case LString s: return s.Value.GetHashCode(StringComparison.Ordinal);
            case LSym m: return m.Name.GetHashCode(StringComparison.Ordinal) * 31 + 7;
            case LPair p: return Hash(p.Car) * 31 + Hash(p.Cdr);
            case LList l: {
                int h = 17;
                foreach (var item in l.Items) h = h * 31 + Hash(item);
                return h;
            }
            case LMap m2: {
                int h = 29;
                foreach (var (key, value) in m2.Pairs) h ^= Hash(key) * 31 + Hash(value);
                return h;
            }
            default: return 3;
        }
    }

    /// <summary>Scheme truthiness: only #f is false.</summary>
    public static bool IsTruthy(LVal v) => !ReferenceEquals(v, LBool.False);

    public static bool IsNumber(LVal v) => v is LInt || v is LFloat;

    public static double ToDouble(LVal v) {
        switch (v) {
            case LInt i: return i.Value;
            case LFloat f: return f.Value;
            default: throw new LispException($"expected a number, got {v.Print(true)}");
        }
    }

    public static long ToLong(LVal v) {
        switch (v) {
            case LInt i: return i.Value;
            case LFloat f: return (long)f.Value;
            default: throw new LispException($"expected an integer, got {v.Print(true)}");
        }
    }

    public static bool Equal(LVal a, LVal b) {
        if (ReferenceEquals(a, b)) return true;
        switch (a) {
            case LNil: return b is LNil;
            case LBool ba: return b is LBool bb && ba.Value == bb.Value;
            case LInt ia:
                if (b is LInt ib) return ia.Value == ib.Value;
                if (b is LFloat fb) return ia.Value == fb.Value;
                return false;
            case LFloat fa:
                if (b is LFloat fb2) return fa.Value == fb2.Value;
                if (b is LInt ib2) return fa.Value == ib2.Value;
                return false;
            case LString sa: return b is LString sb && sa.Value == sb.Value;
            case LSym ma: return b is LSym mb && ma.Name == mb.Name;
            case LPair pa:
                if (b is not LPair pb) return false;
                return Equal(pa.Car, pb.Car) && Equal(pa.Cdr, pb.Cdr);
            case LList la:
                if (b is not LList otherList || la.Count != otherList.Count) return false;
                for (int i = 0; i < la.Count; i++) {
                    if (!Equal(la.Items[i], otherList.Items[i])) return false;
                }
                return true;
            case LMap ma:
                if (b is not LMap otherMap || ma.Count != otherMap.Count) return false;
                foreach (var (key, value) in ma.Pairs) {
                    if (!otherMap.TryGet(key, out var other) || !Equal(value, other)) return false;
                }
                return true;
            default: return false;
        }
    }
}
