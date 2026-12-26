using System.Globalization;
using System.Text;
using Knot.Diagnostics;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot.Runtime;

/// <summary>
/// Tree-walking interpreter for Knot v1. This is the v1 backend: the language semantics
/// are pinned down here, and a byte-code VM can later replace it behind the same AST.
/// </summary>
public sealed class Interpreter {
    private readonly CheckResult _info;
    private readonly TextWriter _out;
    private readonly Env _root = new(null);
    /// <summary>One call on the stack: what it is called, and where the call was made from.</summary>
    private readonly struct Frame {
        public readonly string Name;
        public readonly SourcePos CallSite;

        public Frame(string name, SourcePos callSite) {
            Name = name;
            CallSite = callSite;
        }
    }

    /// <summary>The frames that are on the stack right now, innermost last.</summary>
    private readonly List<Frame> _frames = new();

    /// <summary>The call position of each frame in <see cref="_frames"/>, for the panic stack trace.</summary>


    /// <summary>
    /// One deferred call: the callee and the arguments were evaluated where the <c>defer</c> was
    /// written, so what is left to do is apply them. A builtin keeps its name instead of a function.
    /// </summary>
    private sealed class DeferredCall {
        public FuncInfo? Method;            // a method of a class: the receiver is the first argument
        public FuncInfo? Function;          // a free function, a static function, a closure's code
        public SgValue Callee = SgValue.Nil; // a function value (function or closure)
        public SgValue[] Args = Array.Empty<SgValue>();
        public string? Builtin;
        public SourcePos Position;
    }

    /// <summary>The pending defers of every frame that is currently running, innermost last.</summary>
    /// <summary>
    /// Per frame: the deferred calls it has collected, or null when it has none. A frame that
    /// defers nothing - nearly all of them - allocates nothing.
    /// </summary>
    private readonly List<List<DeferredCall>?> _deferFrames = new();

    /// <summary>Per-loop answer to "could a closure here capture the loop variable?" - see <see cref="MayCaptureLoopVariable(ForStmt)"/>.</summary>
    private readonly Dictionary<Stmt, bool> _loopMayCapture = new();

    public long Steps { get; private set; }
    public long MaxSteps { get; set; } = 50_000_000;
    public int MaxDepth { get; set; } = 10_000;
    private int _depth;

    /// <summary>The value the last 'return' produced; read right after a block reports Flow.Return.</summary>
    private SgValue _returnValue = SgValue.Nil;

    public Interpreter(CheckResult info, TextWriter output) {
        _info = info;
        _out = output;
        PrepareAst();
    }

    /// <summary>The functions the calls in this program name - see <see cref="PrepareAst"/>.</summary>
    private readonly List<FuncInfo> _callees = new();

    /// <summary>
    /// One pass over what the checker recorded, so that evaluating a node reads a field instead of
    /// probing a dictionary. Three answers are looked up over and over, and none of them can change
    /// once checking is done, because all three are keyed by the node itself:
    ///
    ///   - how a value has to be coerced to its static type (an int32 to wrap, an int to widen);
    ///   - the name an identifier is looked up under ('pkg.x' outside the entry package - building
    ///     that string on every read was pure waste);
    ///   - which function a call names: with the callee known, a call is a table read and an
    ///     argument list, and a generic call no longer has to build its instantiation name.
    /// </summary>
    private void PrepareAst() {
        foreach (var (node, type) in _info.Types) {
            if (node is not Expr expr) continue;
            expr.Coercion = type.Kind switch {
                TypeKind.Int32 => CoerceKind.Int32,
                TypeKind.Int => CoerceKind.Int,
                TypeKind.Float or TypeKind.UntypedFloat => CoerceKind.Float,
                _ => CoerceKind.None,
            };
            if (expr is IdentExpr id) id.ResolvedName = NameIn(id.Name, id.Pos.File);
        }
        foreach (var (node, resolved) in _info.PackageRefs) {
            if (node is not CallExpr call) continue;
            if (!_info.Functions.TryGetValue(resolved, out var function)) continue;
            call.CalleeIndex = _callees.Count;
            _callees.Add(function);
        }
    }

    /// <summary>The name a declaration of <paramref name="file"/>'s package is stored under.</summary>
    private string NameIn(string name, string file) {
        string package = PackageOf(file);
        return package.Length == 0 || package == _info.EntryPackage ? name : package + "." + name;
    }

    // --------------------------------------------------------------- packages

    /// <summary>Package of the code being executed: names resolve relative to it.</summary>
    private string _currentPackage = "";

    /// <summary>The file of the code being executed, so that a call within it changes nothing.</summary>
    private string _currentFile = "";

    private void Enter(string file) {
        _currentFile = file;
        _currentPackage = PackageOf(file);
    }

    private string PackageOf(string file) =>
        _info.PackageOfFile.TryGetValue(file, out var package) ? package : "";

    /// <summary>
    /// The name a source-level identifier is stored under. Declarations of the entry package keep
    /// their simple names (nothing can import it); the rest are qualified as 'package.Name'.
    /// </summary>
    private string MapName(string name) =>
        _currentPackage.Length == 0 || _currentPackage == _info.EntryPackage
            ? name
            : _currentPackage + "." + name;

    /// <summary>An identifier: a local (simple name), else a program-level name of this package.</summary>
    private SgValue LookupIdent(IdentExpr id, Env env) {
        string name = id.Name;
        string mapped = id.ResolvedName ?? MapName(name);
        if (mapped != name && _root.TryGet(mapped, out var global)) return global;
        if (env.TryGet(name, out var value)) return value;
        // a function name in a value position: the function itself (C1 first-class functions)
        if (LookupFunction(name) is { } fn) return SgValue.Function(fn);
        throw new SgRuntimeError(id.Pos, $"internal error: unresolved identifier '{name}'");
    }

    private FuncInfo? LookupFunction(string name) {
        string mapped = MapName(name);
        if (mapped != name && _info.Functions.TryGetValue(mapped, out var qualified)) return qualified;
        return _info.Functions.TryGetValue(name, out var fn) ? fn : null;
    }

    private sealed class Env {
        private readonly Dictionary<string, SgValue> _vars = new();
        private readonly Env? _parent;

        public Env(Env? parent) {
            _parent = parent;
        }

        public void Define(string name, SgValue value) => _vars[name] = value;

        public SgValue Get(string name, SourcePos pos) {
            for (var env = this; env != null; env = env._parent) {
                if (env._vars.TryGetValue(name, out var v)) return v;
            }
            throw new SgRuntimeError(pos, $"internal error: unresolved identifier '{name}'");
        }

        public bool TryGet(string name, out SgValue value) {
            for (var env = this; env != null; env = env._parent) {
                if (env._vars.TryGetValue(name, out value!)) return true;
            }
            value = SgValue.Nil;
            return false;
        }

        public void Set(string name, SgValue value, SourcePos pos) {
            for (var env = this; env != null; env = env._parent) {
                if (env._vars.ContainsKey(name)) {
                    env._vars[name] = value;
                    return;
                }
            }
            throw new SgRuntimeError(pos, $"internal error: unresolved identifier '{name}'");
        }
    }

    private sealed class BreakSignal : Exception { }

    private sealed class ContinueSignal : Exception { }

    public string CallStack => string.Join(" -> ", _frames.Select(f => f.Name));

    /// <summary>
    /// The frames that are on the stack right now, innermost first, each with the position its call
    /// was made from. A panic records this before it unwinds, so the trace is what was running.
    /// </summary>
    public List<(string Name, SourcePos Position)> Trace() {
        var trace = new List<(string Name, SourcePos Position)>();
        for (int i = _frames.Count - 1; i >= 0; i--) {
                            trace.Add((_frames[i].Name, _frames[i].CallSite));
        }
        return trace;
    }

    // ------------------------------------------------------------------ driver

    public void Run() {
        InitializeGlobals();

        if (!_info.Functions.TryGetValue("main", out var main)) {
            throw new SgRuntimeError(SourcePos.None, "no 'main' function found: Knot programs start at func main()");
        }
        if (main.ParamNames.Length != 0) {
            throw new SgRuntimeError(main.Pos, "'main' must not take parameters");
        }
        if (main.ReturnType.Kind != TypeKind.Void) {
            throw new SgRuntimeError(main.Pos, "'main' must not return a value");
        }
        CallFunction(main, Array.Empty<SgValue>(), main.Pos);

    }

