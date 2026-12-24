namespace SmallGo.Lisp;

/// <summary>
/// Tree-walking evaluator for the comptime lisp dialect. Lexical scoping with closures,
/// a step budget and a recursion-depth cap so compile-time evaluation can never hang.
/// </summary>
public sealed class LispEvaluator {
    public readonly LispEnv Global = new(null);

    public long Steps { get; private set; }
    public long MaxSteps { get; set; } = 2_000_000;

    public int Depth { get; private set; }
    public int MaxDepth { get; set; } = 400;

    /// <summary>Where <c>(print ...)</c> inside comptime code goes.</summary>
    public TextWriter Log { get; set; } = TextWriter.Null;

    /// <summary>When false (the default) the <c>read-file</c> builtin refuses to touch the disk.</summary>
    public bool AllowFileRead { get; set; }

    /// <summary>Accumulated output of <c>(print ...)</c> when no Log writer is set.</summary>
    public readonly List<string> LogBuffer = new();

    public LispEvaluator() {
        Builtins.Install(this);
    }

    public void ResetSteps() => Steps = 0;

    /// <summary>Receives output of <c>(print ...)</c> from comptime code.</summary>
    public void WriteLog(string text) {
        LogBuffer.Add(text);
        Log.Write(text);
    }

    public LVal Eval(LVal form, LispEnv env) {
        Steps++;
        if (Steps > MaxSteps) {
            throw new LispException($"comptime evaluation exceeded the step budget of {MaxSteps} steps");
        }
        switch (form) {
            case LSym sym:
                return Lookup(sym, env);
            case LPair pair:
                return EvalPair(pair, env);
            default:
                return form; // numbers, strings, booleans, nil self-evaluate
        }
    }

    private static LVal Lookup(LSym sym, LispEnv env) {
        if (env.TryGet(sym.Name, out var value) && value != null) return value;
        throw new LispException($"unbound symbol '{sym.Name}'");
    }

    private LVal EvalPair(LPair pair, LispEnv env) {
        if (pair.Car is LSym head && TrySpecial(head.Name, pair.Cdr, env, out var special)) {
            return special;
        }
        var fn = Eval(pair.Car, env);
        var args = EvalArgs(pair.Cdr, env);
        return Apply(fn, args);
    }

    private LVal[] EvalArgs(LVal list, LispEnv env) {
        var args = new List<LVal>();
        LVal cur = list;
        while (true) {
            if (cur is LNil) return args.ToArray();
            if (cur is LPair p) {
                args.Add(Eval(p.Car, env));
                cur = p.Cdr;
                continue;
            }
            throw new LispException($"improper argument list: {list.Print(true)}");
        }
    }

    public LVal Apply(LVal fn, LVal[] args) {
        switch (fn) {
            case LBuiltin b:
                if (args.Length < b.MinArgs || (b.MaxArgs >= 0 && args.Length > b.MaxArgs)) {
                    string expected = b.MaxArgs < 0
                        ? $"at least {b.MinArgs}"
                        : b.MinArgs == b.MaxArgs ? $"{b.MinArgs}" : $"{b.MinArgs} to {b.MaxArgs}";
                    throw new LispException($"'{b.Name}' expects {expected} argument(s), got {args.Length}");
                }
                return b.Fn(this, args);

            case LClosure c: {
                if (Depth >= MaxDepth) {
                    throw new LispException($"comptime evaluation exceeded the recursion depth limit of {MaxDepth}");
                }
                Depth++;
                try {
                    var env = BindClosure(c, args);
                    for (int i = 0; i < c.Body.Length - 1; i++) Eval(c.Body[i], env);
                    return c.Body.Length == 0 ? LNil.Instance : EvalTail(c.Body[^1], env);
                } finally {
                    Depth--;
                }
            }

            default:
                throw new LispException($"not a procedure: {fn.Print(true)}");
        }
    }

