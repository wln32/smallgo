using SmallGo.Diagnostics;
using SmallGo.Syntax;

namespace SmallGo.Semantics;

/// <summary>
/// Name resolution and type checking for SmallGo v1. Every expression node gets a resolved
/// type in <see cref="CheckResult.Types"/>; untyped constants are "pinned" to a concrete type
/// by the context that consumes them, which is what the interpreter later uses to coerce.
/// </summary>
public sealed class Checker {
    private readonly DiagnosticBag _diags;
    private readonly CheckResult _result = new();
    private readonly List<ParsedFile> _files;

    private Scope _scope = new Scope(null);
    private ClassInfo? _currentClass;
    private FuncInfo? _currentFunction;
    private string _currentFile = "";
    private int _loopDepth;

    private Checker(List<ParsedFile> files, DiagnosticBag diags) {
        _files = files;
        _diags = diags;
    }

    public static CheckResult Check(List<ParsedFile> files, DiagnosticBag diags) {
        var checker = new Checker(files, diags);
        checker.Run();
        return checker._result;
    }

    private void Run() {
        CollectClasses();
        CollectFunctions();
        RegisterGlobals();
        CheckGlobalInitializers();
        CheckFunctionBodies();
    }

    // ------------------------------------------------------------------ scope

    private sealed class LocalInfo {
        public readonly SgType Type;
        public readonly bool IsConst;

        public LocalInfo(SgType type, bool isConst) {
            Type = type;
            IsConst = isConst;
        }
    }

    private sealed class Scope {
        private readonly Dictionary<string, LocalInfo> _vars = new();
        private readonly Scope? _parent;

        public Scope(Scope? parent) {
            _parent = parent;
        }

        public LocalInfo? Lookup(string name) {
            for (var s = this; s != null; s = s._parent) {
                if (s._vars.TryGetValue(name, out var info)) return info;
            }
            return null;
        }

        public bool Define(string name, SgType type, bool isConst) {
            if (_vars.ContainsKey(name)) return false;
            _vars[name] = new LocalInfo(type, isConst);
            return true;
        }
    }

    // ------------------------------------------------------------- collection

    private void Error(SourcePos pos, string message) => _diags.Error(pos, message);

    private SgType ResolveType(TypeRef type) {
        switch (type.Name) {
            case "int64": return Scalar(type, SgType.Int);
            case "float64": return Scalar(type, SgType.Float);
            case "bool": return Scalar(type, SgType.Bool);
            case "string": return Scalar(type, SgType.String);

            case "List": {
                if (type.Args.Count != 1) {
                    Error(type.Pos, "'List' needs exactly one type argument, e.g. List[int64]");
                    return SgType.Error;
                }
                return SgType.ListOf(ResolveType(type.Args[0]));
            }

            case "Map": {
                if (type.Args.Count != 2) {
                    Error(type.Pos, "'Map' needs exactly two type arguments, e.g. Map[string, int64]");
                    return SgType.Error;
                }
                var key = ResolveType(type.Args[0]);
                var value = ResolveType(type.Args[1]);
                if (key.Kind != TypeKind.Error && key.Kind is not (TypeKind.Int or TypeKind.String or TypeKind.Bool)) {
                    Error(type.Args[0].Pos, $"map keys must be int64, string or bool, got {key.Display}");
                    return SgType.Error;
                }
                return SgType.MapOf(key, value);
            }
        }

        if (_result.Classes.ContainsKey(type.Name)) {
            if (type.Args.Count > 0) {
                Error(type.Pos, $"'{type.Name}' takes no type arguments (generic classes are not supported yet)");
                return SgType.Error;
            }
            return SgType.Class(type.Name);
        }

        Error(type.Pos, $"unknown type '{type}' (SmallGo has int64, float64, bool, string, List[T], Map[K, V] and classes)");
        return SgType.Error;
    }

    private SgType Scalar(TypeRef type, SgType scalar) {
        if (type.Args.Count > 0) Error(type.Pos, $"type '{type.Name}' does not take type arguments");
        return scalar;
    }

    private static bool IsTypeName(string name) =>
        name is "int64" or "float64" or "bool" or "string";

    private void CollectClasses() {
        foreach (var file in _files) {
            foreach (var decl in file.Program.Decls) {
                if (decl is not ClassDecl cls) continue;
                if (cls.IsGeneric) {
                    Error(cls.Pos, $"generic classes are not implemented yet ('{cls.Name}[...]')");
                    continue;
                }
                if (cls.Where.Count > 0) {
                    Error(cls.Pos, "'where' clauses are not implemented yet");
                    continue;
                }
                if (_result.Classes.ContainsKey(cls.Name)) {
                    Error(cls.Pos, $"class '{cls.Name}' is already declared at {_result.Classes[cls.Name].Pos}");
                    continue;
                }
                var info = new ClassInfo(cls.Name, cls.IsPublic, cls.File, cls.Pos);
                _result.Classes[cls.Name] = info;
                _result.ClassOrder.Add(info);
            }
        }

        foreach (var file in _files) {
            foreach (var decl in file.Program.Decls) {
                if (decl is not ClassDecl cls) continue;
                if (!_result.Classes.TryGetValue(cls.Name, out var info)) continue;
                if (info.Pos.File != cls.Pos.File || info.Pos.Offset != cls.Pos.Offset) continue;
                int index = 0;
                foreach (var field in cls.Fields) {
                    var type = ResolveType(field.Type);
                    if (info.FieldByName.ContainsKey(field.Name)) {
                        Error(field.Pos, $"class '{cls.Name}' already has a field named '{field.Name}'");
                        continue;
                    }
                    var fi = new FieldInfo(field.Name, type, field.IsPublic, index++, field.Pos);
                    info.Fields.Add(fi);
                    info.FieldByName[field.Name] = fi;
                }
            }
        }
    }