    private void InitializeGlobals() {
        foreach (var g in _info.GlobalOrder) {
            Enter(g.File);
            SgValue value = g.Init != null ? Eval(g.Init, _root) : SgValue.Zero(g.Type);
            _root.Define(g.Name, value);
        }
    }

    // -------------------------------------------------------------- statements

    /// <summary>
    /// How a statement ended: normally, or by leaving the block it was written in.
    ///
    /// A 'return' used to be an exception, and an exception is not cheap - the runtime walks the
    /// stack to record a trace, which came to about five microseconds. A function call that
    /// returned therefore cost more than everything else in it put together. The same information
    /// is a value: every statement reports how it ended, and whoever ran the block decides what to
    /// do about it.
    /// </summary>
    private enum Flow { Normal, Return, Break, Continue }

    private Flow ExecBlock(BlockStmt block, Env env) {
        var scope = new Env(env);
        foreach (var stmt in block.Stmts) {
            var flow = ExecStmt(stmt, scope);
            if (flow != Flow.Normal) return flow;
        }
        return Flow.Normal;
    }

    private Flow ExecStmt(Stmt stmt, Env env) {
        Step();
        switch (stmt) {
            case BlockStmt b:
                return ExecBlock(b, env);

            case ErrorStmt:
                throw new SgRuntimeError(stmt.Pos, "internal error: a statement failed to parse");

            case LocalVarDecl v: {
                SgValue value;
                if (v.Init != null) {
                    value = Eval(v.Init, env);
                } else {
                    value = _info.Types.TryGetValue(v, out var t) ? SgValue.Zero(t) : SgValue.Nil;
                }
                env.Define(v.Name, value);
                break;
            }

            case ShortDeclStmt sd:
                env.Define(sd.Name, Eval(sd.Init, env));
                break;

            case AssignStmt a: {
                var value = Eval(a.Value, env);
                if (a.Op == "=") {
                    AssignTo(a.Target, value, env);
                    break;
                }
                // a compound assignment reads and writes the same place: the receiver expression
                // is evaluated once, so a computed property's getter and setter see one object
                ReadModifyWrite(a.Target, env, current => ApplyCompound(a.Op, current, value, a.Pos));
                break;
            }

            case IncDecStmt id: {
                ReadModifyWrite(id.Target, env, current => {
                    if (current.Kind == SgKind.Int) {
                        return SgValue.Int(id.IsIncrement ? unchecked(current.IntValue + 1) : unchecked(current.IntValue - 1));
                    }
                    if (current.Kind == SgKind.Float) {
                        return SgValue.Float(id.IsIncrement ? current.FloatValue + 1 : current.FloatValue - 1);
                    }
                    throw new SgRuntimeError(id.Pos, $"internal error: '{(id.IsIncrement ? "++" : "--")}' on a non-numeric value");
                });
                break;
            }

            case ExprStmt es:
                Eval(es.Value, env);
                break;

            case IfStmt i: {
                var cond = Eval(i.Cond, env);
                if (cond.BoolValue) {
                    return ExecBlock(i.Then, env);
                }
                if (i.Else != null) {
                    return i.Else is BlockStmt eb ? ExecBlock(eb, env) : ExecStmt(i.Else, env);
                }
                break;
            }

            case ForStmt f: {
                var loopEnv = new Env(env);
                if (f.Init != null) ExecStmt(f.Init, loopEnv);
                // Go 1.22 semantics: every iteration has its own loop variable. Only a function
                // literal can tell the difference, so the fresh scope is only paid for when one
                // appears - a hot loop stays exactly as fast as it was.
                var loopVars = LoopVariableNames(f.Init);
                bool perIteration = loopVars.Count > 0 && MayCaptureLoopVariable(f);
                while (true) {
                    if (f.Cond != null && !Eval(f.Cond, loopEnv).BoolValue) break;
                    var flow = ExecBlock(f.Body, loopEnv);
                    if (flow == Flow.Return) return Flow.Return;
                    if (flow == Flow.Break) break;
                    // Flow.Continue falls through into the post statement, which is what Go does
                    if (perIteration) loopEnv = NextIteration(env, loopEnv, loopVars, f.Pos);
                    if (f.Post != null && ExecStmt(f.Post, loopEnv) == Flow.Return) return Flow.Return;
                }
                break;
            }

            case ForRangeStmt range:
                return ExecForRange(range, env);

            case ReturnStmt r:
                _returnValue = EvalReturnValues(r, env);
                return Flow.Return;

            case DeferStmt d: {
                // callee and arguments are evaluated here and now; only the call is postponed
                var frame = _deferFrames[^1];
                if (frame == null) {
                    frame = new List<DeferredCall>();
                    _deferFrames[^1] = frame;
                }
                frame.Add(PrepareDeferred(d, env));
                break;
            }

            case MultiAssignStmt m: {
                var value = Eval(m.Value, env);
                if (value.Kind != SgKind.Tuple) {
                    throw new SgRuntimeError(m.Pos, "internal error: tuple deconstruction of a non-tuple");
                }
                var items = value.TupleItems!;
                for (int i = 0; i < m.Names.Count && i < items.Length; i++) {
                    string name = m.Names[i];
                    if (name == "_") continue;
                    if (m.IsDefine) env.Define(name, items[i]);
                    else env.Set(name, items[i], m.Pos);
                }
                break;
            }

            case BreakStmt:
                return Flow.Break;

            case ContinueStmt:
                return Flow.Continue;

            default:
                throw new SgRuntimeError(stmt.Pos, "internal error: cannot execute this statement");
        }
        return Flow.Normal;
    }

