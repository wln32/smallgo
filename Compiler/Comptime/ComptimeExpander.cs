using Knot.Diagnostics;
using Knot.Lisp;
using Knot.Syntax;

namespace Knot.Comptime;

/// <summary>
/// Runs between parsing and type checking: evaluates every <c>comptime ( ... )</c> expression
/// with the embedded lisp engine, folds <c>if comptime (...)</c> down to the selected branch
/// (so the other branch is never type checked), and exposes Knot constants to lisp.
/// </summary>
public sealed class ComptimeExpander {
    private readonly LispEvaluator _ev;
    private readonly DiagnosticBag _diags;
    private readonly Dictionary<string, LVal> _constants = new();

    /// <summary>
    /// Environment comptime forms are evaluated in. Normally the lisp global environment; while
    /// expanding a generic instantiation it is a child environment with the type parameters bound
    /// (so <c>if comptime (= T "int64")</c> can specialize per instantiation).
    /// </summary>
    private LispEnv _currentEnv;

    private readonly IComptimeHost? _host;

    public ComptimeExpander(LispEvaluator ev, DiagnosticBag diags, IComptimeHost? host = null) {
        _ev = ev;
        _diags = diags;
        _host = host;
        _currentEnv = ev.Global;
    }

    /// <summary>
    /// The declaration snapshot the lisp side reads. The checker installs its live oracle on it
    /// (<see cref="ComptimeHost.ImplementsOracle"/>) for the questions the snapshot cannot answer.
    /// </summary>
    public IComptimeHost? Host => _host;

    /// <summary>Number of comptime evaluations performed (for --stats).</summary>
    public int EvaluationCount { get; private set; }

    /// <summary>Names of the constants visible to lisp code.</summary>
    public IEnumerable<string> VisibleConstants => _constants.Keys;

    public void ExpandAll(List<ParsedFile> files) {
        foreach (var file in files) {
            var kept = new List<Decl>();
            foreach (var decl in file.Program.Decls) {
                // a 'where' clause on a non-generic declaration is declaration-level
                // conditional compilation: when it fails, the declaration is dropped
                if (!DeclarationEnabled(decl)) {
                    HideFromReflection(decl);
                    continue;
                }
                ExpandDecl(decl);
                kept.Add(decl);
            }
            file.Program.Decls.Clear();
            file.Program.Decls.AddRange(kept);
        }
    }

    private void ExpandDecl(Decl decl) {
        switch (decl) {
            case TopLevelComptime tc:
                // a top-level comptime form is a compile-time side effect: usually a
                // (define ...) that other comptime forms can then use
                EvalLisp(tc.Form.Source, tc.Form.Pos);
                break;

            case ValueDecl vd:
                if (vd.Init != null) {
                    vd.Init = RewriteExpr(vd.Init);
                    if (vd.IsConst) InjectConstant(vd.Name, vd.Init);
                }
                break;

            case ClassDecl cls:
                // generic constraints are decided per instantiation; at declaration level we
                // only sanity check the lisp expressions
                if (cls.IsGeneric) DryRunConstraints(cls.TypeParams, cls.Where);
                break;

            case TraitDecl trait:
                // the same for a trait's own type parameters: 'trait Holder[T: numeric?]' is decided
                // where it is instantiated, so all that happens here is the typo check
                if (trait.IsGeneric) DryRunConstraints(trait.TypeParams, null);
                break;

            case FuncDecl fn:
                // generic bodies are expanded later, once per instantiation, with the type
                // parameters bound in the lisp environment
                if (IsGenericBody(fn)) {
                    DryRunConstraints(fn.TypeParams, fn.Where);
                    break;
                }
                if (fn.Where != null) DryRunConstraints(fn.TypeParams, fn.Where);
                fn.Body.Stmts = ExpandStmts(fn.Body.Stmts);
                break;
        }
    }