    private void CollectFunctions() {
        foreach (var file in _files) {
            foreach (var decl in file.Program.Decls) {
                if (decl is not FuncDecl fn) continue;

                var info = new FuncInfo(fn.Name, fn.IsPublic, fn.File, fn.Pos, fn);

                if (fn.IsGeneric) {
                    Error(fn.Pos, $"generic functions are not implemented yet ('{fn.Name}[...]')");
                    continue;
                }
                if (fn.Where.Count > 0) {
                    Error(fn.Pos, "'where' clauses are not implemented yet");
                    continue;
                }
                if (fn.Receiver != null && fn.Receiver.Type.Args.Count > 0) {
                    Error(fn.Receiver.Pos, $"methods of generic classes are not implemented yet ('{fn.Receiver.Type}')");
                    continue;
                }

                var paramTypes = new List<SgType>();
                info.ParamNames = fn.Params.Select(p => p.Name).ToArray();
                var seen = new HashSet<string>();
                foreach (var p in fn.Params) {
                    if (!seen.Add(p.Name)) Error(p.Pos, $"duplicate parameter '{p.Name}'");
                    paramTypes.Add(ResolveType(p.Type));
                }
                info.ParamTypes = paramTypes.ToArray();
                info.ReturnType = fn.ReturnType == null ? SgType.Void : ResolveType(fn.ReturnType);

                if (fn.Receiver == null) {
                    if (_result.Functions.ContainsKey(fn.Name)) {
                        Error(fn.Pos, $"function '{fn.Name}' is already declared at {_result.Functions[fn.Name].Pos}");
                        continue;
                    }
                    if (_result.Classes.ContainsKey(fn.Name)) {
                        Error(fn.Pos, $"'{fn.Name}' is already declared as a class");
                        continue;
                    }
                    _result.Functions[fn.Name] = info;
                    continue;
                }

                if (fn.Receiver.Type.Args.Count > 0 || !_result.Classes.TryGetValue(fn.Receiver.Type.Name, out var owner)) {
                    Error(fn.Receiver.Pos, $"unknown receiver type '{fn.Receiver.Type}' (methods must be declared on a class)");
                    continue;
                }
                if (owner.FieldByName.ContainsKey(fn.Name)) {
                    Error(fn.Pos, $"class '{owner.Name}' already has a field named '{fn.Name}'");
                    continue;
                }
                if (owner.Methods.ContainsKey(fn.Name)) {
                    Error(fn.Pos, $"class '{owner.Name}' already has a method named '{fn.Name}' at {owner.Methods[fn.Name].Pos}");
                    continue;
                }
                if (seen.Contains(fn.Receiver.Name)) {
                    Error(fn.Receiver.Pos, $"receiver '{fn.Receiver.Name}' collides with a parameter name");
                }
                info.Owner = owner;
                info.ReceiverType = SgType.Class(owner.Name);
                owner.Methods[fn.Name] = info;
                owner.MethodOrder.Add(info);
                _result.Methods.Add(info);
            }
        }
    }

    private void RegisterGlobals() {
        foreach (var file in _files) {
            foreach (var decl in file.Program.Decls) {
                if (decl is not ValueDecl vd) continue;
                if (_result.Globals.ContainsKey(vd.Name)) {
                    Error(vd.Pos, $"'{vd.Name}' is already declared at {_result.Globals[vd.Name].Pos}");
                    continue;
                }
                if (_result.Functions.ContainsKey(vd.Name) || _result.Classes.ContainsKey(vd.Name)) {
                    Error(vd.Pos, $"'{vd.Name}' is already declared as a {(vd.IsConst ? "constant" : "variable")} name that collides with another declaration");
                    continue;
                }
                var info = new VarInfo(vd.Name, vd.IsPublic, vd.IsConst, vd.File, vd.Pos, vd.Type, vd.Init);
                _result.Globals[vd.Name] = info;
                _result.GlobalOrder.Add(info);
            }
        }
    }

    // --------------------------------------------------------- global checking

