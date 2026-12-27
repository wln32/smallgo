using System.Text;
using Knot.Lisp;

namespace Knot.Comptime;

/// <summary>
/// A type name as data. Lisp sees a type parameter as a string - "List[int64]" - which is a name,
/// not a shape: a constraint written against a string can only compare the whole thing, never look
/// inside it. Parsing the name into (head, args) is what lets a constraint say "the element of this
/// list is numeric" instead of "this name is exactly 'List[int64]'":
///
///     (type-of "List[int64]")     ->  ("List" ("int64"))
///     (type-head ...)             ->  "List"
///     (type-args ...)             ->  (("int64"))
///     (type-string ...)           ->  "List[int64]"
///
/// The grammar is the one KnType.Display prints: a head, then an optional [arg, arg] for the four
/// built-in containers and for an instantiated generic class, and func(params) return for a
/// function type. Anything it cannot see inside - a plain class, a trait, a scalar - comes back as
/// a head with no arguments, which is exactly what it is.
/// </summary>
public sealed class TypeSyntax {
    public string Head { get; }
    public IReadOnlyList<TypeSyntax> Args { get; }

    public TypeSyntax(string head, IReadOnlyList<TypeSyntax> args) {
        Head = head;
        Args = args;
    }

    public static TypeSyntax Parse(string text) {
        int i = 0;
        var parsed = ParseType(text, ref i);
        return parsed;
    }

    private static TypeSyntax ParseType(string s, ref int i) {
        while (i < s.Length && s[i] == ' ') i++;
        int start = i;

        // 'func(int64, string) bool': the parameters are the arguments, the result is the last one
        if (i + 4 < s.Length && string.CompareOrdinal(s, i, "func", 0, 4) == 0 && s[i + 4] == '(') {
            i += 5;
            var parameters = new List<TypeSyntax>();
            while (i < s.Length && s[i] != ')') {
                parameters.Add(ParseType(s, ref i));
                while (i < s.Length && s[i] == ' ') i++;
                if (i < s.Length && s[i] == ',') i++;
            }
            if (i < s.Length && s[i] == ')') i++;
            while (i < s.Length && s[i] == ' ') i++;
            if (i < s.Length) parameters.Add(ParseType(s, ref i));
            return new TypeSyntax("func", parameters);
        }

        while (i < s.Length && s[i] != '[' && s[i] != ']' && s[i] != ',' && s[i] != ')' && s[i] != '(') i++;
        string head = s.Substring(start, i - start).Trim();
        var args = new List<TypeSyntax>();
        if (i < s.Length && s[i] == '[') {
            i++;
            while (i < s.Length && s[i] != ']') {
                args.Add(ParseType(s, ref i));
                while (i < s.Length && s[i] == ' ') i++;
                if (i < s.Length && s[i] == ',') i++;
            }
            if (i < s.Length && s[i] == ']') i++;
        }
        return new TypeSyntax(head, args);
    }

    /// <summary>The name this shape prints as: the inverse of Parse.</summary>
    public override string ToString() {
        if (Head == "func") {
            var parameters = Args.Count > 0 ? Args.Take(Args.Count - 1) : Args;
            string printed = "func(" + string.Join(", ", parameters.Select(a => a.ToString())) + ")";
            if (Args.Count > 0) {
                string result = Args[^1].ToString();
                if (result != "void") printed += " " + result;
            }
            return printed;
        }
        if (Args.Count == 0) return Head;
        return Head + "[" + string.Join(", ", Args.Select(a => a.ToString())) + "]";
    }

    /// <summary>
    /// Same shape, ignoring how it was written: (same-type? "List[ int64 ]" "List[int64]") is
    /// true. Parsing already trims, so this is head-and-args equality - and it is what
    /// '(same-type? a b)' answers, where plain string comparison would depend on spacing.
    /// </summary>
    public bool SameAs(TypeSyntax other) {
        if (Head != other.Head) return false;
        if (Args.Count != other.Args.Count) return false;
        for (int i = 0; i < Args.Count; i++) {
            if (!Args[i].SameAs(other.Args[i])) return false;
        }
        return true;
    }

    public LVal ToLisp() => LValOps.List(new[] { (LVal)new LString(Head) }
        .Concat(Args.Select(a => a.ToLisp())));

    /// <summary>Reads the lisp shape back: ("List" ("int64")) is List[int64].</summary>
    public static TypeSyntax? FromLisp(LVal value) {
        // a bare string is a name with no arguments
        if (value is LString plain) return new TypeSyntax(plain.Value, Array.Empty<TypeSyntax>());
        if (!LValOps.TryToArray(value, out LVal[] parts) || parts.Length == 0) return null;
        if (parts[0] is LString head) {
            var args = new List<TypeSyntax>();
            for (int i = 1; i < parts.Length; i++) {
                var arg = FromLisp(parts[i]);
                if (arg == null) return null;
                args.Add(arg);
            }
            return new TypeSyntax(head.Value, args);
        }
        return null;
    }
}