    /// <summary>
    /// A declaration dropped by a failing <c>where</c> clause also disappears from the reflection
    /// view, so <c>if comptime (class? "X")</c> agrees with what is actually compiled.
    /// </summary>
    private void HideFromReflection(Decl decl) {
        if (_host == null) return;
        switch (decl) {
            case ClassDecl cls:
                _host.RemoveClass(cls.Name);
                break;
            case FuncDecl fn:
                _host.RemoveFunction(fn.Name);
                break;
            case ValueDecl vd when vd.IsConst:
                _host.RemoveConst(vd.Name);
                break;
            case ValueDecl vd:
                _host.RemoveGlobal(vd.Name);
                break;
        }
    }

    private static readonly Dictionary<string, string> EmptyTypeParams = new();

    /// <summary>
    /// Decides whether a top-level declaration survives. Only non-generic declarations are
    /// decided here; generic ones are decided per instantiation, when their type arguments are
    /// known.
    /// </summary>
    private bool DeclarationEnabled(Decl decl) {
        ComptimeExpr? condition = null;
        switch (decl) {
            case ClassDecl cls when !cls.IsGeneric:
                condition = cls.Where;
                break;
            case FuncDecl fn when !IsGenericBody(fn):
                condition = fn.Where;
                break;
        }
        if (condition == null) return true;
        return EvalCondition(condition, EmptyTypeParams, condition.Pos);
    }

    /// <summary>
    /// Evaluates a <c>where (...)</c> condition with the type parameters bound to their concrete
    /// type names. Diagnostics (lisp errors, non-boolean results) are reported at
    /// <paramref name="reportPos"/>, so a failed constraint points at the use site.
    /// </summary>
    /// <summary>How many constraint checks have been asked for (for --trace-comptime).</summary>
    public int ConstraintCalls { get; private set; }

    public bool EvalCondition(ComptimeExpr condition, IReadOnlyDictionary<string, string> typeParamValues, SourcePos reportPos) {
        ConstraintCalls++;
        var child = new LispEnv(_ev.Global);
        foreach (var kv in typeParamValues) child.Define(kv.Key, new LString(kv.Value));

        var savedEnv = _currentEnv;
        _currentEnv = child;
        try {
            var value = EvalLisp(condition.Source, reportPos);
            if (value == null) return false;
            if (value is LBool b) return b.Value;
            _diags.Error(reportPos, $"a 'where' condition must evaluate to #t or #f, got {value.Print(true)}");
            return false;
        } finally {
            _currentEnv = savedEnv;
        }
    }

    /// <summary>
    /// What a <c>where (...)</c> clause can answer. <c>#t</c> and <c>#f</c> mean what they always
    /// meant; a list of bindings - <c>(("U" "int64") ("V" "string"))</c> - means yes *and* says
    /// what the type parameters are, which is what a call whose arguments do not pin them down
    /// needs. Nothing is resolved here: the names and the types are handed back as written, and
    /// the checker decides whether they name its type parameters and whether the types exist.
    /// </summary>
    public bool EvalConditionBindings(ComptimeExpr condition,
                                     IReadOnlyDictionary<string, string> typeParamValues,
                                     SourcePos reportPos,
                                     out Dictionary<string, string> bindings) {
        ConstraintCalls++;
        bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        var child = new LispEnv(_ev.Global);
        foreach (var kv in typeParamValues) child.Define(kv.Key, new LString(kv.Value));

        var savedEnv = _currentEnv;
        _currentEnv = child;
        try {
            var value = EvalLisp(condition.Source, reportPos);
            if (value == null) return false;
            if (value is LBool b) return b.Value;
            if (ReadBindings(value, bindings)) return true;
            // a pair or a list was probably meant as a binding list, and saying so is more use than
            // "must be #t or #f"; anything else gets the plain complaint, which is what it is
            bool lookedLikeBindings = value is LPair;
            _diags.Error(reportPos, lookedLikeBindings
                ? $"a 'where' condition must evaluate to #t or #f, or to a list of (\"T\" \"type\") bindings, got {value.Print(true)}"
                : $"a 'where' condition must evaluate to #t or #f, got {value.Print(true)}");
            return false;
        } finally {
            _currentEnv = savedEnv;
        }
    }