    private void CheckGlobalInitializers() {
        foreach (var info in _result.GlobalOrder) {
            _currentFile = info.File;
            _currentClass = null;
            _currentFunction = null;
            _scope = new Scope(null);

            SgType? declared = null;
            if (info.DeclaredType != null) declared = ResolveType(info.DeclaredType);

            if (info.Init != null) {
                var initType = CheckExpr(info.Init);
                if (declared != null) {
                    Pin(info.Init, declared, info.Init.Pos, $"the initializer of '{info.Name}'");
                    info.Type = declared;
                } else if (info.IsConst) {
                    info.Type = initType;
                } else {
                    info.Type = Default(info.Init, initType);
                }
            } else if (declared != null) {
                info.Type = declared;
            } else {
                Error(info.Pos, $"'{info.Name}' needs a type or an initial value");
                info.Type = SgType.Error;
            }
            info.Checked = true;
        }
    }

    private void CheckFunctionBodies() {
        foreach (var fn in _result.Functions.Values) CheckFunctionBody(fn);
        foreach (var m in _result.Methods) CheckFunctionBody(m);
    }

    private void CheckFunctionBody(FuncInfo fn) {
        _currentFile = fn.File;
        _currentClass = fn.Owner;
        _currentFunction = fn;
        _loopDepth = 0;
        _scope = new Scope(null);

        if (fn.Decl.Receiver != null) {
            _scope.Define(fn.Decl.Receiver.Name, fn.ReceiverType ?? SgType.Error, isConst: false);
        }
        for (int i = 0; i < fn.ParamNames.Length; i++) {
            _scope.Define(fn.ParamNames[i], fn.ParamTypes[i], isConst: false);
        }

        CheckStmt(fn.Decl.Body);

        if (fn.ReturnType.Kind != TypeKind.Void && fn.ReturnType.Kind != TypeKind.Error &&
            !DefinitelyReturns(fn.Decl.Body)) {
            Error(fn.Pos, $"'{(fn.IsMethod ? fn.DisplayName : fn.Name)}' must end with a return statement (return type is {fn.ReturnType.Display})");
        }

        _currentFunction = null;
        _currentClass = null;
    }

    private static bool DefinitelyReturns(Stmt? s) {
        switch (s) {
            case null: return false;
            case ReturnStmt: return true;
            case BlockStmt b: return b.Stmts.Count > 0 && DefinitelyReturns(b.Stmts[^1]);
            case IfStmt i: return i.Else != null && DefinitelyReturns(i.Then) && DefinitelyReturns(i.Else);
            default: return false;
        }
    }

    // ------------------------------------------------------------- statements

    private void CheckStmt(Stmt stmt) {
        switch (stmt) {
            case BlockStmt block: {
                var saved = _scope;
                _scope = new Scope(saved);
                foreach (var s in block.Stmts) CheckStmt(s);
                _scope = saved;
                break;
            }

            case LocalVarDecl v: {
                SgType? declared = null;
                if (v.Type != null) declared = ResolveType(v.Type);
                if (v.Init != null) {
                    var initType = CheckExpr(v.Init);
                    if (declared != null) {
                        Pin(v.Init, declared, v.Init.Pos, $"the initializer of '{v.Name}'");
                    } else if (v.IsConst) {
                        declared = initType;
                    } else {
                        declared = Default(v.Init, initType);
                    }
                } else if (declared == null) {
                    Error(v.Pos, $"'{v.Name}' needs a type or an initial value");
                }
                var type = declared ?? SgType.Error;
                if (!_scope.Define(v.Name, type, v.IsConst)) {
                    Error(v.Pos, $"'{v.Name}' is already declared in this block");
                }
                _result.Types[v] = type;
                break;
            }

            case ShortDeclStmt sd: {
                var initType = CheckExpr(sd.Init);
                var type = Default(sd.Init, initType);
                if (!_scope.Define(sd.Name, type, isConst: false)) {
                    Error(sd.Pos, $"'{sd.Name}' is already declared in this block");
                }
                _result.Types[sd] = type;
                break;
            }

            case AssignStmt a:
                CheckAssign(a);
                break;

            case IncDecStmt id: {
                var targetType = CheckAssignTarget(id.Target);
                if (targetType.Kind != TypeKind.Error && !targetType.IsNumeric) {
                    Error(id.Pos, $"operator '{(id.IsIncrement ? "++" : "--")}' is not defined for type {targetType.Display}");
                }
                _result.Types[id] = targetType;
                break;
            }

            case ExprStmt es: {
                CheckExpr(es.Value);
                if (es.Value is not CallExpr) {
                    Error(es.Pos, "expression statements must be function or method calls in SmallGo");
                }
                break;
            }

            case IfStmt i: {
                CheckExpr(i.Cond);
                Pin(i.Cond, SgType.Bool, i.Cond.Pos, "the condition of an if statement");
                CheckStmt(i.Then);
                if (i.Else != null) CheckStmt(i.Else);
                break;
            }

            case ForStmt f: {
                var saved = _scope;
                _scope = new Scope(saved);
                if (f.Init != null) CheckStmt(f.Init);
                if (f.Cond != null) {
                    CheckExpr(f.Cond);
                    Pin(f.Cond, SgType.Bool, f.Cond.Pos, "the condition of a for statement");
                }
                if (f.Post != null) CheckStmt(f.Post);
                _loopDepth++;
                CheckStmt(f.Body);
                _loopDepth--;
                _scope = saved;
                break;
            }

            case ReturnStmt r: {
                var fn = _currentFunction;
                if (fn == null) {
                    Error(r.Pos, "'return' outside of a function");
                    break;
                }
                if (r.Value == null) {
                    if (fn.ReturnType.Kind is not (TypeKind.Void or TypeKind.Error)) {
                        Error(r.Pos, $"missing return value: '{fn.DisplayName}' returns {fn.ReturnType.Display}");
                    }
                } else if (fn.ReturnType.Kind == TypeKind.Void) {
                    Error(r.Pos, $"'{fn.DisplayName}' has no return value, but 'return' was given one");
                } else if (fn.ReturnType.Kind != TypeKind.Error) {
                    CheckExpr(r.Value);
                    Pin(r.Value, fn.ReturnType, r.Value.Pos, $"the return value of '{fn.DisplayName}'");
                } else {
                    CheckExpr(r.Value);
                }
                break;
            }

            case BreakStmt b:
                if (_loopDepth == 0) Error(b.Pos, "'break' outside of a for loop");
                break;

            case ContinueStmt c:
                if (_loopDepth == 0) Error(c.Pos, "'continue' outside of a for loop");
                break;

            default:
                Error(stmt.Pos, "internal error: unhandled statement kind");
                break;
        }
    }

