using System.Globalization;
using System.Text;

namespace SmallGo.Lisp;

/// <summary>Raised for any compile-time lisp error; the driver turns it into a SmallGo diagnostic.</summary>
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

    /// <summary>Converts a proper list to an array. Returns false for improper lists.</summary>
    public static bool TryToArray(LVal v, out LVal[] items) {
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

    public static bool IsProperList(LVal v) => TryToArray(v, out _);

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
            default: return false;
        }
    }
}