    private static LispEnv BindClosure(LClosure c, LVal[] args) {
        if (args.Length < c.Params.Length) {
            throw new LispException($"'{c.Name}' expects {c.Params.Length} argument(s), got {args.Length}");
        }
        if (c.RestParam == null && args.Length > c.Params.Length) {
            throw new LispException($"'{c.Name}' expects {c.Params.Length} argument(s), got {args.Length}");
        }
        var env = new LispEnv(c.Env);
        for (int i = 0; i < c.Params.Length; i++) env.Define(c.Params[i].Name, args[i]);
        if (c.RestParam != null) env.Define(c.RestParam.Name, LValOps.List(args.Skip(c.Params.Length)));
        return env;
    }

    /// <summary>
    /// Evaluates a form in tail position. Tail calls are turned into a loop, so compile-time
    /// recursion (for example a named <c>let</c> loop) runs until the step budget is exhausted
    /// instead of overflowing the C# stack.
    /// </summary>
    public LVal EvalTail(LVal form, LispEnv env) {
        while (true) {
            Steps++;
            if (Steps > MaxSteps) {
                throw new LispException($"comptime evaluation exceeded the step budget of {MaxSteps} steps");
            }

            if (form is LSym tailSym) return Lookup(tailSym, env);
            if (form is not LPair pair) return form;

            if (pair.Car is LSym head) {
                switch (head.Name) {
                    case "if": {
                        var items = ToForms(pair.Cdr, "if");
                        if (items.Length < 2 || items.Length > 3) {
                            throw new LispException("'if' expects (if test then [else])");
                        }
                        if (LValOps.IsTruthy(Eval(items[0], env))) {
                            form = items[1];
                            continue;
                        }
                        if (items.Length == 3) {
                            form = items[2];
                            continue;
                        }
                        return LNil.Instance;
                    }

                    case "cond": {
                        LVal testValue = LBool.True;
                        LVal[] chosen = Array.Empty<LVal>();
                        bool matched = false;
                        foreach (var clause in ToForms(pair.Cdr, "cond")) {
                            var parts = ToForms(clause, "cond clause");
                            if (parts.Length == 0) throw new LispException("empty clause in 'cond'");
                            if (parts[0] is LSym elseSym && elseSym.Name == "else") {
                                chosen = parts;
                                matched = true;
                                break;
                            }
                            testValue = Eval(parts[0], env);
                            if (LValOps.IsTruthy(testValue)) {
                                chosen = parts;
                                matched = true;
                                break;
                            }
                        }
                        if (!matched) return LNil.Instance;
                        if (chosen.Length == 1) return testValue;
                        for (int i = 1; i < chosen.Length - 1; i++) Eval(chosen[i], env);
                        form = chosen[^1];
                        continue;
                    }

                    case "begin": {
                        var items = ToForms(pair.Cdr, "begin");
                        if (items.Length == 0) return LNil.Instance;
                        for (int i = 0; i < items.Length - 1; i++) Eval(items[i], env);
                        form = items[^1];
                        continue;
                    }

                    case "when":
                    case "unless": {
                        var items = ToForms(pair.Cdr, head.Name);
                        if (items.Length < 1) throw new LispException($"'{head.Name}' expects ({head.Name} test body...)");
                        bool truthy = LValOps.IsTruthy(Eval(items[0], env));
                        bool taken = head.Name == "when" ? truthy : !truthy;
                        if (!taken) return LNil.Instance;
                        if (items.Length == 1) return LNil.Instance;
                        for (int i = 1; i < items.Length - 1; i++) Eval(items[i], env);
                        form = items[^1];
                        continue;
                    }

                    case "and": {
                        var items = ToForms(pair.Cdr, "and");
                        if (items.Length == 0) return LBool.True;
                        for (int i = 0; i < items.Length - 1; i++) {
                            if (!LValOps.IsTruthy(Eval(items[i], env))) return LBool.False;
                        }
                        form = items[^1];
                        continue;
                    }

                    case "or": {
                        var items = ToForms(pair.Cdr, "or");
                        if (items.Length == 0) return LBool.False;
                        for (int i = 0; i < items.Length - 1; i++) {
                            var value = Eval(items[i], env);
                            if (LValOps.IsTruthy(value)) return value;
                        }
                        form = items[^1];
                        continue;
                    }

                    case "quote":
                    case "quasiquote":
                    case "unquote":
                    case "unquote-splicing":
                    case "define":
                    case "set!":
                    case "lambda":
                    case "let":
                    case "let*":
                    case "letrec":
                        // not tail relevant: fall back to the ordinary evaluator
                        return Eval(form, env);
                }
            }

            var fn = Eval(pair.Car, env);
            var args = EvalArgs(pair.Cdr, env);
            if (fn is LClosure closure) {
                // a real tail call: reuse this loop iteration instead of growing the stack
                var next = BindClosure(closure, args);
                for (int i = 0; i < closure.Body.Length - 1; i++) Eval(closure.Body[i], next);
                if (closure.Body.Length == 0) return LNil.Instance;
                form = closure.Body[^1];
                env = next;
                continue;
            }
            return Apply(fn, args);
        }
    }