    private void CheckAssign(AssignStmt a) {
        var targetType = CheckAssignTarget(a.Target);
        var valueType = CheckExpr(a.Value);
        if (targetType.Kind == TypeKind.Error || valueType.Kind == TypeKind.Error) {
            _result.Types[a] = targetType;
            return;
        }
        if (a.Op == "=") {
            Pin(a.Value, targetType, a.Value.Pos, "this assignment");
        } else if (targetType.Kind == TypeKind.String) {
            Pin(a.Value, SgType.String, a.Value.Pos, "this assignment");
        } else if (targetType.IsNumeric) {
            if (!UnifyNumeric(targetType, valueType, out _, out _, out var pr)) {
                Error(a.Pos, $"invalid operation: {targetType.Display} {a.Op} {valueType.Display}");
            } else {
                Pin(a.Value, pr, a.Value.Pos, "this assignment");
            }
        } else {
            Error(a.Pos, $"invalid operation: {targetType.Display} {a.Op} {valueType.Display}");
        }
        _result.Types[a] = targetType;
    }

    private SgType CheckAssignTarget(Expr target) {
        switch (target) {
            case IdentExpr id: {
                var local = _scope.Lookup(id.Name);
                if (local != null) {
                    if (local.IsConst) Error(id.Pos, $"cannot assign to constant '{id.Name}'");
                    _result.Types[id] = local.Type;
                    return local.Type;
                }
                if (_result.Globals.TryGetValue(id.Name, out var g)) {
                    if (g.IsConst) Error(id.Pos, $"cannot assign to constant '{id.Name}'");
                    CheckGlobalVisibility(g, id.Pos);
                    _result.Types[id] = g.Type;
                    return g.Type;
                }
                Error(id.Pos, $"undefined: {id.Name}");
                return SgType.Error;
            }
            case SelectorExpr sel: {
                var t = CheckExpr(sel);
                if (t.Kind == TypeKind.Error) return SgType.Error;
                return t;
            }
            case IndexExpr idx: {
                // xs[i] = v and m[k] = v: the element type is what gets assigned
                return CheckIndex(idx);
            }
            default:
                Error(target.Pos, "cannot assign to this expression");
                return SgType.Error;
        }
    }

    private void CheckGlobalVisibility(VarInfo g, SourcePos usePos) {
        if (!g.Checked) {
            Error(usePos, $"'{g.Name}' must be declared before it is used (top-level declarations are initialized in source order)");
            return;
        }
        if (!g.IsPublic && g.File != _currentFile) {
            Error(usePos, $"'{g.Name}' is private to {g.File}");
        }
    }

    // ------------------------------------------------------------ expressions

    private SgType Set(Expr e, SgType t) {
        _result.Types[e] = t;
        return t;
    }

    private SgType CheckExpr(Expr e) {
        var t = CheckExprCore(e);
        _result.Types[e] = t;
        return t;
    }

    private SgType CheckExprCore(Expr e) {
        switch (e) {
            case IntLit: return SgType.UntypedInt;
            case FloatLit: return SgType.UntypedFloat;
            case StringLit: return SgType.String;
            case BoolLit: return SgType.Bool;
            case NilLit: return SgType.Nil;
            case IdentExpr id: return CheckIdent(id);
            case UnaryExpr u: return CheckUnary(u);
            case BinaryExpr b: return CheckBinary(b);
            case CallExpr c: return CheckCall(c);
            case SelectorExpr s: return CheckSelector(s);
            case ClassLitExpr cl: return CheckClassLiteral(cl);
            case IndexExpr idx: return CheckIndex(idx);
            case ListLitExpr lit: return CheckListLiteral(lit);
            case MapLitExpr lit: return CheckMapLiteral(lit);
            case ComptimeExpr ce:
                Error(ce.Pos, "internal error: a comptime expression survived expansion");
                return SgType.Error;
            default:
                Error(e.Pos, "internal error: unhandled expression kind");
                return SgType.Error;
        }
    }