    /// <summary>
    /// Asks a <c>where</c> clause what it would bind, with no diagnostics: used while working out
    /// the type arguments of a call, where the clause may name a type parameter that is not known
    /// yet and an error would be premature. Null when the form says nothing useful.
    /// </summary>
    public Dictionary<string, string>? ProbeBindings(ComptimeExpr condition,
                                                     IReadOnlyDictionary<string, string> knownTypeParams) {
        var child = new LispEnv(_ev.Global);
        foreach (var kv in knownTypeParams) child.Define(kv.Key, new LString(kv.Value));
        var savedEnv = _currentEnv;
        _currentEnv = child;
        try {
            var form = LispReader.ReadOne(condition.Source, out string leftover);
            if (leftover.Length != 0) return null;
            var value = _ev.Eval(form, _currentEnv);
            var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            return ReadBindings(value, bindings) ? bindings : null;
        } catch (LispException) {
            return null;
        } finally {
            _currentEnv = savedEnv;
        }
    }

    /// <summary>
    /// Reads the bindings a <c>where</c> clause answers with: a map <c>{"U" "int64"}</c>, or the
    /// pairs of a list <c>(("U" "int64") ...)</c> - or the dotted <c>(("U" . "int64") ...)</c>.
    /// Anything else is not a binding list.
    /// </summary>
    private static bool ReadBindings(LVal value, Dictionary<string, string> into) {
        if (value is LMap map) {
            foreach (var (key, bound) in map.Pairs) {
                if (key is not LString name || bound is not LString type) return false;
                into[name.Value] = type.Value;
            }
            return true;
        }
        if (value is LNil) return true;
        if (!LValOps.TryToArray(value, out LVal[] entries) || entries.Length == 0) return false;
        foreach (var entry in entries) {
            if (entry is LPair pair && pair.Car is LString name && pair.Cdr is LString dotted) {
                into[name.Value] = dotted.Value;
                continue;
            }
            if (LValOps.TryToArray(entry, out LVal[] parts) && parts.Length == 2
                && parts[0] is LString bound && parts[1] is LString type) {
                into[bound.Value] = type.Value;
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Evaluates an inline constraint <c>T: bound</c>: the lisp procedure <paramref name="boundName"/>
    /// is called with the concrete type argument and must return <c>#t</c>.
    /// </summary>
    public bool EvalTypeParamBound(string boundName, string typeArgument, SourcePos reportPos) {
        ConstraintCalls++;
        var procedure = _ev.Global.Lookup(boundName);
        if (procedure == null) {
            _diags.Error(reportPos, $"unknown constraint '{boundName}': it is neither a trait nor a lisp procedure " +
                                    $"(write 'T: Shape' for a trait, or (define ({boundName} t) ...) for a predicate)");
            return false;
        }
        if (procedure is not (LClosure or LBuiltin)) {
            _diags.Error(reportPos, $"constraint '{boundName}' is not a procedure");
            return false;
        }
        try {
            _ev.ResetSteps();
            var value = _ev.Apply(procedure, new LVal[] { new LString(typeArgument) });
            if (value is LBool b) return b.Value;
            _diags.Error(reportPos, $"constraint '{boundName}' must return #t or #f, got {value.Print(true)}");
            return false;
        } catch (LispException ex) {
            _diags.Error(reportPos, $"constraint '{boundName}' failed: {ex.Message}");
            return false;
        } finally {
            _ev.ResetSteps();
        }
    }

    /// <summary>
    /// Declaration-time sanity check for generic constraints: evaluates the inline bounds and the
    /// <c>where</c> form with placeholder type parameters and ignores the boolean results, so a
    /// typo (an unknown procedure, a broken lisp expression) is reported where the declaration is
    /// written rather than at the first instantiation.
    /// </summary>
    private void DryRunConstraints(List<TypeParamDecl> typeParams, ComptimeExpr? where) {
        if (typeParams.Count == 0) return;

        foreach (var p in typeParams) {
            if (p.Bound == null) continue;
            // 'T: Shape' names a trait, which the checker verifies against the impl blocks; only
            // a bound that is not a trait is a lisp predicate to dry-run here. A dotted bound
            // ('T: shapes.Shape') is a trait of an imported package, which this side cannot look
            // up - it knows trait names, not packages - so it is the checker's business too.
            if (_host != null && _host.IsTrait(p.Bound)) continue;
            if (p.Bound.IndexOf('.') > 0 || p.Bound.Contains('[')) continue;
            // a false result is expected with a placeholder argument; only real errors (unknown
            // procedure, non-boolean return, lisp error) produce a diagnostic here
            EvalTypeParamBound(p.Bound, $"<{p.Name}>", p.Pos);
        }
        if (where == null) return;

        var placeholders = new Dictionary<string, string>();
        foreach (var p in typeParams) placeholders[p.Name] = $"<{p.Name}>";

        var child = new LispEnv(_ev.Global);
        foreach (var kv in placeholders) child.Define(kv.Key, new LString(kv.Value));

        var savedEnv = _currentEnv;
        _currentEnv = child;
        try {
            // the boolean result is irrelevant: only lisp level errors are reported
            EvalLisp(where.Source, where.Pos);
        } finally {
            _currentEnv = savedEnv;
        }
    }

    private static bool IsGenericBody(FuncDecl fn) =>
        fn.IsGeneric || (fn.Receiver != null && fn.Receiver.Type.Args.Count > 0);

    /// <summary>
    /// Expands the body of one monomorphized copy. <paramref name="typeParamValues"/> binds each
    /// type parameter to its concrete type name (<c>T</c> = <c>"int64"</c>), so lisp code can
    /// branch on the instantiation.
    /// </summary>
    public void ExpandFunctionBody(FuncDecl specialized, IReadOnlyDictionary<string, string> typeParamValues) {
        var child = new LispEnv(_ev.Global);
        foreach (var kv in typeParamValues) child.Define(kv.Key, new LString(kv.Value));

        var savedEnv = _currentEnv;
        var savedConstants = new Dictionary<string, LVal>(_constants);
        _currentEnv = child;
        try {
            specialized.Body.Stmts = ExpandStmts(specialized.Body.Stmts);
        } finally {
            _currentEnv = savedEnv;
            _constants.Clear();
            foreach (var kv in savedConstants) _constants[kv.Key] = kv.Value;
        }
    }

    // ------------------------------------------------------------- statements

    private List<Stmt> ExpandStmts(List<Stmt> stmts) {
        var result = new List<Stmt>();
        foreach (var s in stmts) result.AddRange(ExpandStmt(s));
        return result;
    }

    private List<Stmt> ExpandStmt(Stmt stmt) {
        switch (stmt) {
            case BlockStmt block:
                block.Stmts = ExpandStmts(block.Stmts);
                return new List<Stmt> { block };

            case IfStmt i when i.Cond is ComptimeExpr ce: {
                bool cond = EvalComptimeCondition(ce);
                Stmt? taken = cond ? i.Then : i.Else;
                return taken == null ? new List<Stmt>() : ExpandStmt(taken);
            }

            case IfStmt i: {
                i.Cond = RewriteExpr(i.Cond);
                i.Then.Stmts = ExpandStmts(i.Then.Stmts);
                if (i.Else != null) {
                    var expanded = ExpandStmt(i.Else);
                    i.Else = expanded.Count switch {
                        0 => null,
                        1 => expanded[0],
                        _ => new BlockStmt(i.Else.Pos, expanded),
                    };
                }
                return new List<Stmt> { i };
            }

            case ForStmt f: {
                if (f.Init != null) {
                    var init = ExpandStmt(f.Init);
                    f.Init = init.Count > 0 ? init[0] : null;
                }
                if (f.Cond != null) f.Cond = RewriteExpr(f.Cond);
                if (f.Post != null) {
                    var post = ExpandStmt(f.Post);
                    f.Post = post.Count > 0 ? post[0] : null;
                }
                f.Body.Stmts = ExpandStmts(f.Body.Stmts);
                return new List<Stmt> { f };
            }

            case LocalVarDecl v: {
                if (v.Init != null) {
                    v.Init = RewriteExpr(v.Init);
                    if (v.IsConst) InjectConstant(v.Name, v.Init);
                }
                return new List<Stmt> { v };
            }

            case ShortDeclStmt sd:
                sd.Init = RewriteExpr(sd.Init);
                return new List<Stmt> { sd };

            case AssignStmt a:
                a.Target = RewriteExpr(a.Target);
                a.Value = RewriteExpr(a.Value);
                return new List<Stmt> { a };

            case IncDecStmt id:
                id.Target = RewriteExpr(id.Target);
                return new List<Stmt> { id };

            // a bare comptime form in statement position is a compile-time side effect
            // (logging, assertions); its value is discarded and the statement disappears
            case ExprStmt es when es.Value is ComptimeExpr statementComptime: {
                EvalLisp(statementComptime.Source, statementComptime.Pos);
                return new List<Stmt>();
            }

            case ExprStmt es:
                es.Value = RewriteExpr(es.Value);
                return new List<Stmt> { es };

            case ReturnStmt r:
                for (int i = 0; i < r.Values.Count; i++) r.Values[i] = RewriteExpr(r.Values[i]);
                return new List<Stmt> { r };

            case DeferStmt d:
                // the deferred call is expanded like any other expression in this position
                return RewriteExpr(d.Call) is CallExpr rewritten
                    ? new List<Stmt> { new DeferStmt(d.Pos, rewritten) }
                    : new List<Stmt> { d };

            case ForRangeStmt fr:
                fr.Subject = RewriteExpr(fr.Subject);
                fr.Body.Stmts = ExpandStmts(fr.Body.Stmts);
                return new List<Stmt> { fr };

            default:
                return new List<Stmt> { stmt };
        }
    }

    // ------------------------------------------------------------ expressions

    private Expr RewriteExpr(Expr expr) {
        switch (expr) {
            case ComptimeExpr ce: {
                var value = EvalLisp(ce.Source, ce.Pos);
                return value == null ? new IntLit(ce.Pos, 0) : Literal(value, ce.Pos);
            }
            case UnaryExpr u:
                u.Operand = RewriteExpr(u.Operand);
                return u;
            case BinaryExpr b:
                b.Left = RewriteExpr(b.Left);
                b.Right = RewriteExpr(b.Right);
                return b;
            case CallExpr c:
                c.Callee = RewriteExpr(c.Callee);
                for (int i = 0; i < c.Args.Count; i++) c.Args[i] = RewriteExpr(c.Args[i]);
                return c;
            case SelectorExpr s:
                s.Target = RewriteExpr(s.Target);
                return s;
            case ClassLitExpr cl:
                foreach (var init in cl.Inits) init.Value = RewriteExpr(init.Value);
                return cl;
            case IndexExpr idx:
                idx.Target = RewriteExpr(idx.Target);
                for (int i = 0; i < idx.Indices.Count; i++) idx.Indices[i] = RewriteExpr(idx.Indices[i]);
                return idx;
            case SliceExpr slice:
                slice.Target = RewriteExpr(slice.Target);
                if (slice.From != null) slice.From = RewriteExpr(slice.From);
                if (slice.To != null) slice.To = RewriteExpr(slice.To);
                return slice;
            case ListLitExpr listLit:
                for (int i = 0; i < listLit.Items.Count; i++) listLit.Items[i] = RewriteExpr(listLit.Items[i]);
                return listLit;
            case MapLitExpr mapLit:
                foreach (var entry in mapLit.Entries) {
                    entry.Key = RewriteExpr(entry.Key);
                    entry.Value = RewriteExpr(entry.Value);
                }
                return mapLit;
            default:
                return expr;
        }
    }

    // ------------------------------------------------------------ lisp bridge

    private LVal? EvalLisp(string source, SourcePos pos) {
        _ev.ResetSteps();
        try {
            var form = LispReader.ReadOne(source, out string leftover);
            if (leftover.Length != 0) {
                _diags.Error(pos, $"comptime: unexpected text '{leftover}' after the lisp form");
                return null;
            }
            EvaluationCount++;
            return _ev.Eval(form, _currentEnv);
        } catch (LispException ex) {
            _diags.Error(pos, $"comptime evaluation failed: {ex.Message}");
            return null;
        }
    }

    private bool EvalComptimeCondition(ComptimeExpr ce) {
        var value = EvalLisp(ce.Source, ce.Pos);
        if (value == null) return false;
        if (value is LBool b) return b.Value;
        _diags.Error(ce.Pos, $"the condition of 'if comptime' must evaluate to #t or #f, got {value.Print(true)}");
        return false;
    }

    private Expr Literal(LVal value, SourcePos pos) {
        switch (value) {
            case LInt i: return new IntLit(pos, i.Value);
            case LFloat f: return new FloatLit(pos, f.Value);
            case LString s: return new StringLit(pos, s.Value);
            case LBool b: return new BoolLit(pos, b.Value);
            case LNil: return new NilLit(pos);
            default:
                _diags.Error(pos,
                    $"comptime expressions must produce int64, float64, string, bool or nil; got {value.Print(true)}");
                return new IntLit(pos, 0);
        }
    }

    // -------------------------------------------------- constant folding/inject

    private void InjectConstant(string name, Expr init) {
        if (!TryEvalConstant(init, out var value)) return;
        _constants[name] = value;
        _currentEnv.Define(name, value);
    }

    /// <summary>
    /// Folds a Knot constant expression by translating it to the equivalent lisp form and
    /// evaluating that. Anything that is not a compile-time constant simply does not fold.
    /// </summary>
    private bool TryEvalConstant(Expr? expr, out LVal value) {
        value = LNil.Instance;
        if (expr == null) return false;
        var form = ToLispForm(expr);
        if (form == null) return false;
        _ev.ResetSteps();
        try {
            value = _ev.Eval(form, _currentEnv);
            return true;
        } catch (LispException) {
            return false;
        } finally {
            _ev.ResetSteps();
        }
    }

    private LVal? ToLispForm(Expr expr) {
        switch (expr) {
            case IntLit i: return new LInt(i.Value);
            case FloatLit f: return new LFloat(f.Value);
            case StringLit s: return new LString(s.Value);
            case BoolLit b: return LBool.Of(b.Value);
            case NilLit: return LNil.Instance;
            case IdentExpr id: return _constants.ContainsKey(id.Name) ? new LSym(id.Name) : null;
            case UnaryExpr u: {
                var operand = ToLispForm(u.Operand);
                if (operand == null) return null;
                return LValOps.List(new LSym(u.Op == "-" ? "-" : "not"), operand);
            }
            case BinaryExpr b: {
                var left = ToLispForm(b.Left);
                var right = ToLispForm(b.Right);
                if (left == null || right == null) return null;
                switch (b.Op) {
                    case "&&": return LValOps.List(new LSym("and"), left, right);
                    case "||": return LValOps.List(new LSym("or"), left, right);
                    case "==": return LValOps.List(new LSym("="), left, right);
                    case "!=": return LValOps.List(new LSym("not"), LValOps.List(new LSym("="), left, right));
                    case "+":
                    case "-":
                    case "*":
                    case "/":
                    case "%":
                    case "<":
                    case "<=":
                    case ">":
                    case ">=":
                        return LValOps.List(new LSym(b.Op), left, right);
                    default:
                        return null;
                }
            }
            case CallExpr c when c.Callee is IdentExpr cid && c.Args.Count == 1: {
                string? fn = cid.Name switch {
                    "int64" => "int",
                    "float64" => "float",
                    "bool" => "bool",
                    "string" => "to-string",
                    "str" => "to-string",
                    _ => null,
                };
                if (fn == null) return null;
                var arg = ToLispForm(c.Args[0]);
                if (arg == null) return null;
                return LValOps.List(new LSym(fn), arg);
            }
            default:
                return null;
        }
    }
}