    // ----------------------------------------------------------- special forms

    private bool TrySpecial(string name, LVal rest, LispEnv env, out LVal result) {
        switch (name) {
            case "quote":
                result = First(rest);
                return true;

            case "quasiquote":
                result = Quasi(First(rest), env, 1);
                return true;

            case "unquote":
            case "unquote-splicing":
                throw new LispException($"'{name}' is only valid inside a quasiquote");

            case "if": {
                var items = ToForms(rest, "if");
                if (items.Length < 2 || items.Length > 3) {
                    throw new LispException("'if' expects (if test then [else])");
                }
                if (LValOps.IsTruthy(Eval(items[0], env))) {
                    result = Eval(items[1], env);
                } else {
                    result = items.Length == 3 ? Eval(items[2], env) : LNil.Instance;
                }
                return true;
            }

            case "cond": {
                var clauses = ToForms(rest, "cond");
                foreach (var clause in clauses) {
                    var parts = ToForms(clause, "cond clause");
                    if (parts.Length == 0) throw new LispException("empty clause in 'cond'");
                    LVal testValue = LBool.True;
                    bool take;
                    if (parts[0] is LSym s && s.Name == "else") {
                        take = true;
                    } else {
                        testValue = Eval(parts[0], env);
                        take = LValOps.IsTruthy(testValue);
                    }
                    if (!take) continue;
                    if (parts.Length == 1) {
                        result = testValue;
                        return true;
                    }
                    LVal value = LNil.Instance;
                    for (int i = 1; i < parts.Length; i++) value = Eval(parts[i], env);
                    result = value;
                    return true;
                }
                result = LNil.Instance;
                return true;
            }

            case "and": {
                var items = ToForms(rest, "and");
                LVal value = LBool.True;
                foreach (var item in items) {
                    value = Eval(item, env);
                    if (!LValOps.IsTruthy(value)) {
                        result = LBool.False;
                        return true;
                    }
                }
                result = value;
                return true;
            }

            case "or": {
                var items = ToForms(rest, "or");
                foreach (var item in items) {
                    var value = Eval(item, env);
                    if (LValOps.IsTruthy(value)) {
                        result = value;
                        return true;
                    }
                }
                result = LBool.False;
                return true;
            }

            case "when": {
                var items = ToForms(rest, "when");
                if (items.Length < 1) throw new LispException("'when' expects (when test body...)");
                if (!LValOps.IsTruthy(Eval(items[0], env))) {
                    result = LNil.Instance;
                    return true;
                }
                result = EvalSequence(items, 1, env);
                return true;
            }

            case "unless": {
                var items = ToForms(rest, "unless");
                if (items.Length < 1) throw new LispException("'unless' expects (unless test body...)");
                if (LValOps.IsTruthy(Eval(items[0], env))) {
                    result = LNil.Instance;
                    return true;
                }
                result = EvalSequence(items, 1, env);
                return true;
            }

            case "begin": {
                var items = ToForms(rest, "begin");
                result = EvalSequence(items, 0, env);
                return true;
            }

            case "let":
            case "let*":
            case "letrec": {
                var items = ToForms(rest, name);
                if (items.Length < 1) throw new LispException($"'{name}' expects ({name} (bindings...) body...)");

                // named let: (let loop ((i 0)) body...) iterates until the body stops calling loop
                if (name == "let" && items[0] is LSym loopName) {
                    if (items.Length < 2) throw new LispException("named 'let' expects (let name ((var value)...) body...)");
                    var loopBindings = ToForms(items[1], "let");
                    var loopParams = new LSym[loopBindings.Length];
                    var loopInits = new LVal[loopBindings.Length];
                    for (int i = 0; i < loopBindings.Length; i++) {
                        var parts = ToForms(loopBindings[i], "let");
                        if (parts.Length != 2) throw new LispException("'let' binding must be (name value)");
                        if (parts[0] is not LSym ps) throw new LispException("'let' binding name must be a symbol");
                        loopParams[i] = ps;
                        loopInits[i] = Eval(parts[1], env);
                    }
                    var loopEnv = new LispEnv(env);
                    var closure = new LClosure(loopParams, null, items.Skip(2).ToArray(), loopEnv, loopName.Name);
                    loopEnv.Define(loopName.Name, closure);
                    result = Apply(closure, loopInits);
                    return true;
                }

                var bindings = ToForms(items[0], name);
                var local = new LispEnv(env);
                if (name == "letrec") {
                    foreach (var binding in bindings) {
                        local.Define(BindingName(binding, name), LNil.Instance);
                    }
                    foreach (var binding in bindings) {
                        var parts = ToForms(binding, name);
                        if (parts.Length != 2) throw new LispException($"'{name}' binding must be (name value)");
                        local.Define(parts[0] is LSym s ? s.Name : throw new LispException($"'{name}' binding name must be a symbol"),
                            Eval(parts[1], local));
                    }
                } else if (name == "let*") {
                    foreach (var binding in bindings) {
                        var parts = ToForms(binding, name);
                        if (parts.Length != 2) throw new LispException("'let*' binding must be (name value)");
                        local.Define(parts[0] is LSym s ? s.Name : throw new LispException("'let*' binding name must be a symbol"),
                            Eval(parts[1], local));
                    }
                } else {
                    // evaluate every value in the outer env first
                    var evaluated = new List<(string Name, LVal Value)>();
                    foreach (var binding in bindings) {
                        var parts = ToForms(binding, name);
                        if (parts.Length != 2) throw new LispException("'let' binding must be (name value)");
                        evaluated.Add((parts[0] is LSym s ? s.Name : throw new LispException("'let' binding name must be a symbol"),
                            Eval(parts[1], env)));
                    }
                    foreach (var (n, v) in evaluated) local.Define(n, v);
                }
                result = EvalSequence(items, 1, local);
                return true;
            }

            case "define": {
                var items = ToForms(rest, "define");
                if (items.Length < 2) throw new LispException("'define' expects (define name value) or (define (name args...) body...)");
                if (items[0] is LPair sig) {
                    if (sig.Car is not LSym fnName) throw new LispException("'define': function name must be a symbol");
                    var (parameters, restParam) = ParseParamList(sig.Cdr);
                    var body = items.Skip(1).ToArray();
                    env.Define(fnName.Name, new LClosure(parameters, restParam, body, env, fnName.Name));
                    result = new LSym(fnName.Name);
                    return true;
                }
                if (items[0] is not LSym varName) throw new LispException("'define': name must be a symbol");
                env.Define(varName.Name, Eval(items[1], env));
                result = new LSym(varName.Name);
                return true;
            }

            case "set!": {
                var items = ToForms(rest, "set!");
                if (items.Length != 2) throw new LispException("'set!' expects (set! name value)");
                if (items[0] is not LSym target) throw new LispException("'set!': first argument must be a symbol");
                var value = Eval(items[1], env);
                if (!env.Set(target.Name, value)) {
                    throw new LispException($"cannot set! unbound symbol '{target.Name}'");
                }
                result = value;
                return true;
            }

            case "lambda": {
                var items = ToForms(rest, "lambda");
                if (items.Length < 1) throw new LispException("'lambda' expects (lambda (args...) body...)");
                var (parameters, restParam) = ParseParamList(items[0]);
                var body = items.Skip(1).ToArray();
                result = new LClosure(parameters, restParam, body, env, "lambda");
                return true;
            }

            default:
                result = LNil.Instance;
                return false;
        }
    }