    private Flow ExecForRange(ForRangeStmt range, Env env) {
        var subject = Eval(range.Subject, env);
        // Go 1.22 semantics: every iteration declares its own key and value, so a closure made in
        // the body keeps the element it was made for. Without a literal in the body nothing can
        // observe the difference, so the fast path reuses one scope for the whole loop.
        bool perIteration = MayCaptureLoopVariable(range);
        var loopEnv = new Env(env);

        if (subject.Kind == SgKind.List) {
            var items = subject.ListValue!;
            int count = items.Count; // the length is captured once, like Go's range over a slice
            for (int i = 0; i < count; i++) {
                var iterationEnv = perIteration ? new Env(env) : loopEnv;
                if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, SgValue.Int(i));
                if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, items[i]);
                var flow = ExecBlock(range.Body, iterationEnv);
                if (flow == Flow.Break) break;
                if (flow == Flow.Return) return Flow.Return;
            }
            return Flow.Normal;
        }

        if (subject.Kind == SgKind.Map) {
            var map = subject.MapValue!;
            foreach (var key in SgValue.SortedKeys(map)) {
                var iterationEnv = perIteration ? new Env(env) : loopEnv;
                if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, key.ToValue());
                if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, map[key]);
                var flow = ExecBlock(range.Body, iterationEnv);
                if (flow == Flow.Break) break;
                if (flow == Flow.Return) return Flow.Return;
            }
            return Flow.Normal;
        }

        // 'for i := range n': n counts 0..n-1
        if (subject.Kind == SgKind.Int) {
            for (long i = 0; i < subject.IntValue; i++) {
                var iterationEnv = perIteration ? new Env(env) : loopEnv;
                if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, SgValue.Int(i));
                if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, SgValue.Int(i));
                var flow = ExecBlock(range.Body, iterationEnv);
                if (flow == Flow.Break) break;
                if (flow == Flow.Return) return Flow.Return;
            }
            return Flow.Normal;
        }

        // 'for i, ch := range s': one iteration per UTF-8 code point. The index is the byte
        // offset, and the character is a one-character string - Knot has no rune type.
        if (subject.Kind == SgKind.String) {
            string text = subject.StringValue ?? "";
            int at = 0;
            long byteOffset = 0;
            while (at < text.Length) {
                int width = char.IsHighSurrogate(text[at]) && at + 1 < text.Length ? 2 : 1;
                string character = text.Substring(at, width);
                var iterationEnv = perIteration ? new Env(env) : loopEnv;
                if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, SgValue.Int(byteOffset));
                if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, SgValue.String(character));
                at += width;
                byteOffset += Encoding.UTF8.GetByteCount(character);
                var flow = ExecBlock(range.Body, iterationEnv);
                if (flow == Flow.Break) break;
                if (flow == Flow.Return) return Flow.Return;
            }
            return Flow.Normal;
        }

        // An iterator: call Next() until it says the sequence is over. The loop needs no check for
        // a nil List or Map - a nil iterator is a nil receiver, which is an error like any other.
        if (_info.RangeIterators.TryGetValue(range, out var iterator)) {
            string subjectName = _info.Types.TryGetValue(range.Subject, out var subjectStatic)
                ? subjectStatic.Display : "value";
            if (subject.Kind == SgKind.Nil) {
                throw new SgRuntimeError(range.Pos,
                    $"nil pointer dereference: cannot call method 'Next' on a nil {subjectName}");
            }
            var obj = subject.ObjectValue!;
            if (!obj.Class.Methods.TryGetValue("Next", out var next)) {
                throw new SgRuntimeError(range.Pos, $"internal error: class '{obj.Class.Name}' has no method 'Next'");
            }
            while (true) {
                var step = CallMethod(next, obj, Array.Empty<SgValue>(), range.Pos);
                if (step.Kind != SgKind.Tuple || step.TupleItems!.Length != 2) {
                    throw new SgRuntimeError(range.Pos, "internal error: 'Next' did not return a (value, bool) tuple");
                }
                if (!step.TupleItems[1].BoolValue) break;
                var iterationEnv = perIteration ? new Env(env) : loopEnv;
                if (iterator.Destructured) {
                    var halves = step.TupleItems[0].TupleItems!;
                    if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, halves[0]);
                    if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, halves[1]);
                } else {
                    if (range.KeyName is not null and not "_") iterationEnv.Define(range.KeyName, step.TupleItems[0]);
                    if (range.ValueName is not null and not "_") iterationEnv.Define(range.ValueName, step.TupleItems[0]);
                }
                var flow = ExecBlock(range.Body, iterationEnv);
                if (flow == Flow.Break) break;
                if (flow == Flow.Return) return Flow.Return;
            }
            return Flow.Normal;
        }

        // a nil List or Map has nothing to iterate over
        return Flow.Normal;
    }

    /// <summary>
    /// Whether a loop has to give every iteration its own variables. Only a function literal can
    /// keep hold of a loop variable, so loops without one are answered once and cached - the
    /// question costs a tree walk the first time and nothing after that.
    /// </summary>
    private bool MayCaptureLoopVariable(ForRangeStmt range) {
        if (_loopMayCapture.TryGetValue(range, out bool cached)) return cached;
        bool any = AstWalk.ContainsFuncLiteral(range.Body);
        _loopMayCapture[range] = any;
        return any;
    }

    private bool MayCaptureLoopVariable(ForStmt loop) {
        if (_loopMayCapture.TryGetValue(loop, out bool cached)) return cached;
        bool any = AstWalk.ContainsFuncLiteral(loop.Body) || AstWalk.ContainsFuncLiteral(loop.Post) ||
                   AstWalk.ContainsFuncLiteral(loop.Cond);
        _loopMayCapture[loop] = any;
        return any;
    }

    /// <summary>The names the initializer of <c>for i := 0; …</c> declares for the loop itself.</summary>
    private static List<string> LoopVariableNames(Stmt? init) {
        var names = new List<string>();
        switch (init) {
            case ShortDeclStmt shortDecl when shortDecl.Name != "_":
                names.Add(shortDecl.Name);
                break;
            case MultiAssignStmt multi when multi.IsDefine:
                foreach (string name in multi.Names) {
                    if (name != "_") names.Add(name);
                }
                break;
        }
        return names;
    }

    /// <summary>
    /// The next iteration's variables: declared fresh and initialized with what this iteration
    /// ended up holding - the value the post statement then works on.
    /// </summary>
    private static Env NextIteration(Env outer, Env loopEnv, List<string> names, SourcePos pos) {
        var next = new Env(outer);
        foreach (string name in names) next.Define(name, loopEnv.Get(name, pos));
        return next;
    }

    /// <summary>Runs one iteration; false means the loop was broken out of.</summary>
    /// <summary>
    /// Reads and writes the same place: <c>p.x += 1</c>, <c>p.x++</c>. The receiver expression is
    /// evaluated once, so a computed property's getter and setter run against the same object.
    /// </summary>
    private void ReadModifyWrite(Expr target, Env env, Func<SgValue, SgValue> next) {
        if (target is SelectorExpr sel) {
            var receiver = Eval(sel.Target, env);
            if (receiver.Kind == SgKind.Nil) {
                throw new SgRuntimeError(sel.Pos, $"nil pointer dereference: cannot write property '{sel.Name}' of a nil {TypeName(sel.Target)}");
            }
            if (receiver.Kind != SgKind.Object) {
                throw new SgRuntimeError(sel.Pos, $"internal error: cannot write property '{sel.Name}' of a non-class value");
            }
            var obj = receiver.ObjectValue!;
            var current = ReadProperty(obj, sel.Name, sel.Pos);
            WriteProperty(obj, sel.Name, next(current), sel.Pos);
            return;
        }
        if (target is IndexExpr idx) {
            // the container and the indexes are evaluated once, then read, changed and written back
            var container = Eval(idx.Target, env);
            if (container.Kind == SgKind.Object) {
                var instance = container.ObjectValue!;
                var indexer = instance.Class.Indexer;
                if (indexer?.Getter == null || indexer.Setter == null) {
                    throw new SgRuntimeError(idx.Pos, $"class '{instance.Class.Name}' has no readable and writable indexer");
                }
                var indices = IndexValues(instance, idx, env);
                var updated = next(CallMethod(indexer.Getter, instance, indices, idx.Pos));
                var setArgs = new SgValue[indices.Length + 1];
                Array.Copy(indices, setArgs, indices.Length);
                setArgs[indices.Length] = updated;
                CallMethod(indexer.Setter, instance, setArgs, idx.Pos);
                return;
            }
            AssignTo(target, next(EvalIndex(idx, env)), env);
            return;
        }
        AssignTo(target, next(Eval(target, env)), env);
    }

    /// <summary>An auto-property reads its backing slot, a computed one calls its hidden getter.</summary>
    private SgValue ReadProperty(SgObject obj, string name, SourcePos pos) {
        if (!obj.Class.PropertyByName.TryGetValue(name, out var property)) {
            throw new SgRuntimeError(pos, $"internal error: class '{obj.Class.Name}' has no property '{name}'");
        }
        if (property.BackingIndex >= 0) return obj.Fields[property.BackingIndex];
        if (property.Getter == null) {
            throw new SgRuntimeError(pos, $"property '{name}' of class '{obj.Class.Name}' has no getter");
        }
        return CallMethod(property.Getter, obj, Array.Empty<SgValue>(), pos);
    }

    /// <summary>An auto-property writes its backing slot, a computed one calls its hidden setter.</summary>
    private void WriteProperty(SgObject obj, string name, SgValue value, SourcePos pos) {
        if (!obj.Class.PropertyByName.TryGetValue(name, out var property)) {
            throw new SgRuntimeError(pos, $"internal error: class '{obj.Class.Name}' has no property '{name}'");
        }
        if (property.BackingIndex >= 0) {
            obj.Fields[property.BackingIndex] = value;
            return;
        }
        if (property.Setter == null) {
            throw new SgRuntimeError(pos, $"property '{name}' of class '{obj.Class.Name}' has no setter");
        }
        CallMethod(property.Setter, obj, new[] { value }, pos);
    }

    private void AssignTo(Expr target, SgValue value, Env env) {
        switch (target) {
            case IdentExpr id:
                env.Set(id.Name, value, id.Pos);
                break;

            case SelectorExpr sel: {
                var obj = Eval(sel.Target, env);
                if (obj.Kind == SgKind.Nil) {
                    throw new SgRuntimeError(sel.Pos, $"nil pointer dereference: cannot write property '{sel.Name}' of a nil {TypeName(sel.Target)}");
                }
                if (obj.Kind != SgKind.Object) {
                    throw new SgRuntimeError(sel.Pos, $"internal error: cannot write property '{sel.Name}' of a non-class value");
                }
                WriteProperty(obj.ObjectValue!, sel.Name, value, sel.Pos);
                break;
            }

            case IndexExpr idx: {
                var container = Eval(idx.Target, env);
                // a class with an indexer: the write goes through its setter
                if (container.Kind == SgKind.Object) {
                    CallIndexer(container.ObjectValue!, idx, env, value, idx.Pos);
                    break;
                }
                if (container.Kind == SgKind.Nil && _info.Types.TryGetValue(idx.Target, out var classType) && classType.IsClass) {
                    throw new SgRuntimeError(idx.Pos, $"nil pointer dereference: cannot index a nil {classType.Display}");
                }
                var index = Eval(idx.Indices[0], env);
                if (container.Kind == SgKind.List) {
                    var items = container.ListValue!;
                    if (index.Kind != SgKind.Int) throw new SgRuntimeError(idx.Pos, "internal error: list index must be int64");
                    long i = index.IntValue;
                    if (i < 0 || i >= items.Count) {
                        throw new SgRuntimeError(idx.Pos, $"index out of range [{i}] with length {items.Count}");
                    }
                    items[(int)i] = value;
                    break;
                }
                if (container.Kind == SgKind.Map) {
                    container.MapValue![SgMapKey.Of(index, idx.Pos)] = value;
                    break;
                }
                if (container.Kind == SgKind.Nil) {
                    if (_info.Types.TryGetValue(idx.Target, out var targetType) && targetType.Kind == TypeKind.Map) {
                        throw new SgRuntimeError(idx.Pos, "assignment to entry in a nil map (create one with Map[K, V]{})");
                    }
                    throw new SgRuntimeError(idx.Pos, "index out of range: cannot assign into a nil list");
                }
                throw new SgRuntimeError(idx.Pos, $"internal error: cannot assign into {TypeWords.Describe(container.Kind)}");
            }

            default:
                throw new SgRuntimeError(target.Pos, "internal error: invalid assignment target");
        }
    }

    private SgValue ApplyCompound(string op, SgValue left, SgValue right, SourcePos pos) {
        switch (op) {
            case "+=":
                if (left.Kind == SgKind.String) return SgValue.String(left.StringValue + right.StringValue);
                if (left.Kind == SgKind.Int && right.Kind == SgKind.Int) return SgValue.Int(unchecked(left.IntValue + right.IntValue));
                return SgValue.Float(AsDouble(left, pos) + AsDouble(right, pos));
            case "-=":
                if (left.Kind == SgKind.Int && right.Kind == SgKind.Int) return SgValue.Int(unchecked(left.IntValue - right.IntValue));
                return SgValue.Float(AsDouble(left, pos) - AsDouble(right, pos));
            case "*=":
                if (left.Kind == SgKind.Int && right.Kind == SgKind.Int) return SgValue.Int(unchecked(left.IntValue * right.IntValue));
                return SgValue.Float(AsDouble(left, pos) * AsDouble(right, pos));
            case "/=":
                if (left.Kind == SgKind.Int && right.Kind == SgKind.Int) {
                    if (right.IntValue == 0) throw new SgRuntimeError(pos, "integer division by zero");
                    return SgValue.Int(left.IntValue / right.IntValue);
                }
                return SgValue.Float(AsDouble(left, pos) / AsDouble(right, pos));
            default:
                throw new SgRuntimeError(pos, $"internal error: unknown assignment operator '{op}'");
        }
    }

    // ------------------------------------------------------------- expressions

    private SgValue Eval(Expr expr, Env env) {
        var value = EvalRaw(expr, env);
        // what the node's static type asks of the value, worked out once (see PrepareAst): most
        // expressions ask for nothing, and asking should cost a field read, not a lookup
        switch (expr.Coercion) {
            case CoerceKind.Int32:
                return value.Kind switch {
                    SgKind.Float => SgValue.Int(Wrap32((long)value.FloatValue)),
                    SgKind.Int => SgValue.Int(Wrap32(value.IntValue)),
                    _ => value,
                };
            case CoerceKind.Int:
                return value.Kind == SgKind.Float ? SgValue.Int((long)value.FloatValue) : value;
            case CoerceKind.Float:
                return value.Kind == SgKind.Int ? SgValue.Float(value.IntValue) : value;
            default:
                return value;
        }
    }

    private SgValue EvalRaw(Expr expr, Env env) {
        Step();
        switch (expr) {
            case IntLit i: return SgValue.Int(i.Value);
            case FloatLit f: return SgValue.Float(f.Value);
            case RuneLit r: return SgValue.Int(r.Value);      // a code point, held as an int32
            case StringLit s: return SgValue.String(s.Value);
            case BoolLit b: return SgValue.Bool(b.Value);
            case NilLit: return SgValue.Nil;
            case ErrorExpr:
                throw new SgRuntimeError(expr.Pos, "internal error: an expression failed to parse");
            case IdentExpr id: return LookupIdent(id, env);
            case UnaryExpr u: return EvalUnary(u, env);
            case BinaryExpr b: return EvalBinary(b, env);
            case CallExpr c: return EvalCall(c, env);
            case SelectorExpr s: return EvalSelector(s, env);
            case IsExpr isExpr: return EvalIs(isExpr, env);
            case FuncLitExpr lit: return EvalFuncLiteral(lit, env);
            case ClassLitExpr cl: return EvalClassLiteral(cl, env);
            case IndexExpr idx: return EvalIndex(idx, env);
            case SliceExpr slice: return EvalSlice(slice, env);
            case ListLitExpr lit: return EvalListLiteral(lit, env);
            case MapLitExpr lit: return EvalMapLiteral(lit, env);
            case TupleLitExpr lit: return EvalTupleLiteral(lit, env);
            case ComptimeExpr ce:
                throw new SgRuntimeError(ce.Pos, "internal error: a comptime expression survived expansion");
            default:
                throw new SgRuntimeError(expr.Pos, "internal error: cannot evaluate this expression");
        }
    }

    private SgValue EvalUnary(UnaryExpr u, Env env) {
        var operand = Eval(u.Operand, env);
        if (operand.Kind == SgKind.Nil) return SgValue.Nil; // lifted negation of an empty Nullable
        if (u.Op == "!") return SgValue.Bool(!operand.BoolValue);
        if (operand.Kind == SgKind.Int) return SgValue.Int(unchecked(-operand.IntValue));
        return SgValue.Float(-operand.FloatValue);
    }

    private SgValue EvalBinary(BinaryExpr b, Env env) {
        // '??' evaluates its right side only when the left one is nil
        if (b.Op == "??") {
            var coalesceLeft = Eval(b.Left, env);
            return coalesceLeft.Kind == SgKind.Nil ? Eval(b.Right, env) : coalesceLeft;
        }
        if (b.Op == "&&") {
            var left = Eval(b.Left, env);
            return SgValue.Bool(left.BoolValue && Eval(b.Right, env).BoolValue);
        }
        if (b.Op == "||") {
            var left = Eval(b.Left, env);
            return SgValue.Bool(left.BoolValue || Eval(b.Right, env).BoolValue);
        }

        var l = Eval(b.Left, env);
        var r = Eval(b.Right, env);

        // lifted operators: an operand without a value turns arithmetic into "no value" and a
        // relational comparison into false (C# semantics). Non-nullable operands are never nil.
        if (l.Kind == SgKind.Nil || r.Kind == SgKind.Nil) {
            switch (b.Op) {
                case "==": return SgValue.Bool(l.Kind == SgKind.Nil && r.Kind == SgKind.Nil);
                case "!=": return SgValue.Bool(!(l.Kind == SgKind.Nil && r.Kind == SgKind.Nil));
                case "+":
                case "-":
                case "*":
                case "/":
                case "%":
                    return SgValue.Nil;
                case "<":
                case "<=":
                case ">":
                case ">=":
                    return SgValue.False;
            }
        }

        switch (b.Op) {
            case "+":
                if (l.Kind == SgKind.String) return SgValue.String(l.StringValue + r.StringValue);
                if (l.Kind == SgKind.Int && r.Kind == SgKind.Int) return SgValue.Int(unchecked(l.IntValue + r.IntValue));
                return SgValue.Float(AsDouble(l, b.Pos) + AsDouble(r, b.Pos));

            case "-":
                if (l.Kind == SgKind.Int && r.Kind == SgKind.Int) return SgValue.Int(unchecked(l.IntValue - r.IntValue));
                return SgValue.Float(AsDouble(l, b.Pos) - AsDouble(r, b.Pos));

            case "*":
                if (l.Kind == SgKind.Int && r.Kind == SgKind.Int) return SgValue.Int(unchecked(l.IntValue * r.IntValue));
                return SgValue.Float(AsDouble(l, b.Pos) * AsDouble(r, b.Pos));

            case "/":
                if (l.Kind == SgKind.Int && r.Kind == SgKind.Int) {
                    if (r.IntValue == 0) throw new SgRuntimeError(b.Pos, "integer division by zero");
                    return SgValue.Int(l.IntValue / r.IntValue);
                }
                return SgValue.Float(AsDouble(l, b.Pos) / AsDouble(r, b.Pos));

            case "%":
                if (r.IntValue == 0) throw new SgRuntimeError(b.Pos, "integer division by zero");
                return SgValue.Int(l.IntValue % r.IntValue);

            case "==": return SgValue.Bool(AreEqual(l, r));
            case "!=": return SgValue.Bool(!AreEqual(l, r));

            case "<":
            case "<=":
            case ">":
            case ">=": {
                int cmp = Compare(l, r, b.Pos);
                return b.Op switch {
                    "<" => SgValue.Bool(cmp < 0),
                    "<=" => SgValue.Bool(cmp <= 0),
                    ">" => SgValue.Bool(cmp > 0),
                    _ => SgValue.Bool(cmp >= 0),
                };
            }
        }
        throw new SgRuntimeError(b.Pos, $"internal error: unknown operator '{b.Op}'");
    }

    /// <summary>
    /// <c>x is T</c>. When the checker could answer it from the static type the answer is already
    /// in the result; otherwise the value's own class decides - that is the trait case.
    /// </summary>
    /// <summary>
    /// A function literal evaluates to a closure that holds the environment it was written in.
    /// Capture is by reference: the Env objects are shared, so a closure that assigns a captured
    /// variable changes the variable the enclosing function sees.
    /// </summary>
    private SgValue EvalFuncLiteral(FuncLitExpr lit, Env env) {
        if (!_info.Literals.TryGetValue(lit, out var info)) {
            throw new SgRuntimeError(lit.Pos, "internal error: a function literal was not checked");
        }
        return SgValue.Closure(info, env);
    }

    /// <summary>Runs a closure: the parameters go into a fresh scope whose parent is the capture.</summary>
    private SgValue CallClosure(SgValue closure, SgValue[] args, SourcePos callPos) {
        var fn = closure.FunctionValue!;
        var captured = (Env)closure.ClosureEnv!;
        var env = new Env(captured);
        for (int i = 0; i < fn.ParamNames.Length; i++) env.Define(fn.ParamNames[i], args[i]);
        return ExecuteBody(fn, env, callPos);
    }
    private SgValue EvalIs(IsExpr isExpr, Env env) {
        if (!_info.IsChecks.TryGetValue(isExpr, out var check)) return SgValue.Bool(false);
        if (check.Static) return SgValue.Bool(check.Result);
        return SgValue.Bool(MatchesType(Eval(isExpr.Target, env), check.Type));
    }

    private static bool MatchesType(SgValue value, SgType type) {
        switch (type.Kind) {
            case TypeKind.Int: return value.Kind == SgKind.Int;
            case TypeKind.Float: return value.Kind == SgKind.Float;
            case TypeKind.Bool: return value.Kind == SgKind.Bool;
            case TypeKind.String: return value.Kind == SgKind.String;
            case TypeKind.Class:
                return value.Kind == SgKind.Object && value.ObjectValue!.Class.Name == type.ClassName;
            case TypeKind.Trait:
                return value.Kind == SgKind.Object && value.ObjectValue!.Class.ImplOf(type.TraitName!) != null;
            default: return false;
        }
    }
    private SgValue EvalSelector(SelectorExpr sel, Env env) {
        // 'shapes.Limit': the package name is not a value, the checker recorded what it resolved to
        if (_info.PackageRefs.TryGetValue(sel, out var packageGlobal)) {
            // 'Point.new' / 'shapes.Distance' as a value is a function, everything else is a global
            if (_info.Functions.TryGetValue(packageGlobal, out var resolvedFunction)) {
                return SgValue.Function(resolvedFunction);
            }
            return _root.Get(packageGlobal, sel.Pos);
        }

        var target = Eval(sel.Target, env);

        // tuple element access: the checker recorded which element this selector means
        if (target.Kind == SgKind.Tuple) {
            if (_info.TupleIndices.TryGetValue(sel, out int tupleIndex)) {
                return target.TupleItems![tupleIndex];
            }
            throw new SgRuntimeError(sel.Pos, $"internal error: unresolved tuple element '{sel.Name}'");
        }

        // Nullable[T] members (C# aligned): a Nullable value is either nil or the inner value
        if (_info.Types.TryGetValue(sel.Target, out var targetType) && targetType.IsNullableType) {
            switch (sel.Name) {
                case "HasValue": return SgValue.Bool(target.Kind != SgKind.Nil);
                case "Value":
                    if (target.Kind == SgKind.Nil) {
                        throw new SgRuntimeError(sel.Pos, $"Nullable[{targetType.Underlying!.Display}] has no value: check '.HasValue' or use '??'");
                    }
                    return target;
            }
        }

        if (target.Kind == SgKind.Nil) {
            // '?.' starts a null-safe chain; the rest of a chain is skipped once it produced nil
            if (sel.IsNullSafe || _info.Nullable.Contains(sel)) return SgValue.Nil;
            throw new SgRuntimeError(sel.Pos, $"nil pointer dereference: cannot read property '{sel.Name}' of a nil {TypeName(sel.Target)}");
        }
        if (target.Kind != SgKind.Object) {
            throw new SgRuntimeError(sel.Pos, $"internal error: cannot read property '{sel.Name}' of a non-class value");
        }
        var obj = target.ObjectValue!;
        return ReadProperty(obj, sel.Name, sel.Pos);
    }

    private SgValue EvalClassLiteral(ClassLitExpr cl, Env env) {
        // the checker recorded which class the literal builds (its name may be package-qualified)
        string className = _info.PackageRefs.TryGetValue(cl, out var resolved) ? resolved : MapName(cl.ClassName);
        if (!_info.Classes.TryGetValue(className, out var cls)) {
            throw new SgRuntimeError(cl.Pos, $"internal error: unknown class '{className}'");
        }
        var slots = new SgValue[cls.Fields.Count];
        for (int i = 0; i < slots.Length; i++) slots[i] = SgValue.Zero(cls.Fields[i].Type);

        // computed properties are set through their setter, after the object exists
        var deferred = new List<(FuncInfo Setter, SgValue Value)>();
        int positional = 0;
        foreach (var init in cl.Inits) {
            PropertyInfo? property;
            if (init.Name != null) {
                cls.PropertyByName.TryGetValue(init.Name, out property);
            } else {
                property = null;
                if (positional < cls.Properties.Count) {
                    var candidate = cls.Properties[positional++];
                    if (candidate.BackingIndex >= 0) property = candidate;
                }
            }
            if (property == null) continue;
            var value = Eval(init.Value, env);
            if (property.BackingIndex >= 0) {
                slots[property.BackingIndex] = value;
            } else if (property.Setter != null) {
                deferred.Add((property.Setter, value));
            }
        }

        var instance = new SgObject(cls, slots);
        foreach (var (setter, value) in deferred) {
            CallMethod(setter, instance, new[] { value }, cl.Pos);
        }
        return SgValue.Object(instance);
    }

    private SgValue EvalIndex(IndexExpr idx, Env env) {
        var target = Eval(idx.Target, env);

        // a class with an indexer: its getter is a normal method
        if (target.Kind == SgKind.Object) {
            var obj = target.ObjectValue!;
            return CallIndexer(obj, idx, env, null, idx.Pos);
        }
        if (target.Kind == SgKind.Nil && _info.Types.TryGetValue(idx.Target, out var nullType) && nullType.IsClass) {
            throw new SgRuntimeError(idx.Pos, $"nil pointer dereference: cannot index a nil {nullType.Display}");
        }

        var index = Eval(idx.Indices[0], env);

        if (target.Kind == SgKind.List) {
            var items = target.ListValue!;
            if (index.Kind != SgKind.Int) throw new SgRuntimeError(idx.Pos, "internal error: list index must be int64");
            long i = index.IntValue;
            if (i < 0 || i >= items.Count) {
                throw new SgRuntimeError(idx.Pos, $"index out of range [{i}] with length {items.Count}");
            }
            return items[(int)i];
        }

        if (target.Kind == SgKind.String) {
            // s[i] is the byte at offset i, as a number: the index is a byte offset, like the one
            // a range loop over a string hands out and like len() counts
            if (index.Kind != SgKind.Int) throw new SgRuntimeError(idx.Pos, "internal error: string index must be int64");
            var bytes = Encoding.UTF8.GetBytes(target.StringValue ?? "");
            long i = index.IntValue;
            if (i < 0 || i >= bytes.Length) {
                throw new SgRuntimeError(idx.Pos, $"index out of range [{i}] with length {bytes.Length}");
            }
            return SgValue.Int(bytes[(int)i]);
        }

        if (target.Kind == SgKind.Map) {            var key = SgMapKey.Of(index, idx.Pos);
            if (target.MapValue!.TryGetValue(key, out var value)) return value;
            // a missing key reads as the zero value of the map's value type
            return _info.Types.TryGetValue(idx, out var elemType) ? SgValue.Zero(elemType) : SgValue.Nil;
        }

        if (target.Kind == SgKind.Nil) {
            // reading from a nil map yields the zero value; indexing a nil list is an error
            if (_info.Types.TryGetValue(idx.Target, out var targetType) && targetType.Kind != TypeKind.Map) {
                throw new SgRuntimeError(idx.Pos, $"index out of range: cannot index a nil {targetType.Display}");
            }
            return _info.Types.TryGetValue(idx, out var nilElem) ? SgValue.Zero(nilElem) : SgValue.Nil;
        }

        throw new SgRuntimeError(idx.Pos, $"internal error: cannot index {TypeWords.Describe(target.Kind)}");
    }

    /// <summary>
    /// <c>s[from:to]</c>: the bytes in [from, to) as a string of its own. Both ends are byte offsets
    /// and both have to fall between two characters; the C++ runtime checks the same two things and
    /// says the same words, so a bad slice fails identically on both sides.
    /// </summary>
    private SgValue EvalSlice(SliceExpr slice, Env env) {
        var target = Eval(slice.Target, env);
        if (target.Kind != SgKind.String) {
            throw new SgRuntimeError(slice.Pos, $"internal error: cannot slice {TypeWords.Describe(target.Kind)}");
        }
        var bytes = Encoding.UTF8.GetBytes(target.StringValue ?? "");
        long from = 0;
        if (slice.From != null) {
            var fromValue = Eval(slice.From, env);
            if (fromValue.Kind != SgKind.Int) throw new SgRuntimeError(slice.Pos, "internal error: a substring start must be int64");
            from = fromValue.IntValue;
        }
        long to = bytes.Length;
        if (slice.To != null) {
            var toValue = Eval(slice.To, env);
            if (toValue.Kind != SgKind.Int) throw new SgRuntimeError(slice.Pos, "internal error: a substring end must be int64");
            to = toValue.IntValue;
        }
        if (from < 0 || to > bytes.Length || from > to) {
            throw new SgRuntimeError(slice.Pos,
                $"slice bounds out of range [{from}:{to}] with length {bytes.Length}");
        }
        foreach (long offset in new[] { from, to }) {
            if (!IsByteBoundary(target.StringValue ?? "", offset)) {
                throw new SgRuntimeError(slice.Pos,
                    $"slice bounds are not on a character boundary: offset {offset} of a {bytes.Length}-byte string");
            }
        }
        return SgValue.String(Encoding.UTF8.GetString(bytes, (int)from, (int)(to - from)));
    }

    /// <summary>True when a byte offset lands on the start of a character (0 and len included).</summary>
    private static bool IsByteBoundary(string text, long offset) {
        if (offset == 0) return true;
        long at = 0;
        for (int i = 0; i < text.Length; ) {
            int width = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            at += Encoding.UTF8.GetByteCount(text.AsSpan(i, width));
            if (at == offset) return true;
            if (at > offset) return false;
            i += width;
        }
        return false;
    }

    /// <summary>
    /// Calls a class indexer: the getter for a read, the setter (with the new value as its last
    /// argument) for a write. The index expressions are evaluated once, in source order.
    /// </summary>
    private SgValue CallIndexer(SgObject obj, IndexExpr idx, Env env, SgValue? assigned, SourcePos pos) {
        var indexer = obj.Class.Indexer;
        var method = assigned == null ? indexer?.Getter : indexer?.Setter;
        if (indexer == null || method == null) {
            string what = assigned == null ? "read" : "assign";
            throw new SgRuntimeError(pos, $"class '{obj.Class.Name}' cannot be indexed: it has no indexer to {what} from");
        }
        var indices = IndexValues(obj, idx, env);
        if (assigned == null) return CallMethod(method, obj, indices, pos);

        var args = new SgValue[indices.Length + 1];
        Array.Copy(indices, args, indices.Length);
        args[indices.Length] = assigned;
        return CallMethod(method, obj, args, pos);
    }

    /// <summary>The index expressions of <c>g[i]</c> / <c>g[row, col]</c>, evaluated in order.</summary>
    private SgValue[] IndexValues(SgObject obj, IndexExpr idx, Env env) {
        int arity = obj.Class.Indexer?.Arity ?? 0;
        var values = new SgValue[Math.Min(arity, idx.Indices.Count)];
        for (int i = 0; i < values.Length; i++) values[i] = Eval(idx.Indices[i], env);
        return values;
    }

    /// <summary>Evaluates the values of a <c>return</c> statement into one value (a tuple when several).</summary>
    private SgValue EvalReturnValues(ReturnStmt r, Env env) {
        if (r.Values.Count == 0) return SgValue.Nil;
        if (r.Values.Count == 1) return Eval(r.Values[0], env);
        var items = new SgValue[r.Values.Count];
        for (int i = 0; i < items.Length; i++) items[i] = Eval(r.Values[i], env);
        return SgValue.Tuple(items);
    }

    private SgValue EvalTupleLiteral(TupleLitExpr lit, Env env) {
        if (!_info.Types.TryGetValue(lit, out var type) || !type.IsTuple) {
            throw new SgRuntimeError(lit.Pos, "internal error: tuple literal without a tuple type");
        }
        var names = type.ElementNames;
        var items = new SgValue[type.Elements!.Count];
        int positional = 0;
        foreach (var init in lit.Items) {
            int index;
            if (init.Name != null) {
                index = -1;
                for (int i = 0; names != null && i < names.Count; i++) {
                    if (names[i] == init.Name) {
                        index = i;
                        break;
                    }
                }
                if (index < 0) continue;
            } else {
                if (positional >= items.Length) continue;
                index = positional++;
            }
            items[index] = Eval(init.Value, env);
        }
        return SgValue.Tuple(items);
    }

    private SgValue EvalListLiteral(ListLitExpr lit, Env env) {
        var items = new List<SgValue>(lit.Items.Count);
        foreach (var item in lit.Items) items.Add(Eval(item, env));
        return SgValue.List(items);
    }

    private SgValue EvalMapLiteral(MapLitExpr lit, Env env) {
        var entries = new Dictionary<SgMapKey, SgValue>();
        foreach (var entry in lit.Entries) {
            var key = SgMapKey.Of(Eval(entry.Key, env), entry.Key.Pos);
            entries[key] = Eval(entry.Value, env);
        }
        return SgValue.Map(entries);
    }

    private SgValue EvalCall(CallExpr call, Env env) {
        // the function this call names, if the checker could name one: no lookup, no name
        // building, no instantiation name - the call is a table read and an argument list
        if (call.CalleeIndex >= 0) {
            return CallFunction(_callees[call.CalleeIndex], EvalArgs(call.Args, env), call.Pos);
        }
        if (call.Callee is IdentExpr id) {
            if (IsBuiltinName(id.Name)) {
                // the arguments are evaluated here, then the builtin is applied to them - which is
                // also what a 'defer println(x)' needs: the values are captured now, printed later
                return ApplyBuiltin(id.Name, EvalArgs(call.Args, env), call.Pos, call);
            }

            var direct = LookupFunction(id.Name);
            if (direct != null) {
                return CallFunction(direct, EvalArgs(call.Args, env), call.Pos);
            }

            // a static function of the class the caller belongs to, called by its bare name
            // ('new(0, 0)' inside 'Point.new'); the checker recorded which function it is
            if (_info.PackageRefs.TryGetValue(call, out var staticFunction) &&
                _info.Functions.TryGetValue(staticFunction, out var sibling)) {
                return CallFunction(sibling, EvalArgs(call.Args, env), call.Pos);
            }

            // generic function call: the checker registered the monomorphized instance under
            // its instantiation name, e.g. "First[int64]"
            if (call.TypeArgs.Count > 0) {
                string instanceName = MapName(id.Name) + "[" + string.Join(", ", call.TypeArgs.Select(t => t.ToString())) + "]";
                if (_info.Functions.TryGetValue(instanceName, out var instance)) {
                    return CallFunction(instance, EvalArgs(call.Args, env), call.Pos);
                }
                throw new SgRuntimeError(call.Pos, $"internal error: no instantiation '{instanceName}'");
            }
            // a function value in a variable: 'f(1)' where f is func(int64) int64
            var calleeValue = Eval(call.Callee, env);
            if (calleeValue.Kind == SgKind.Function) {
                return CallFunction(calleeValue.FunctionValue!, EvalArgs(call.Args, env), call.Pos);
            }
            if (calleeValue.Kind == SgKind.Closure) {
                return CallClosure(calleeValue, EvalArgs(call.Args, env), call.Pos);
            }
            if (calleeValue.Kind == SgKind.Nil) {
                throw new SgRuntimeError(call.Pos, $"nil function value: '{id.Name}' is nil");
            }
            throw new SgRuntimeError(call.Pos, $"internal error: unresolved function '{id.Name}'");
        }

        if (call.Callee is SelectorExpr sel) {
            // 'shapes.Distance(a, b)': a function of an imported package
            if (_info.PackageRefs.TryGetValue(call, out var packageFunction)) {
                if (_info.Functions.TryGetValue(packageFunction, out var imported)) {
                    return CallFunction(imported, EvalArgs(call.Args, env), call.Pos);
                }
                throw new SgRuntimeError(call.Pos, $"internal error: no function '{packageFunction}'");
            }

            var target = Eval(sel.Target, env);
            if (target.Kind == SgKind.Nil) {
                if (sel.IsNullSafe || _info.Nullable.Contains(call)) return SgValue.Nil;
                throw new SgRuntimeError(sel.Pos, $"nil pointer dereference: cannot call method '{sel.Name}' on a nil {TypeName(sel.Target)}");
            }
            if (target.Kind != SgKind.Object) {
                throw new SgRuntimeError(sel.Pos, $"internal error: cannot call method '{sel.Name}' on a non-class value");
            }
            var obj = target.ObjectValue!;
            if (!obj.Class.Methods.TryGetValue(sel.Name, out var method)) {
                throw new SgRuntimeError(sel.Pos, $"internal error: class '{obj.Class.Name}' has no method '{sel.Name}'");
            }
            return CallMethod(method, obj, EvalArgs(call.Args, env), call.Pos);
        }

        // any other callee: an expression that has to evaluate to a function value
        var anyCallee = Eval(call.Callee, env);
        if (anyCallee.Kind == SgKind.Function) {
            return CallFunction(anyCallee.FunctionValue!, EvalArgs(call.Args, env), call.Pos);
        }
        if (anyCallee.Kind == SgKind.Closure) {
            return CallClosure(anyCallee, EvalArgs(call.Args, env), call.Pos);
        }
        if (anyCallee.Kind == SgKind.Nil) {
            throw new SgRuntimeError(call.Pos, "nil function value: cannot call a nil function");
        }
        throw new SgRuntimeError(call.Pos, "internal error: expression is not callable");
    }

    /// <summary>
    /// Evaluates the arguments of a call, left to right. The array is exact: a builtin counts its
    /// arguments by its length, so a buffer with room to spare would change what println prints.
    /// </summary>
    private SgValue[] EvalArgs(List<Expr> args, Env env) {
        var values = new SgValue[args.Count];
        for (int i = 0; i < args.Count; i++) values[i] = Eval(args[i], env);
        return values;
    }

    private SgValue CallFunction(FuncInfo fn, SgValue[] args, SourcePos callPos) {
        var env = new Env(_root);
        for (int i = 0; i < fn.ParamNames.Length; i++) env.Define(fn.ParamNames[i], args[i]);
        return ExecuteBody(fn, env, callPos);
    }

    private SgValue CallMethod(FuncInfo method, SgObject self, SgValue[] args, SourcePos callPos) {
        var env = new Env(_root);
        env.Define(method.ReceiverName!, SgValue.Object(self));
        // 'this' always names the receiver inside a method (accessors rely on it)
        if (method.ReceiverName != "this") env.Define("this", SgValue.Object(self));
        for (int i = 0; i < method.ParamNames.Length; i++) env.Define(method.ParamNames[i], args[i]);
        return ExecuteBody(method, env, callPos);
    }

    private SgValue ExecuteBody(FuncInfo fn, Env env, SourcePos callPos) {
        if (_depth >= MaxDepth) {
            throw new SgRuntimeError(callPos, $"stack overflow: call depth limit of {MaxDepth} exceeded in '{fn.DisplayName}'");
        }
        _depth++;
        _frames.Add(new Frame(fn.DisplayName, callPos));
        // the package only has to be worked out when the call crossed a file: a call to a function
        // of the same file - which is nearly all of them - changes nothing
        bool switchedFile = fn.File != _currentFile;
        string savedPackage = _currentPackage;
        if (switchedFile) Enter(fn.File);
        _deferFrames.Add(null);          // a frame that defers nothing allocates nothing
        try {
            var flow = ExecBlock(fn.Decl.Body, env);
            // the value is read before the finally runs: a defer may call a function of its own,
            // and that call has a return value to carry
            return flow == Flow.Return ? _returnValue : SgValue.Nil;
        } finally {
            // Go's defer: runs on every return path - and while a panic or a runtime error unwinds,
            // which is why it lives in a finally and not next to the return
            var deferFrame = _deferFrames[^1];
            _deferFrames.RemoveAt(_deferFrames.Count - 1);
            if (deferFrame != null) RunDefers(deferFrame);
            _frames.RemoveAt(_frames.Count - 1);
            _depth--;
            if (switchedFile) _currentPackage = savedPackage;
        }
    }

    /// <summary>
    /// Works out what a <c>defer</c> statement has left to do: the callee and the arguments are
    /// evaluated now, so what is remembered is a callee that is already known plus values that are
    /// already computed. That is Go's rule, and it is why <c>defer println(x)</c> prints the value
    /// x had when the line was reached.
    /// </summary>
    private DeferredCall PrepareDeferred(DeferStmt d, Env env) {
        var call = d.Call;
        var pending = new DeferredCall { Position = call.Pos };

        if (call.Callee is IdentExpr id) {
            if (IsBuiltinName(id.Name)) {
                pending.Builtin = id.Name;
                pending.Args = EvalArgs(call.Args, env);
                return pending;
            }
            if (_info.PackageRefs.TryGetValue(call, out var resolved) &&
                _info.Functions.TryGetValue(resolved, out var recorded)) {
                pending.Function = recorded;               // a static function, or one of a package
                pending.Args = EvalArgs(call.Args, env);
                return pending;
            }
            if (LookupFunction(id.Name) is { } direct) {
                pending.Function = direct;
                pending.Args = EvalArgs(call.Args, env);
                return pending;
            }
            if (call.TypeArgs.Count > 0) {
                string instanceName = MapName(id.Name) + "[" + string.Join(", ", call.TypeArgs.Select(t => t.ToString())) + "]";
                if (_info.Functions.TryGetValue(instanceName, out var instance)) {
                    pending.Function = instance;
                    pending.Args = EvalArgs(call.Args, env);
                    return pending;
                }
            }
        } else if (call.Callee is SelectorExpr sel) {
            if (_info.PackageRefs.TryGetValue(call, out var resolvedPackage) &&
                _info.Functions.TryGetValue(resolvedPackage, out var packageFunction)) {
                pending.Function = packageFunction;
                pending.Args = EvalArgs(call.Args, env);
                return pending;
            }
            var receiver = Eval(sel.Target, env);
            if (receiver.Kind == SgKind.Nil) {
                throw new SgRuntimeError(sel.Pos, $"nil pointer dereference: cannot call method '{sel.Name}' on a nil {TypeName(sel.Target)}");
            }
            if (receiver.Kind == SgKind.Object &&
                receiver.ObjectValue!.Class.Methods.TryGetValue(sel.Name, out var method)) {
                pending.Method = method;
                var tail = EvalArgs(call.Args, env);
                var withReceiver = new SgValue[tail.Length + 1];
                withReceiver[0] = receiver;
                Array.Copy(tail, 0, withReceiver, 1, tail.Length);
                pending.Args = withReceiver;
                return pending;
            }
        }

        // anything else is a function value: evaluate it now, call it later
        pending.Callee = Eval(call.Callee, env);
        pending.Args = EvalArgs(call.Args, env);
        return pending;
    }

    /// <summary>Runs the deferred calls of one frame, last written first. A defer that panics wins.</summary>
    private void RunDefers(List<DeferredCall> frameDefers) {
        for (int i = frameDefers.Count - 1; i >= 0; i--) {
            var pending = frameDefers[i];
            if (pending.Builtin != null) {
                ApplyBuiltin(pending.Builtin, pending.Args, pending.Position);
            } else if (pending.Function != null) {
                CallFunction(pending.Function, pending.Args, pending.Position);
            } else if (pending.Method != null) {
                var receiver = pending.Args[0];
                var rest = new SgValue[pending.Args.Length - 1];
                Array.Copy(pending.Args, 1, rest, 0, rest.Length);
                CallMethod(pending.Method, receiver.ObjectValue!, rest, pending.Position);
            } else if (pending.Callee.Kind == SgKind.Closure) {
                CallClosure(pending.Callee, pending.Args, pending.Position);
            } else if (pending.Callee.Kind == SgKind.Function) {
                CallFunction(pending.Callee.FunctionValue!, pending.Args, pending.Position);
            } else {
                throw new SgRuntimeError(pending.Position, "nil function value: the deferred call has no function");
            }
        }
    }

    // ---------------------------------------------------------------- builtins

    /// <summary>The names the interpreter handles itself, before any function of the program.</summary>
    private static bool IsBuiltinName(string name) => name is "print" or "println" or "len" or "str" or
        "panic" or "append" or "has" or "delete" or "keys" or "values" or
        "int64" or "int32" or "float64" or "string" or "bool" or "parseFloat";

    /// <summary>
    /// Applies a builtin to arguments that have already been evaluated. Keeping the two steps
    /// separate is what lets <c>defer println(x)</c> evaluate <c>x</c> now and print it later.
    /// </summary>
    private SgValue ApplyBuiltin(string name, SgValue[] args, SourcePos pos, CallExpr? call = null) {
        switch (name) {
            case "print":
            case "println": {
                var sb = new StringBuilder();
                for (int i = 0; i < args.Length; i++) {
                    if (i > 0 && name == "println") sb.Append(' ');
                    sb.Append(args[i].Display());
                }
                if (name == "println") sb.Append('\n');
                _out.Write(sb.ToString());
                return SgValue.Nil;
            }

            case "len": {
                var target = args[0];
                switch (target.Kind) {
                    // a string is UTF-8: len is the number of bytes, which is also the unit the
                // index of 'for i, ch := range s' is in. (A .NET string counts UTF-16 code
                // units, which would be a different number for anything non-ASCII.)
                case SgKind.String: return SgValue.Int(Encoding.UTF8.GetByteCount(target.StringValue!));
                    case SgKind.List: return SgValue.Int(target.ListValue!.Count);
                    case SgKind.Map: return SgValue.Int(target.MapValue!.Count);
                    case SgKind.Nil: return SgValue.Int(0);
                    default: throw new SgRuntimeError(pos, $"internal error: len on {TypeWords.Describe(target.Kind)}");
                }
            }

            case "str":
                return SgValue.String(args[0].Display());

            case "parseFloat": {
                // The one native step of strconv.ParseFloat: the text has already been checked to
                // be a plain decimal number, so this is an ordinary correctly rounded parse - the
                // same thing the C++ side gets from strtod, and therefore the same value.
                string text = args[0].StringValue ?? "";
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) {
                    throw new SgRuntimeError(pos, $"internal error: parseFloat cannot read '{text}'");
                }
                return SgValue.Float(value);
            }

            case "panic":
                // the trace is taken now: by the time the exception reaches the top, the frames
                // have been unwound
                throw new SgPanic(pos, args[0].Display(), Trace());

            case "append": {
                var list = args[0];
                var value = args[1];
                if (list.Kind == SgKind.Nil) {
                    // appending to a nil list creates one
                    return SgValue.List(new List<SgValue> { value });
                }
                if (list.Kind != SgKind.List) {
                    throw new SgRuntimeError(pos, "internal error: append expects a List");
                }
                list.ListValue!.Add(value);
                return list;
            }

            case "has": {
                var map = args[0];
                var key = SgMapKey.Of(args[1], pos);
                if (map.Kind == SgKind.Nil) return SgValue.False;
                if (map.Kind != SgKind.Map) throw new SgRuntimeError(pos, "internal error: has expects a Map");
                return SgValue.Bool(map.MapValue!.ContainsKey(key));
            }

            case "delete": {
                var map = args[0];
                var key = SgMapKey.Of(args[1], pos);
                if (map.Kind == SgKind.Nil) return SgValue.Nil;
                if (map.Kind != SgKind.Map) throw new SgRuntimeError(pos, "internal error: delete expects a Map");
                map.MapValue!.Remove(key);
                return SgValue.Nil;
            }

            case "keys":
            case "values": {
                var map = args[0];
                var items = new List<SgValue>();
                if (map.Kind == SgKind.Map) {
                    foreach (var key in SgValue.SortedKeys(map.MapValue!)) {
                        items.Add(name == "keys" ? key.ToValue() : map.MapValue![key]);
                    }
                } else if (map.Kind != SgKind.Nil) {
                    throw new SgRuntimeError(pos, $"internal error: {name} expects a Map");
                }
                return SgValue.List(items);
            }
        }

        if (name is "int64" or "int32" or "float64" or "string" or "bool") {
            // The conversion itself is performed by the type recorded on this call node.
            return args[0];
        }
        throw new SgRuntimeError(pos, $"internal error: unknown builtin '{name}'");
    }

    // ---------------------------------------------------------------- helpers

    private void Step() {
        Steps++;
        if (Steps > MaxSteps) {
            throw new SgRuntimeError(SourcePos.None, $"execution step limit of {MaxSteps} exceeded (infinite loop?)");
        }
    }

    private string TypeName(Expr target) {
        return _info.Types.TryGetValue(target, out var t) ? t.Display : "value";
    }

    /// <summary>Keeps only the low 32 bits, sign-extended - what an int32 operation does.</summary>
    private static long Wrap32(long value) => (int)(uint)value;

    private static double AsDouble(SgValue v, SourcePos pos) {
        return v.Kind switch {
            SgKind.Int => v.IntValue,
            SgKind.Float => v.FloatValue,
            _ => throw new SgRuntimeError(pos, "internal error: numeric operand expected"),
        };
    }

    private static bool AreEqual(SgValue a, SgValue b) {
        if (a.Kind == SgKind.Nil || b.Kind == SgKind.Nil) return a.Kind == b.Kind;
        switch (a.Kind) {
            case SgKind.Int:
                if (b.Kind == SgKind.Int) return a.IntValue == b.IntValue;
                if (b.Kind == SgKind.Float) return a.IntValue == b.FloatValue;
                return false;
            case SgKind.Float:
                if (b.Kind == SgKind.Float) return a.FloatValue == b.FloatValue;
                if (b.Kind == SgKind.Int) return a.FloatValue == b.IntValue;
                return false;
            case SgKind.Bool:
                return b.Kind == SgKind.Bool && a.BoolValue == b.BoolValue;
            case SgKind.String:
                return b.Kind == SgKind.String && a.StringValue == b.StringValue;
            case SgKind.Object:
                // Reference identity: two class variables are == only when they point at the same object.
                return ReferenceEquals(a.ObjectValue, b.ObjectValue);
            case SgKind.List:
                return ReferenceEquals(a.ListValue, b.ListValue);
            case SgKind.Map:
                return ReferenceEquals(a.MapValue, b.MapValue);
            case SgKind.Function:
                // two function values are equal when they name the same function
                return ReferenceEquals(a.FunctionValue, b.FunctionValue);
            case SgKind.Closure:
                // a closure is only equal to the same closure: same literal, same captured scope
                return ReferenceEquals(a.FunctionValue, b.FunctionValue) &&
                       ReferenceEquals(a.ClosureEnv, b.ClosureEnv);
            case SgKind.Tuple: {
                // tuples are values: compared element by element (like C# ValueTuple)
                if (b.Kind != SgKind.Tuple) return false;
                var x = a.TupleItems!;
                var y = b.TupleItems!;
                if (x.Length != y.Length) return false;
                for (int i = 0; i < x.Length; i++) {
                    if (!AreEqual(x[i], y[i])) return false;
                }
                return true;
            }
        }
        return false;
    }

    private static int Compare(SgValue a, SgValue b, SourcePos pos) {
        if (a.Kind == SgKind.String && b.Kind == SgKind.String) {
            return string.CompareOrdinal(a.StringValue, b.StringValue);
        }
        if (a.Kind == SgKind.Int && b.Kind == SgKind.Int) {
            return a.IntValue.CompareTo(b.IntValue);
        }
        return AsDouble(a, pos).CompareTo(AsDouble(b, pos));
    }
}
