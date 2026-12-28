using System.Globalization;
using System.Text;

namespace Knot.Lisp;

/// <summary>Builtin procedures installed into the comptime lisp global environment.</summary>
public static class Builtins {
    public static void Install(LispEvaluator ev) {
        var g = ev.Global;

        // ---- arithmetic
        Add(g, "+", 0, -1, (e, a) => {
            if (a.Length == 0) return new LInt(0);
            if (a.Any(x => x is LFloat)) return new LFloat(a.Sum(LValOps.ToDouble));
            long sum = 0;
            foreach (var x in a) sum = unchecked(sum + RequireInt(x, "+"));
            return new LInt(sum);
        });
        Add(g, "-", 1, -1, (e, a) => {
            if (a.Length == 1) {
                return a[0] is LFloat f ? new LFloat(-f.Value) : new LInt(unchecked(-RequireInt(a[0], "-")));
            }
            if (a.Any(x => x is LFloat)) {
                double acc = LValOps.ToDouble(a[0]);
                for (int i = 1; i < a.Length; i++) acc -= LValOps.ToDouble(a[i]);
                return new LFloat(acc);
            }
            long value = RequireInt(a[0], "-");
            for (int i = 1; i < a.Length; i++) value = unchecked(value - RequireInt(a[i], "-"));
            return new LInt(value);
        });
        Add(g, "*", 0, -1, (e, a) => {
            if (a.Length == 0) return new LInt(1);
            if (a.Any(x => x is LFloat)) return new LFloat(a.Aggregate(1.0, (acc, x) => acc * LValOps.ToDouble(x)));
            long product = 1;
            foreach (var x in a) product = unchecked(product * RequireInt(x, "*"));
            return new LInt(product);
        });
        Add(g, "/", 1, -1, (e, a) => {
            bool isFloat = a.Any(x => x is LFloat);
            if (isFloat) {
                double acc = LValOps.ToDouble(a[0]);
                for (int i = 1; i < a.Length; i++) acc /= LValOps.ToDouble(a[i]);
                return new LFloat(acc);
            }
            if (a.Length == 1) {
                long d0 = RequireInt(a[0], "/");
                if (d0 == 0) throw new LispException("division by zero");
                return new LInt(1 / d0);
            }
            long value = RequireInt(a[0], "/");
            for (int i = 1; i < a.Length; i++) {
                long d = RequireInt(a[i], "/");
                if (d == 0) throw new LispException("division by zero");
                value /= d;
            }
            return new LInt(value);
        });
        Add(g, "quotient", 2, 2, (e, a) => {
            long d = RequireInt(a[1], "quotient");
            if (d == 0) throw new LispException("division by zero");
            return new LInt(RequireInt(a[0], "quotient") / d);
        });
        Add(g, "remainder", 2, 2, (e, a) => {
            long d = RequireInt(a[1], "remainder");
            if (d == 0) throw new LispException("division by zero");
            return new LInt(RequireInt(a[0], "remainder") % d);
        });
        Add(g, "modulo", 2, 2, (e, a) => {
            long d = RequireInt(a[1], "modulo");
            if (d == 0) throw new LispException("division by zero");
            long r = RequireInt(a[0], "modulo") % d;
            if (r != 0 && ((r < 0) != (d < 0))) r += d;
            return new LInt(r);
        });
        Add(g, "%", 2, 2, (e, a) => (LVal)new LInt(RequireInt(a[0], "%") % RequireInt(a[1], "%")));
        Add(g, "abs", 1, 1, (e, a) => a[0] is LFloat f ? new LFloat(Math.Abs(f.Value)) : new LInt(Math.Abs(RequireInt(a[0], "abs"))));
        Add(g, "min", 1, -1, (e, a) => a.Any(x => x is LFloat)
            ? new LFloat(a.Min(LValOps.ToDouble))
            : new LInt(a.Min(x => RequireInt(x, "min"))));
        Add(g, "max", 1, -1, (e, a) => a.Any(x => x is LFloat)
            ? new LFloat(a.Max(LValOps.ToDouble))
            : new LInt(a.Max(x => RequireInt(x, "max"))));
        Add(g, "floor", 1, 1, (e, a) => new LInt((long)Math.Floor(LValOps.ToDouble(a[0]))));
        Add(g, "ceiling", 1, 1, (e, a) => new LInt((long)Math.Ceiling(LValOps.ToDouble(a[0]))));
        Add(g, "truncate", 1, 1, (e, a) => new LInt((long)Math.Truncate(LValOps.ToDouble(a[0]))));
        Add(g, "round", 1, 1, (e, a) => new LInt((long)Math.Round(LValOps.ToDouble(a[0]))));
        Add(g, "expt", 2, 2, (e, a) => new LFloat(Math.Pow(LValOps.ToDouble(a[0]), LValOps.ToDouble(a[1]))));

        // ---- comparison
        // '=' is general equality (numbers, strings, symbols, booleans, lists), not just numeric
        Add(g, "=", 1, -1, (e, a) => LBool.Of(ChainCompare(a, (x, y) => LValOps.Equal(x, y))));
        Add(g, "!=", 2, 2, (e, a) => LBool.Of(!LValOps.Equal(a[0], a[1])));
        Add(g, "<", 1, -1, (e, a) => LBool.Of(ChainCompare(a, (x, y) => NumericCompare(x, y) < 0)));
        Add(g, "<=", 1, -1, (e, a) => LBool.Of(ChainCompare(a, (x, y) => NumericCompare(x, y) <= 0)));
        Add(g, ">", 1, -1, (e, a) => LBool.Of(ChainCompare(a, (x, y) => NumericCompare(x, y) > 0)));
        Add(g, ">=", 1, -1, (e, a) => LBool.Of(ChainCompare(a, (x, y) => NumericCompare(x, y) >= 0)));
        Add(g, "eq?", 2, 2, (e, a) => LBool.Of(LValOps.Equal(a[0], a[1])));
        Add(g, "eqv?", 2, 2, (e, a) => LBool.Of(LValOps.Equal(a[0], a[1])));
        Add(g, "equal?", 2, 2, (e, a) => LBool.Of(LValOps.Equal(a[0], a[1])));
        Add(g, "not", 1, 1, (e, a) => LBool.Of(!LValOps.IsTruthy(a[0])));

        // ---- predicates
        Add(g, "null?", 1, 1, (e, a) => LBool.Of(a[0] is LNil));
        Add(g, "pair?", 1, 1, (e, a) => LBool.Of(a[0] is LPair));
        Add(g, "list?", 1, 1, (e, a) => LBool.Of(LValOps.IsProperList(a[0])));
        Add(g, "boolean?", 1, 1, (e, a) => LBool.Of(a[0] is LBool));
        Add(g, "symbol?", 1, 1, (e, a) => LBool.Of(a[0] is LSym));
        Add(g, "string?", 1, 1, (e, a) => LBool.Of(a[0] is LString));
        Add(g, "number?", 1, 1, (e, a) => LBool.Of(LValOps.IsNumber(a[0])));
        Add(g, "integer?", 1, 1, (e, a) => LBool.Of(a[0] is LInt));
        Add(g, "float?", 1, 1, (e, a) => LBool.Of(a[0] is LFloat));
        Add(g, "procedure?", 1, 1, (e, a) => LBool.Of(a[0] is LClosure || a[0] is LBuiltin));
        Add(g, "zero?", 1, 1, (e, a) => LBool.Of(LValOps.ToDouble(a[0]) == 0));
        Add(g, "even?", 1, 1, (e, a) => LBool.Of(RequireInt(a[0], "even?") % 2 == 0));
        Add(g, "odd?", 1, 1, (e, a) => LBool.Of(RequireInt(a[0], "odd?") % 2 != 0));
        Add(g, "vector?", 1, 1, (e, a) => LBool.Of(a[0] is LList));
        Add(g, "map?", 1, 1, (e, a) => LBool.Of(a[0] is LMap));

        // ---- vectors and maps: the two shapes a host answer comes back in, and what a
        // 'where' clause can hand back its bindings in
        Add(g, "vector", 0, -1, (e, a) => new LList(a));
        Add(g, "to-vector", 1, 1, (e, a) => new LList(RequireList(a[0], "to-vector")));
        Add(g, "get", 2, 3, (e, a) => {
            if (a[0] is not LMap map) throw new LispException($"get expects a map, got {a[0].Print(true)}");
            if (map.TryGet(a[1], out var value)) return value;
            if (a.Length == 3) return a[2];
            throw new LispException($"no key {a[1].Print(true)} in {map.Print(true)}");
        });
        Add(g, "has-key?", 2, 2, (e, a) =>
            a[0] is LMap map ? LBool.Of(map.ContainsKey(a[1])) : throw new LispException($"has-key? expects a map, got {a[0].Print(true)}"));
        Add(g, "keys", 1, 1, (e, a) =>
            a[0] is LMap map ? new LList(map.Keys.ToArray()) : throw new LispException($"keys expects a map, got {a[0].Print(true)}"));
        Add(g, "values", 1, 1, (e, a) =>
            a[0] is LMap map ? new LList(map.Pairs.Select(p => p.Value).ToArray()) : throw new LispException($"values expects a map, got {a[0].Print(true)}"));
        Add(g, "hash-map", 0, -1, (e, a) => {
            if (a.Length % 2 != 0) throw new LispException("hash-map needs a value after every key");
            var pairs = new List<(LVal Key, LVal Value)>();
            for (int i = 0; i < a.Length; i += 2) pairs.Add((a[i], a[i + 1]));
            return new LMap(pairs);
        });
        Add(g, "map-set", 3, 3, (e, a) => {
            if (a[0] is not LMap map) throw new LispException($"map-set expects a map, got {a[0].Print(true)}");
            // a map does not change once built: this answers a new one, the key in its old place
            var pairs = new List<(LVal Key, LVal Value)>();
            bool replaced = false;
            foreach (var (key, value) in map.Pairs) {
                if (LValOps.Equal(key, a[1])) {
                    pairs.Add((key, a[2]));
                    replaced = true;
                } else {
                    pairs.Add((key, value));
                }
            }
            if (!replaced) pairs.Add((a[1], a[2]));
            return new LMap(pairs);
        });

        // ---- lists
        Add(g, "cons", 2, 2, (e, a) => new LPair(a[0], a[1]));
        Add(g, "car", 1, 1, (e, a) => {
            if (a[0] is LPair p) return p.Car;
            throw new LispException($"car expects a pair, got {a[0].Print(true)}");
        });
        Add(g, "cdr", 1, 1, (e, a) => {
            if (a[0] is LPair p) return p.Cdr;
            throw new LispException($"cdr expects a pair, got {a[0].Print(true)}");
        });
        Add(g, "cadr", 1, 1, (e, a) => Nth(RequireList(a[0], "cadr"), 1));
        Add(g, "caddr", 1, 1, (e, a) => Nth(RequireList(a[0], "caddr"), 2));
        Add(g, "list", 0, -1, (e, a) => LValOps.List(a));
        Add(g, "append", 0, -1, (e, a) => {
            var items = new List<LVal>();
            for (int i = 0; i < a.Length; i++) {
                if (i == a.Length - 1) {
                    items.Add(a[i]);
                } else {
                    items.AddRange(RequireList(a[i], "append"));
                }
            }
            // a vector has no dotted tail: its last argument is one more item
            if (a.Length > 0 && a[0] is LList) return new LList(items.ToArray());
            LVal result = items.Count > 0 ? items[^1] : LNil.Instance;
            for (int i = items.Count - 2; i >= 0; i--) result = new LPair(items[i], result);
            return result;
        });
        Add(g, "reverse", 1, 1, (e, a) => LValOps.Like(a[0], RequireList(a[0], "reverse").Reverse()));
        Add(g, "length", 1, 1, (e, a) => a[0] is LString s ? new LInt(s.Value.Length) : new LInt(RequireList(a[0], "length").Length));
        Add(g, "list-ref", 2, 2, (e, a) => Nth(RequireList(a[0], "list-ref"), (int)RequireInt(a[1], "list-ref")));
        Add(g, "list-tail", 2, 2, (e, a) => {
            var items = RequireList(a[0], "list-tail");
            int n = (int)RequireInt(a[1], "list-tail");
            if (n < 0 || n > items.Length) throw new LispException("list-tail index out of range");
            return LValOps.Like(a[0], items.Skip(n));
        });
        Add(g, "member", 2, 2, (e, a) => {
            var items = RequireList(a[1], "member");
            for (int i = 0; i < items.Length; i++) {
                if (LValOps.Equal(items[i], a[0])) return LValOps.Like(a[1], items.Skip(i));
            }
            return LBool.False;
        });
        Add(g, "assoc", 2, 2, (e, a) => {
            var items = RequireList(a[1], "assoc");
            foreach (var item in items) {
                if (item is LPair p && LValOps.Equal(p.Car, a[0])) return item;
            }
            return LBool.False;
        });
        Add(g, "map", 2, -1, (e, a) => {
            // (map f xs) or (map f xs ys ...) -- stops at the shortest list
            var lists = a.Skip(1).Select(x => RequireList(x, "map")).ToArray();
            int n = lists.Min(l => l.Length);
            var result = new List<LVal>();
            for (int i = 0; i < n; i++) {
                var args = new LVal[lists.Length];
                for (int k = 0; k < lists.Length; k++) args[k] = lists[k][i];
                result.Add(e.Apply(a[0], args));
            }
            return LValOps.Like(a[1], result);
        });
        Add(g, "filter", 2, 2, (e, a) => {
            var items = RequireList(a[1], "filter");
            return LValOps.Like(a[1], items.Where(x => LValOps.IsTruthy(e.Apply(a[0], new[] { x }))));
        });
        Add(g, "for-each", 2, 2, (e, a) => {
            foreach (var x in RequireList(a[1], "for-each")) e.Apply(a[0], new[] { x });
            return LNil.Instance;
        });
        Add(g, "foldl", 3, 3, (e, a) => {
            LVal acc = a[1];
            foreach (var x in RequireList(a[2], "foldl")) acc = e.Apply(a[0], new[] { x, acc });
            return acc;
        });
        Add(g, "foldr", 3, 3, (e, a) => {
            LVal acc = a[1];
            var items = RequireList(a[2], "foldr");
            for (int i = items.Length - 1; i >= 0; i--) acc = e.Apply(a[0], new[] { items[i], acc });
            return acc;
        });
        Add(g, "range", 1, 3, (e, a) => {
            long start = 0, end, step = 1;
            if (a.Length == 1) {
                end = RequireInt(a[0], "range");
            } else {
                start = RequireInt(a[0], "range");
                end = RequireInt(a[1], "range");
                if (a.Length == 3) step = RequireInt(a[2], "range");
            }
            if (step == 0) throw new LispException("range step must not be zero");
            var items = new List<LVal>();
            if (step > 0) {
                for (long v = start; v < end; v += step) {
                    items.Add(new LInt(v));
                    if (items.Count > 1_000_000) throw new LispException("range produced too many elements");
                }
            } else {
                for (long v = start; v > end; v += step) {
                    items.Add(new LInt(v));
                    if (items.Count > 1_000_000) throw new LispException("range produced too many elements");
                }
            }
            return LValOps.List(items);
        });
        Add(g, "apply", 2, -1, (e, a) => {
            var tail = RequireList(a[^1], "apply");
            var args = new List<LVal>();
            for (int i = 1; i < a.Length - 1; i++) args.Add(a[i]);
            args.AddRange(tail);
            return e.Apply(a[0], args.ToArray());
        });

        // ---- strings
        Add(g, "string-append", 0, -1, (e, a) => {
            var sb = new StringBuilder();
            foreach (var x in a) sb.Append(RequireString(x, "string-append"));
            return new LString(sb.ToString());
        });
        Add(g, "concat", 0, -1, (e, a) => {
            var sb = new StringBuilder();
            foreach (var x in a) sb.Append(ToDisplay(x));
            return new LString(sb.ToString());
        });
        Add(g, "string-length", 1, 1, (e, a) => new LInt(RequireString(a[0], "string-length").Length));
        Add(g, "string-ref", 2, 2, (e, a) => {
            string s = RequireString(a[0], "string-ref");
            int i = (int)RequireInt(a[1], "string-ref");
            if (i < 0 || i >= s.Length) throw new LispException($"string-ref index {i} out of range");
            return new LString(s.Substring(i, 1));
        });
        Add(g, "substring", 2, 3, (e, a) => {
            string s = RequireString(a[0], "substring");
            int start = (int)RequireInt(a[1], "substring");
            int end = a.Length == 3 ? (int)RequireInt(a[2], "substring") : s.Length;
            if (start < 0 || end > s.Length || start > end) throw new LispException("substring indices out of range");
            return new LString(s.Substring(start, end - start));
        });
        Add(g, "string-contains?", 2, 2, (e, a) =>
            LBool.Of(RequireString(a[0], "string-contains?").Contains(RequireString(a[1], "string-contains?"), StringComparison.Ordinal)));
        Add(g, "string-index", 2, 2, (e, a) =>
            new LInt(RequireString(a[0], "string-index").IndexOf(RequireString(a[1], "string-index"), StringComparison.Ordinal)));
        Add(g, "string-prefix?", 2, 2, (e, a) =>
            LBool.Of(RequireString(a[0], "string-prefix?").StartsWith(RequireString(a[1], "string-prefix?"), StringComparison.Ordinal)));
        Add(g, "string-suffix?", 2, 2, (e, a) =>
            LBool.Of(RequireString(a[0], "string-suffix?").EndsWith(RequireString(a[1], "string-suffix?"), StringComparison.Ordinal)));
        Add(g, "string-split", 2, 2, (e, a) => {
            string s = RequireString(a[0], "string-split");
            string sep = RequireString(a[1], "string-split");
            if (sep.Length == 0) return LValOps.List(s.Select(c => (LVal)new LString(c.ToString())));
            return LValOps.List(s.Split(sep).Select(p => (LVal)new LString(p)));
        });
        Add(g, "string-join", 1, 2, (e, a) => {
            var items = RequireList(a[0], "string-join");
            string sep = a.Length == 2 ? RequireString(a[1], "string-join") : "";
            return new LString(string.Join(sep, items.Select(x => RequireString(x, "string-join"))));
        });
        Add(g, "string-upcase", 1, 1, (e, a) => new LString(RequireString(a[0], "string-upcase").ToUpperInvariant()));
        Add(g, "string-downcase", 1, 1, (e, a) => new LString(RequireString(a[0], "string-downcase").ToLowerInvariant()));
        Add(g, "string-trim", 1, 1, (e, a) => new LString(RequireString(a[0], "string-trim").Trim()));
        Add(g, "string->list", 1, 1, (e, a) =>
            LValOps.List(RequireString(a[0], "string->list").Select(c => (LVal)new LString(c.ToString()))));
        Add(g, "list->string", 1, 1, (e, a) => {
            var sb = new StringBuilder();
            foreach (var x in RequireList(a[0], "list->string")) sb.Append(RequireString(x, "list->string"));
            return new LString(sb.ToString());
        });
        Add(g, "string->number", 1, 1, (e, a) => {
            string s = RequireString(a[0], "string->number").Trim();
            if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long iv)) return new LInt(iv);
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return new LFloat(dv);
            return LBool.False;
        });
        Add(g, "number->string", 1, 1, (e, a) => new LString(ToDisplay(a[0])));
        Add(g, "symbol->string", 1, 1, (e, a) => a[0] is LSym s ? new LString(s.Name) : throw new LispException("symbol->string expects a symbol"));
        Add(g, "string->symbol", 1, 1, (e, a) => new LSym(RequireString(a[0], "string->symbol")));
        Add(g, "string-repeat", 2, 2, (e, a) => {
            string s = RequireString(a[0], "string-repeat");
            long n = RequireInt(a[1], "string-repeat");
            if (n < 0) throw new LispException("string-repeat expects a non-negative count");
            if (s.Length * n > 1_000_000) throw new LispException("string-repeat result is too large");
            return new LString(string.Concat(Enumerable.Repeat(s, (int)n)));
        });
        Add(g, "string-replace", 3, 3, (e, a) => new LString(
            RequireString(a[0], "string-replace").Replace(
                RequireString(a[1], "string-replace"),
                RequireString(a[2], "string-replace"),
                StringComparison.Ordinal)));
        Add(g, "format", 1, -1, (e, a) => new LString(Format(RequireString(a[0], "format"), a)));

        // ---- math
        Add(g, "sqrt", 1, 1, (e, a) => new LFloat(Math.Sqrt(LValOps.ToDouble(a[0]))));
        Add(g, "exp", 1, 1, (e, a) => new LFloat(Math.Exp(LValOps.ToDouble(a[0]))));
        Add(g, "log", 1, 2, (e, a) => a.Length == 2
            ? new LFloat(Math.Log(LValOps.ToDouble(a[0]), LValOps.ToDouble(a[1])))
            : new LFloat(Math.Log(LValOps.ToDouble(a[0]))));
        Add(g, "sin", 1, 1, (e, a) => new LFloat(Math.Sin(LValOps.ToDouble(a[0]))));
        Add(g, "cos", 1, 1, (e, a) => new LFloat(Math.Cos(LValOps.ToDouble(a[0]))));
        Add(g, "tan", 1, 1, (e, a) => new LFloat(Math.Tan(LValOps.ToDouble(a[0]))));
        g.Define("pi", new LFloat(Math.PI));

        // ---- extra list helpers
        Add(g, "sort", 2, 2, (e, a) => {
            var items = RequireList(a[0], "sort").ToList();
            var less = a[1];
            items.Sort((x, y) => {
                if (LValOps.IsTruthy(e.Apply(less, new[] { x, y }))) return -1;
                if (LValOps.IsTruthy(e.Apply(less, new[] { y, x }))) return 1;
                return 0;
            });
            return LValOps.Like(a[0], items);
        });
        Add(g, "find", 2, 2, (e, a) => {
            foreach (var x in RequireList(a[1], "find")) {
                if (LValOps.IsTruthy(e.Apply(a[0], new[] { x }))) return x;
            }
            return LBool.False;
        });
        Add(g, "take", 2, 2, (e, a) => {
            var items = RequireList(a[0], "take");
            long n = RequireInt(a[1], "take");
            if (n < 0 || n > items.Length) throw new LispException("take count out of range");
            return LValOps.Like(a[0], items.Take((int)n));
        });
        Add(g, "drop", 2, 2, (e, a) => {
            var items = RequireList(a[0], "drop");
            long n = RequireInt(a[1], "drop");
            if (n < 0 || n > items.Length) throw new LispException("drop count out of range");
            return LValOps.Like(a[0], items.Skip((int)n));
        });
        Add(g, "last", 1, 1, (e, a) => {
            var items = RequireList(a[0], "last");
            if (items.Length == 0) throw new LispException("last of an empty list");
            return items[^1];
        });
        Add(g, "flatten", 1, 1, (e, a) => {
            var flat = new List<LVal>();
            Flatten(RequireList(a[0], "flatten"), flat);
            return LValOps.Like(a[0], flat);
        });
        Add(g, "zip", 2, 2, (e, a) => {
            var xs = RequireList(a[0], "zip");
            var ys = RequireList(a[1], "zip");
            int n = Math.Min(xs.Length, ys.Length);
            var result = new List<LVal>();
            for (int i = 0; i < n; i++) result.Add(LValOps.List(xs[i], ys[i]));
            return LValOps.Like(a[0], result);
        });
        Add(g, "unique", 1, 1, (e, a) => {
            var seen = new List<LVal>();
            foreach (var x in RequireList(a[0], "unique")) {
                if (!seen.Any(s => LValOps.Equal(s, x))) seen.Add(x);
            }
            return LValOps.Like(a[0], seen);
        });

        // ---- vector and map helpers: the answers keep the shape of the question
        Add(g, "in?", 2, 2, (e, a) => {
            if (a[1] is LMap map) return LBool.Of(map.ContainsKey(a[0]));
            foreach (var x in RequireList(a[1], "in?")) {
                if (LValOps.Equal(x, a[0])) return LBool.True;
            }
            return LBool.False;
        });
        Add(g, "push", 2, -1, (e, a) => {
            var items = RequireList(a[0], "push").ToList();
            for (int i = 1; i < a.Length; i++) items.Add(a[i]);
            return LValOps.Like(a[0], items);
        });
        Add(g, "set-at", 3, 3, (e, a) => {
            var items = RequireList(a[0], "set-at").ToList();
            int index = (int)RequireInt(a[1], "set-at");
            if (index < 0 || index >= items.Count) throw new LispException($"set-at index {index} out of range");
            items[index] = a[2];
            return LValOps.Like(a[0], items);
        });
        Add(g, "merge", 2, 2, (e, a) => {
            if (a[0] is not LMap left) throw new LispException($"merge expects a map, got {a[0].Print(true)}");
            if (a[1] is not LMap right) throw new LispException($"merge expects a map, got {a[1].Print(true)}");
            // the pairs of the first map stay in place, the second map's win where they meet
            var pairs = new List<(LVal Key, LVal Value)>();
            foreach (var (key, value) in left.Pairs) pairs.Add((key, right.TryGet(key, out var over) ? over : value));
            foreach (var (key, value) in right.Pairs) {
                if (!left.ContainsKey(key)) pairs.Add((key, value));
            }
            return new LMap(pairs);
        });
        Add(g, "map-filter", 2, 2, (e, a) => {
            if (a[1] is not LMap map) throw new LispException($"map-filter expects a map, got {a[1].Print(true)}");
            var pairs = new List<(LVal Key, LVal Value)>();
            foreach (var (key, value) in map.Pairs) {
                if (LValOps.IsTruthy(e.Apply(a[0], new[] { key, value }))) pairs.Add((key, value));
            }
            return new LMap(pairs);
        });

        // ---- c[ad]+r accessors
        foreach (string cxr in new[] { "caar", "cdar", "cddr", "caaar", "caadr", "cadar", "cdaar", "cdadr", "cddar", "cdddr" }) {
            string ops = cxr.Substring(1, cxr.Length - 2);
            string captured = cxr;
            Add(g, captured, 1, 1, (e, a) => Cxr(ops, a[0], captured));
        }

        // ---- meta: read + eval, lets comptime code build and run lisp at compile time
        Add(g, "read", 1, 1, (e, a) => LispReader.ReadOne(RequireString(a[0], "read"), out _));
        Add(g, "eval", 1, 1, (e, a) => e.Eval(a[0], e.Global));

        // ---- environment / filesystem (read-file is off unless enabled by the driver)
        Add(g, "env", 1, 1, (e, a) => {
            string? value = Environment.GetEnvironmentVariable(RequireString(a[0], "env"));
            return value == null ? LBool.False : new LString(value);
        });
        Add(g, "read-file", 1, 1, (e, a) => {
            string path = RequireString(a[0], "read-file");
            if (!e.AllowFileRead) {
                throw new LispException("read-file is disabled during comptime evaluation (pass --allow-file-read to enable it)");
            }
            if (!File.Exists(path)) throw new LispException($"read-file: no such file '{path}'");
            var info = new FileInfo(path);
            if (info.Length > 1_000_000) throw new LispException($"read-file: '{path}' is larger than 1 MB");
            return new LString(File.ReadAllText(path));
        });

        // ---- conversions
        Add(g, "to-string", 1, 1, (e, a) => new LString(ToDisplay(a[0])));
        Add(g, "int", 1, 1, (e, a) => new LInt(LValOps.ToLong(a[0])));
        Add(g, "float", 1, 1, (e, a) => new LFloat(LValOps.ToDouble(a[0])));
        Add(g, "bool", 1, 1, (e, a) => LBool.Of(LValOps.IsTruthy(a[0])));

        // ---- output / errors
        Add(g, "print", 0, -1, (e, a) => {
            var sb = new StringBuilder();
            foreach (var x in a) sb.Append(ToDisplay(x));
            e.WriteLog(sb.ToString());
            return LNil.Instance;
        });
        Add(g, "display", 1, 1, (e, a) => {
            e.WriteLog(ToDisplay(a[0]));
            return LNil.Instance;
        });
        Add(g, "newline", 0, 0, (e, a) => {
            e.WriteLog("\n");
            return LNil.Instance;
        });
        Add(g, "error", 1, -1, (e, a) => {
            var sb = new StringBuilder();
            foreach (var x in a) {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(ToDisplay(x));
            }
            throw new LispException(sb.ToString());
        });
        Add(g, "assert", 1, 2, (e, a) => {
            if (LValOps.IsTruthy(a[0])) return LNil.Instance;
            string msg = a.Length == 2 ? ToDisplay(a[1]) : "assertion failed";
            throw new LispException(msg);
        });
    }

    // ---------------------------------------------------------------- helpers

    private static void Add(LispEnv g, string name, int min, int max, LispBuiltinFn fn) =>
        g.Define(name, new LBuiltin(name, min, max, fn));

    private static long RequireInt(LVal v, string who) =>
        v is LInt i ? i.Value : throw new LispException($"{who} expects an integer, got {v.Print(true)}");

    private static LVal Cxr(string ops, LVal value, string who) {
        for (int i = ops.Length - 1; i >= 0; i--) {
            if (value is not LPair p) throw new LispException($"{who} expects a list, got {value.Print(true)}");
            value = ops[i] == 'a' ? p.Car : p.Cdr;
        }
        return value;
    }

    private static void Flatten(LVal[] items, List<LVal> into) {
        foreach (var item in items) {
            if (item is LPair) {
                if (LValOps.TryToArray(item, out var inner)) Flatten(inner, into);
                else into.Add(item);
            } else if (item is LNil) {
                // an empty list contributes nothing
            } else {
                into.Add(item);
            }
        }
    }

    private static string Format(string fmt, LVal[] args) {
        var sb = new StringBuilder();
        int next = 1;
        for (int i = 0; i < fmt.Length; i++) {
            char c = fmt[i];
            if (c != '~' || i + 1 >= fmt.Length) {
                sb.Append(c);
                continue;
            }
            char directive = fmt[++i];
            switch (directive) {
                case 'a':
                case 'A':
                    if (next >= args.Length) throw new LispException("format: not enough arguments for '~a'");
                    sb.Append(ToDisplay(args[next++]));
                    break;
                case 's':
                case 'S':
                    if (next >= args.Length) throw new LispException("format: not enough arguments for '~s'");
                    sb.Append(args[next++].Print(true));
                    break;
                case '~':
                    sb.Append('~');
                    break;
                default:
                    sb.Append('~').Append(directive);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string RequireString(LVal v, string who) =>
        v is LString s ? s.Value : throw new LispException($"{who} expects a string, got {v.Print(true)}");

    private static LVal[] RequireList(LVal v, string who) {
        if (v is LNil) return Array.Empty<LVal>();
        if (LValOps.TryToArray(v, out var items)) return items;
        throw new LispException($"{who} expects a list, got {v.Print(true)}");
    }

    private static LVal Nth(LVal[] items, int index) {
        if (index < 0 || index >= items.Length) throw new LispException($"index {index} out of range");
        return items[index];
    }

    private static int NumericCompare(LVal a, LVal b) {
        if (a is LString sa) {
            if (b is not LString sb) throw new LispException($"cannot compare a string with {b.Print(true)}");
            return string.CompareOrdinal(sa.Value, sb.Value);
        }
        return LValOps.ToDouble(a).CompareTo(LValOps.ToDouble(b));
    }

    private static bool ChainCompare(LVal[] args, Func<LVal, LVal, bool> cmp) {
        if (args.Length == 1) return true;
        for (int i = 0; i + 1 < args.Length; i++) {
            if (!cmp(args[i], args[i + 1])) return false;
        }
        return true;
    }

    public static string ToDisplay(LVal v) {
        switch (v) {
            case LString s: return s.Value;
            case LNil: return "()";
            default: return v.Print(false);
        }
    }
}
