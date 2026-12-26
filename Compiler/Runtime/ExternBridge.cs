using Knot.Diagnostics;

namespace Knot.Runtime;

/// <summary>
/// The C functions the interpreter can answer for itself.
///
/// An <c>extern func</c> is a promise that C provides a function; the interpreter has no C, so it
/// used to refuse to run any program that declared one. The few functions the standard library
/// needs are few enough to answer in C# instead: the same name, the same meaning, and the driver
/// lets a program run when every extern it declares is on this list. An extern of the program's
/// own is not, and still gets the old refusal - it is a C function only the C compiler can call.
///
/// The pair here is what <c>std/time</c> is built on. The C++ runtime defines the same two in
/// knot_rt.hpp with &lt;chrono&gt; and &lt;thread&gt;, so a native build and an interpreted run agree
/// about what the clock says.
/// </summary>
internal static class ExternBridge {
    private delegate KnValue Implementation(KnValue[] args, SourcePos pos);

    private static readonly Dictionary<string, Implementation> Known = new(StringComparer.Ordinal) {
        ["kn_time_now_ms"] = (_, _) => KnValue.Int(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        ["kn_time_sleep_ms"] = (args, pos) => {
            long ms = Integer(args, 0, "kn_time_sleep_ms", pos);
            // a negative wait is no wait at all, exactly as the C++ side does it
            if (ms > 0) Thread.Sleep((int)Math.Min(ms, int.MaxValue));
            return KnValue.Nil;
        },
    };

    /// <summary>True when the interpreter knows this extern function by name.</summary>
    public static bool IsBridged(string symbol) => Known.ContainsKey(symbol);

    /// <summary>Calls it. The caller has checked <see cref="IsBridged"/>.</summary>
    public static KnValue Invoke(string symbol, KnValue[] args, SourcePos pos) {
        if (!Known.TryGetValue(symbol, out var implementation)) {
            throw new KnRuntimeError(pos,
                $"internal error: '{symbol}' is an extern function the interpreter cannot call");
        }
        return implementation(args, pos);
    }

    private static long Integer(KnValue[] args, int index, string symbol, SourcePos pos) {
        if (index >= args.Length || args[index].Kind != KnKind.Int) {
            throw new KnRuntimeError(pos, $"internal error: '{symbol}' was passed a non-integer");
        }
        return args[index].IntValue;
    }
}