    private static string BindingName(LVal binding, string form) {
        var parts = ToForms(binding, form);
        if (parts.Length != 2) throw new LispException($"'{form}' binding must be (name value)");
        if (parts[0] is not LSym s) throw new LispException($"'{form}' binding name must be a symbol");
        return s.Name;
    }

    private LVal EvalSequence(LVal[] forms, int start, LispEnv env) {
        LVal value = LNil.Instance;
        for (int i = start; i < forms.Length; i++) value = Eval(forms[i], env);
        return value;
    }

    private static (LSym[] Params, LSym? RestParam) ParseParamList(LVal list) {
        var parameters = new List<LSym>();
        LVal cur = list;
        while (true) {
            if (cur is LNil) return (parameters.ToArray(), null);
            if (cur is LPair p) {
                if (p.Car is not LSym s) throw new LispException($"parameter must be a symbol, got {p.Car.Print(true)}");
                parameters.Add(s);
                cur = p.Cdr;
                continue;
            }
            if (cur is LSym rest) return (parameters.ToArray(), rest);
            throw new LispException($"malformed parameter list: {list.Print(true)}");
        }
    }

    private static LVal First(LVal list) {
        if (list is LPair p) return p.Car;
        if (list is LNil) return LNil.Instance;
        throw new LispException($"expected a proper list, got {list.Print(true)}");
    }