    private SgType CheckIdent(IdentExpr id) {
        var local = _scope.Lookup(id.Name);
        if (local != null) return local.Type;

        if (_result.Globals.TryGetValue(id.Name, out var g)) {
            CheckGlobalVisibility(g, id.Pos);
            return g.Type;
        }
        if (_result.Functions.ContainsKey(id.Name)) {
            Error(id.Pos, $"function '{id.Name}' cannot be used as a value in SmallGo v1; call it instead");
            return SgType.Error;
        }
        if (_result.Classes.ContainsKey(id.Name)) {
            Error(id.Pos, $"class '{id.Name}' is not a value; construct one with '{id.Name}{{...}}'");
            return SgType.Error;
        }
        if (IsTypeName(id.Name)) {
            Error(id.Pos, $"type '{id.Name}' is not a value");
            return SgType.Error;
        }
        if (id.Name is "List" or "Map") {
            string example = id.Name == "List" ? "List[int64]{}" : "Map[string, int64]{}";
            Error(id.Pos, $"'{id.Name}' is a type, not a value; build one with a literal like {example}");
            return SgType.Error;
        }
        Error(id.Pos, $"undefined: {id.Name}");
        return SgType.Error;
    }

    private SgType CheckUnary(UnaryExpr u) {
        var t = CheckExpr(u.Operand);
        if (t.Kind == TypeKind.Error) return SgType.Error;
        if (u.Op == "!") {
            Pin(u.Operand, SgType.Bool, u.Operand.Pos, "the operand of '!'");
            return SgType.Bool;
        }
        if (t.IsNumeric) return t;
        Error(u.Pos, $"invalid operation: -{t.Display}");
        return SgType.Error;
    }

    private SgType CheckBinary(BinaryExpr b) {
        var lt = CheckExpr(b.Left);
        var rt = CheckExpr(b.Right);
        if (lt.Kind == TypeKind.Error || rt.Kind == TypeKind.Error) return SgType.Error;

        switch (b.Op) {
            case "&&":
            case "||":
                Pin(b.Left, SgType.Bool, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, SgType.Bool, b.Right.Pos, $"the right operand of '{b.Op}'");
                return SgType.Bool;

            case "+":
                if (lt.Kind == TypeKind.String || rt.Kind == TypeKind.String) {
                    if (lt.Kind != TypeKind.String || rt.Kind != TypeKind.String) {
                        Error(b.Pos, $"invalid operation: {lt.Display} + {rt.Display}");
                        return SgType.Error;
                    }
                    return SgType.String;
                }
                goto case "-";

            case "-":
            case "*":
            case "/":
            case "%": {
                if (!UnifyNumeric(lt, rt, out var result, out var pl, out var pr)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return SgType.Error;
                }
                if (b.Op == "%" && result.Kind is TypeKind.Float or TypeKind.UntypedFloat) {
                    Error(b.Pos, "operator % requires int64 operands");
                    return SgType.Error;
                }
                Pin(b.Left, pl, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, pr, b.Right.Pos, $"the right operand of '{b.Op}'");
                return result;
            }

            case "<":
            case "<=":
            case ">":
            case ">=": {
                if (lt.Kind == TypeKind.String || rt.Kind == TypeKind.String) {
                    if (lt.Kind != TypeKind.String || rt.Kind != TypeKind.String) {
                        Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                        return SgType.Error;
                    }
                    return SgType.Bool;
                }
                if (!UnifyNumeric(lt, rt, out _, out var pl2, out var pr2)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return SgType.Error;
                }
                Pin(b.Left, pl2, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, pr2, b.Right.Pos, $"the right operand of '{b.Op}'");
                return SgType.Bool;
            }

            case "==":
            case "!=": {
                if (!UnifyEquality(lt, rt, out var pl3, out var pr3)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return SgType.Error;
                }
                Pin(b.Left, pl3, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, pr3, b.Right.Pos, $"the right operand of '{b.Op}'");
                return SgType.Bool;
            }
        }
        Error(b.Pos, $"internal error: unknown operator '{b.Op}'");
        return SgType.Error;
    }

    private static bool UnifyNumeric(SgType a, SgType b, out SgType result, out SgType pa, out SgType pb) {
        result = SgType.Error;
        pa = SgType.Error;
        pb = SgType.Error;
        if (!a.IsNumeric || !b.IsNumeric) return false;

        if (a.IsUntyped && b.IsUntyped) {
            result = pa = pb = (a.Kind == TypeKind.UntypedFloat || b.Kind == TypeKind.UntypedFloat)
                ? SgType.UntypedFloat
                : SgType.UntypedInt;
            return true;
        }
        if (a.IsUntyped != b.IsUntyped) {
            var concrete = a.IsUntyped ? b : a;
            var untyped = a.IsUntyped ? a : b;
            if (concrete.Kind == TypeKind.Int) {
                if (untyped.Kind != TypeKind.UntypedInt) return false;
                result = pa = pb = SgType.Int;
                return true;
            }
            if (concrete.Kind == TypeKind.Float) {
                result = pa = pb = SgType.Float;
                return true;
            }
            return false;
        }
        if (a.Kind == b.Kind) {
            result = pa = pb = a;
            return true;
        }
        return false;
    }

    private static bool UnifyEquality(SgType a, SgType b, out SgType pa, out SgType pb) {
        pa = SgType.Error;
        pb = SgType.Error;
        if (a.IsNumeric && b.IsNumeric) {
            return UnifyNumeric(a, b, out _, out pa, out pb);
        }
        if (a.Kind == TypeKind.String && b.Kind == TypeKind.String) {
            pa = pb = SgType.String;
            return true;
        }
        if (a.Kind == TypeKind.Bool && b.Kind == TypeKind.Bool) {
            pa = pb = SgType.Bool;
            return true;
        }
        if (a.Kind == TypeKind.Nil && b.Kind == TypeKind.Nil) {
            pa = pb = SgType.Nil;
            return true;
        }
        if (a.Kind == TypeKind.Nil && b.IsReference) {
            pa = SgType.Nil;
            pb = b;
            return true;
        }
        if (b.Kind == TypeKind.Nil && a.IsReference) {
            pa = a;
            pb = SgType.Nil;
            return true;
        }
        // classes, lists and maps are compared by reference identity (same type required)
        if (a.IsReference && b.IsReference && a.SameAs(b)) {
            pa = a;
            pb = b;
            return true;
        }
        return false;
    }

    private SgType CheckCall(CallExpr c) {
        if (c.Callee is IdentExpr id) return CheckIdentCall(c, id);
        if (c.Callee is SelectorExpr sel) return CheckMethodCall(c, sel);
        Error(c.Pos, "this expression is not callable in SmallGo v1");
        return SgType.Error;
    }