    private static LVal[] ToForms(LVal list, string form) {
        if (!LValOps.TryToArray(list, out var items)) {
            throw new LispException($"expected a proper list in '{form}', got {list.Print(true)}");
        }
        return items;
    }

    // ------------------------------------------------------------ quasiquote

    private LVal Quasi(LVal form, LispEnv env, int depth) {
        switch (form) {
            case LPair p: {
                if (p.Car is LSym s) {
                    if (s.Name == "unquote") {
                        if (depth == 1) return Eval(First(p.Cdr), env);
                        return LValOps.List(new LSym("unquote"), Quasi(First(p.Cdr), env, depth - 1));
                    }
                    if (s.Name == "quasiquote") {
                        return LValOps.List(new LSym("quasiquote"), Quasi(First(p.Cdr), env, depth + 1));
                    }
                }
                // walk the list, handling ,@ splices
                var items = new List<LVal>();
                LVal cur = p;
                while (cur is LPair pair) {
                    if (pair.Car is LPair splice && splice.Car is LSym sp && sp.Name == "unquote-splicing" && depth == 1) {
                        var spliced = Eval(First(splice.Cdr), env);
                        if (!LValOps.TryToArray(spliced, out var arr)) {
                            throw new LispException("unquote-splicing requires a proper list");
                        }
                        items.AddRange(arr);
                    } else {
                        items.Add(Quasi(pair.Car, env, depth));
                    }
                    cur = pair.Cdr;
                }
                LVal result = cur is LNil ? LNil.Instance : Quasi(cur, env, depth);
                for (int i = items.Count - 1; i >= 0; i--) result = new LPair(items[i], result);
                return result;
            }

            default:
                return form;
        }
    }
}