    private SgType CheckIdentCall(CallExpr c, IdentExpr id) {
        string name = id.Name;

        // builtin conversions
        if (IsTypeName(name)) {
            if (c.Args.Count != 1) {
                Error(c.Pos, $"conversion to {name} takes exactly one argument");
                return SgType.Error;
            }
            var argType = CheckExpr(c.Args[0]);
            if (argType.Kind == TypeKind.Error) return SgType.Error;
            switch (name) {
                case "int64":
                    if (!argType.IsNumeric) {
                        Error(c.Pos, $"cannot convert {argType.Display} to int64");
                        return SgType.Error;
                    }
                    return SgType.Int;
                case "float64":
                    if (!argType.IsNumeric) {
                        Error(c.Pos, $"cannot convert {argType.Display} to float64");
                        return SgType.Error;
                    }
                    return SgType.Float;
                case "string":
                    if (argType.Kind != TypeKind.String) {
                        Error(c.Pos, $"cannot convert {argType.Display} to string (use str(x) to format a value)");
                        return SgType.Error;
                    }
                    return SgType.String;
                case "bool":
                    if (argType.Kind != TypeKind.Bool) {
                        Error(c.Pos, $"cannot convert {argType.Display} to bool");
                        return SgType.Error;
                    }
                    return SgType.Bool;
            }
        }

        // builtin functions
        switch (name) {
            case "print":
            case "println": {
                if (c.Args.Count == 0) {
                    Error(c.Pos, $"'{name}' needs at least one argument");
                    return SgType.Void;
                }
                foreach (var a in c.Args) CheckExpr(a);
                return SgType.Void;
            }
            case "len": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'len' takes exactly one argument");
                    return SgType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                if (t.Kind == TypeKind.Error) return SgType.Error;
                if (t.Kind is TypeKind.String or TypeKind.List or TypeKind.Map) return SgType.Int;
                Error(c.Pos, $"'len' expects a string, List[T] or Map[K, V], got {t.Display}");
                return SgType.Error;
            }

            case "append": {
                if (c.Args.Count != 2) {
                    Error(c.Pos, "'append' takes exactly two arguments: append(list, value)");
                    foreach (var a in c.Args) CheckExpr(a);
                    return SgType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                CheckExpr(c.Args[1]);
                if (t.Kind == TypeKind.Error) return SgType.Error;
                if (t.Kind != TypeKind.List) {
                    Error(c.Pos, $"'append' expects a List[T] as its first argument, got {t.Display}");
                    return SgType.Error;
                }
                Pin(c.Args[1], t.ElemType!, c.Args[1].Pos, $"an element of {t.Display}");
                return t;
            }

            case "has":
            case "delete": {
                if (c.Args.Count != 2) {
                    Error(c.Pos, $"'{name}' takes exactly two arguments: {name}(map, key)");
                    foreach (var a in c.Args) CheckExpr(a);
                    return SgType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                CheckExpr(c.Args[1]);
                if (t.Kind == TypeKind.Error) return SgType.Error;
                if (t.Kind != TypeKind.Map) {
                    Error(c.Pos, $"'{name}' expects a Map[K, V] as its first argument, got {t.Display}");
                    return SgType.Error;
                }
                Pin(c.Args[1], t.KeyType!, c.Args[1].Pos, $"a key of {t.Display}");
                return name == "has" ? SgType.Bool : SgType.Void;
            }

            case "keys":
            case "values": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, $"'{name}' takes exactly one argument: {name}(map)");
                    return SgType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                if (t.Kind == TypeKind.Error) return SgType.Error;
                if (t.Kind != TypeKind.Map) {
                    Error(c.Pos, $"'{name}' expects a Map[K, V], got {t.Display}");
                    return SgType.Error;
                }
                return SgType.ListOf(name == "keys" ? t.KeyType! : t.ElemType!);
            }
            case "str": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'str' takes exactly one argument");
                    return SgType.Error;
                }
                CheckExpr(c.Args[0]);
                return SgType.String;
            }
        }

        // user functions
        if (_result.Functions.TryGetValue(name, out var fn)) {
            if (!fn.IsPublic && fn.File != _currentFile) {
                Error(id.Pos, $"function '{name}' is private to {fn.File}");
            }
            CheckArguments(c, name, fn.ParamTypes);
            return fn.ReturnType;
        }

        if (_result.Globals.TryGetValue(name, out var g)) {
            Error(id.Pos, $"'{name}' is a {(g.IsConst ? "constant" : "variable")}, not a function");
            return SgType.Error;
        }
        if (_result.Classes.ContainsKey(name)) {
            Error(id.Pos, $"class '{name}' cannot be called; use '{name}{{...}}' to construct one");
            return SgType.Error;
        }
        Error(id.Pos, $"undefined: {name}");
        return SgType.Error;
    }

    private void CheckArguments(CallExpr c, string name, SgType[] paramTypes) {
        if (c.Args.Count != paramTypes.Length) {
            Error(c.Pos, $"'{name}' expects {paramTypes.Length} argument(s), got {c.Args.Count}");
            foreach (var a in c.Args) CheckExpr(a);
            return;
        }
        for (int i = 0; i < c.Args.Count; i++) {
            CheckExpr(c.Args[i]);
            Pin(c.Args[i], paramTypes[i], c.Args[i].Pos, $"argument {i + 1} of '{name}'");
        }
    }

    private SgType CheckMethodCall(CallExpr c, SelectorExpr sel) {
        var targetType = CheckExpr(sel.Target);
        if (targetType.Kind == TypeKind.Error) return SgType.Error;
        if (!targetType.IsClass) {
            Error(sel.Pos, $"type {targetType.Display} has no method '{sel.Name}'");
            return SgType.Error;
        }
        var cls = _result.Classes[targetType.ClassName!];
        if (!cls.Methods.TryGetValue(sel.Name, out var method)) {
            Error(sel.Pos, $"class '{cls.Name}' has no method '{sel.Name}'");
            return SgType.Error;
        }
        if (!method.IsPublic && method.File != _currentFile) {
            Error(sel.Pos, $"method '{sel.Name}' of class '{cls.Name}' is private (declared in {method.File})");
        }
        CheckArguments(c, $"{cls.Name}.{sel.Name}", method.ParamTypes);
        return method.ReturnType;
    }

    private SgType CheckSelector(SelectorExpr sel) {
        var targetType = CheckExpr(sel.Target);
        if (targetType.Kind == TypeKind.Error) return SgType.Error;
        if (!targetType.IsClass) {
            Error(sel.Pos, $"type {targetType.Display} has no field '{sel.Name}'");
            return SgType.Error;
        }
        var cls = _result.Classes[targetType.ClassName!];
        if (cls.FieldByName.TryGetValue(sel.Name, out var field)) {
            if (!field.IsPublic && cls.File != _currentFile) {
                Error(sel.Pos, $"field '{sel.Name}' of class '{cls.Name}' is private (declared in {cls.File})");
            }
            return field.Type;
        }
        if (cls.HasMethod(sel.Name)) {
            Error(sel.Pos, $"method '{sel.Name}' of class '{cls.Name}' must be called: '{sel.Name}(...)'");
            return SgType.Error;
        }
        Error(sel.Pos, $"class '{cls.Name}' has no field or method '{sel.Name}'");
        return SgType.Error;
    }

    private SgType CheckIndex(IndexExpr idx) {
        var target = CheckExpr(idx.Target);
        if (target.Kind == TypeKind.Error) {
            CheckExpr(idx.Index);
            return SgType.Error;
        }
        if (target.Kind == TypeKind.List) {
            CheckExpr(idx.Index);
            Pin(idx.Index, SgType.Int, idx.Index.Pos, $"an index into {target.Display}");
            return target.ElemType!;
        }
        if (target.Kind == TypeKind.Map) {
            CheckExpr(idx.Index);
            Pin(idx.Index, target.KeyType!, idx.Index.Pos, $"a key of {target.Display}");
            return target.ElemType!;
        }
        CheckExpr(idx.Index);
        Error(idx.Pos, $"type {target.Display} cannot be indexed (only List[T] and Map[K, V] can)");
        return SgType.Error;
    }

    private SgType CheckListLiteral(ListLitExpr lit) {
        var type = ResolveType(lit.Type);
        if (type.Kind != TypeKind.List) {
            foreach (var item in lit.Items) CheckExpr(item);
            return SgType.Error;
        }
        foreach (var item in lit.Items) {
            CheckExpr(item);
            Pin(item, type.ElemType!, item.Pos, $"an element of {type.Display}");
        }
        return type;
    }

    private SgType CheckMapLiteral(MapLitExpr lit) {
        var type = ResolveType(lit.Type);
        if (type.Kind != TypeKind.Map) {
            foreach (var entry in lit.Entries) {
                CheckExpr(entry.Key);
                CheckExpr(entry.Value);
            }
            return SgType.Error;
        }
        foreach (var entry in lit.Entries) {
            CheckExpr(entry.Key);
            Pin(entry.Key, type.KeyType!, entry.Key.Pos, $"a key of {type.Display}");
            CheckExpr(entry.Value);
            Pin(entry.Value, type.ElemType!, entry.Value.Pos, $"a value of {type.Display}");
        }
        return type;
    }

    private SgType CheckClassLiteral(ClassLitExpr cl) {
        if (!_result.Classes.TryGetValue(cl.ClassName, out var cls)) {
            Error(cl.Pos, $"unknown class '{cl.ClassName}'");
            foreach (var init in cl.Inits) CheckExpr(init.Value);
            return SgType.Error;
        }
        if (!cls.IsPublic && cls.File != _currentFile) {
            Error(cl.Pos, $"class '{cls.Name}' is private to {cls.File}");
        }

        var assigned = new bool[cls.Fields.Count];
        int positional = 0;
        foreach (var init in cl.Inits) {
            FieldInfo? field = null;
            if (init.Name == null) {
                if (positional >= cls.Fields.Count) {
                    Error(init.Pos, $"too many initializers for class '{cls.Name}' ({cls.Fields.Count} field(s))");
                    CheckExpr(init.Value);
                    continue;
                }
                field = cls.Fields[positional++];
            } else if (cls.FieldByName.TryGetValue(init.Name, out var named)) {
                field = named;
                if (assigned[field.Index]) {
                    Error(init.Pos, $"duplicate initializer for field '{init.Name}'");
                }
            } else {
                Error(init.Pos, $"class '{cls.Name}' has no field named '{init.Name}'");
                CheckExpr(init.Value);
                continue;
            }
            if (!field.IsPublic && cls.File != _currentFile) {
                Error(init.Pos, $"field '{field.Name}' of class '{cls.Name}' is private (declared in {cls.File})");
            }
            assigned[field.Index] = true;
            CheckExpr(init.Value);
            Pin(init.Value, field.Type, init.Value.Pos, $"field '{field.Name}' of class '{cls.Name}'");
        }
        return SgType.Class(cls.Name);
    }

    // ----------------------------------------------------------------- pinning

    /// <summary>
    /// Fixes the type of an expression so that it is usable where <paramref name="target"/> is
    /// required. Untyped constants are converted (and their operand subtrees pinned with them).
    /// </summary>
    private void Pin(Expr e, SgType target, SourcePos usePos, string context) {
        if (!_result.Types.TryGetValue(e, out var t)) return;
        if (t.Kind == TypeKind.Error || target.Kind == TypeKind.Error) return;
        if (t.SameAs(target)) return;
        if (t.Kind == TypeKind.Nil && target.IsReference) return;

        if (t.IsUntyped) {
            if (target.Kind == TypeKind.UntypedFloat && t.Kind == TypeKind.UntypedInt) {
                _result.Types[e] = SgType.UntypedFloat;
                PinChildren(e, SgType.UntypedFloat, context);
                return;
            }
            if (target.Kind == TypeKind.Int && t.Kind == TypeKind.UntypedInt) {
                _result.Types[e] = SgType.Int;
                PinChildren(e, SgType.Int, context);
                return;
            }
            if (target.Kind == TypeKind.Float) {
                _result.Types[e] = SgType.Float;
                PinChildren(e, SgType.Float, context);
                return;
            }
            Error(usePos, $"cannot use {t.Display} constant as {target.Display} in {context}");
            return;
        }

        Error(usePos, $"cannot use value of type {t.Display} as {target.Display} in {context}");
    }

    private void PinChildren(Expr e, SgType target, string context) {
        switch (e) {
            case BinaryExpr b:
                Pin(b.Left, target, b.Left.Pos, context);
                Pin(b.Right, target, b.Right.Pos, context);
                break;
            case UnaryExpr u:
                Pin(u.Operand, target, u.Operand.Pos, context);
                break;
        }
    }

    /// <summary>Gives an untyped constant its default type (int64 / float64).</summary>
    private SgType Default(Expr e, SgType natural) {
        if (natural.Kind == TypeKind.UntypedInt) {
            Pin(e, SgType.Int, e.Pos, "this declaration");
            return SgType.Int;
        }
        if (natural.Kind == TypeKind.UntypedFloat) {
            Pin(e, SgType.Float, e.Pos, "this declaration");
            return SgType.Float;
        }
        return natural;
    }
}
