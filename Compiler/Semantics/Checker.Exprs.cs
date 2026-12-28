using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

public sealed partial class Checker {
    // --------------------------------------------------------- global checking

    private void CheckGlobalInitializers() {
        foreach (var info in _result.GlobalOrder) CheckGlobal(info);
        // a duplicate global is an error, but its initializer is still an expression in this
        // program: checking it keeps the errors about *it* and not about everything after it
        foreach (var info in _shadowGlobals) CheckGlobal(info);
    }

    private void CheckGlobal(VarInfo info) {
        _currentFile = info.File;
        _currentPackage = PackageOf(info.File);
        _currentClass = null;
        _currentFunction = null;
        _scope = new Scope(null);

        KnType? declared = null;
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
            info.Type = KnType.Error;
        }
        info.Checked = true;
        if (info.Symbol != null) info.Symbol.Type = info.Type;
    }

    private void CheckFunctionBodies() {
        // snapshot: instantiation during checking adds new entries to these collections
        foreach (var fn in _result.Functions.Values.ToList()) {
            if (fn.IsExtern) continue;               // no body: C has it
            CheckFunctionBody(fn);
        }
        foreach (var m in _result.Methods.ToList()) CheckFunctionBody(m);
        foreach (var fn in _shadowFunctions.ToList()) CheckFunctionBody(fn);
    }

    private void CheckFunctionBody(FuncInfo fn) {
        _currentFile = fn.File;
        _currentPackage = PackageOf(fn.File);
        _currentClass = fn.Owner;
        _currentFunction = fn;
        _loopDepth = 0;
        _scope = new Scope(null);
        // a synthetic accessor has no name of its own: what it does is owned by the property
        _currentCallableSymbol = fn.IsSynthetic
            ? fn.Owner?.Symbol
            : fn.Symbol ?? DeclareSymbol(fn.Name,
                fn.IsMethod ? SymbolKind.Method : SymbolKind.Function,
                fn.Decl.NamePos.Line > 0 ? fn.Decl.NamePos : fn.Pos, fn.Pos, fn.ReturnType, fn.IsPublic, null, fn.Decl.End);

        // errors inside a monomorphized copy are reported at the template's own line, with the
        // instantiation named underneath
        bool pushed = false;
        if (fn.IsInstance) {
            _diags.PushContext($"instantiation {fn.DisplayName}");
            pushed = true;
        }
        try {
            if (fn.Decl.Receiver != null) {
                var receiver = fn.Decl.Receiver;
                Symbol? receiverSymbol = null;
                // a receiver named 'this' is the implicit one an accessor or impl method gets: it
                // is not a name in the source, so it gets no symbol
                if (!fn.IsSynthetic && receiver.Name != "this") {
                    receiverSymbol = DeclareSymbol(receiver.Name, SymbolKind.Parameter,
                        receiver.NamePos.Line > 0 ? receiver.NamePos : receiver.Pos, receiver.Pos,
                        fn.ReceiverType ?? KnType.Error, false, _currentCallableSymbol,
                        TypeEndOf(receiver.Type, receiver.NamePos.Line > 0 ? receiver.NamePos : receiver.Pos));
                }
                var receiverType = fn.ReceiverType ?? KnType.Error;
                _scope.Define(receiver.Name, receiverType, isConst: false, receiverSymbol);
                // 'this' always names the receiver inside a method, whatever it was called
                if (receiver.Name != "this") _scope.Define("this", receiverType, isConst: false, receiverSymbol);
            }
            for (int i = 0; i < fn.ParamNames.Length; i++) {
                Symbol? parameterSymbol = i < fn.ParameterSymbols.Count ? fn.ParameterSymbols[i] : null;
                if (parameterSymbol == null && !fn.IsSynthetic && i < fn.Decl.Params.Count) {
                    var p = fn.Decl.Params[i];
                    parameterSymbol = DeclareSymbol(p.Name, SymbolKind.Parameter,
                        p.NamePos.Line > 0 ? p.NamePos : p.Pos, p.Pos, fn.ParamTypes[i], false, _currentCallableSymbol,
                        TypeEndOf(p.Type, p.NamePos.Line > 0 ? p.NamePos : p.Pos));
                }
                _scope.Define(fn.ParamNames[i], fn.ParamTypes[i], isConst: false, parameterSymbol);
            }

            CheckStmt(fn.Decl.Body);

            if (fn.ReturnType.Kind != TypeKind.Void && fn.ReturnType.Kind != TypeKind.Error &&
                !DefinitelyReturns(fn.Decl.Body)) {
                string name = fn.IsSynthetic
                    ? fn.SyntheticLabel ?? fn.Name
                    : $"'{ (fn.IsMethod ? fn.DisplayName : fn.Name) }'";
                Error(fn.Pos, $"{name} must end with a return statement (return type is {fn.ReturnType.Display})");
            }
        } finally {
            if (pushed) _diags.PopContext();
            _currentFunction = null;
            _currentCallableSymbol = null;
            _currentClass = null;
        }
    }

    /// <summary>
    /// Where a parameter's type ends, for the span an editor underlines. A monomorphized copy
    /// substitutes the type argument that was written at the call site, so the type reference can
    /// come from another file entirely: that position describes nothing in this declaration, and
    /// an outline built from it pointed past the end of the parameter (or into another file).
    /// </summary>
    private static SourcePos TypeEndOf(TypeRef type, SourcePos parameter) {
        var end = type.End;
        if (end.Line <= 0 || !string.Equals(end.File, parameter.File, StringComparison.OrdinalIgnoreCase) ||
            end.Offset <= parameter.Offset) {
            return SourcePos.None;
        }
        return end;
    }

    private static bool DefinitelyReturns(Stmt? s) {
        switch (s) {
            case null: return false;
            case ReturnStmt: return true;
            case BlockStmt b: return b.Stmts.Count > 0 && DefinitelyReturns(b.Stmts[^1]);
            case IfStmt i: return i.Else != null && DefinitelyReturns(i.Then) && DefinitelyReturns(i.Else);
            // 'panic(...)' never comes back, so it ends a function as surely as 'return' does
            case ExprStmt { Value: CallExpr { Callee: IdentExpr { Name: "panic" } } }: return true;
            default: return false;
        }
    }

    // ------------------------------------------------------------- statements

    private void CheckStmt(Stmt stmt) {
        switch (stmt) {
            case ErrorStmt:
                break;                             // error recovery placeholder: nothing to check

            case BlockStmt block: {
                var saved = _scope;
                _scope = new Scope(saved);
                foreach (var s in block.Stmts) CheckStmt(s);
                _scope = saved;
                break;
            }

            case LocalVarDecl v: {
                KnType? declared = null;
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
                var type = declared ?? KnType.Error;
                var localSymbol = DeclareSymbol(v.Name, v.IsConst ? SymbolKind.Constant : SymbolKind.Variable,
                    v.NamePos.Line > 0 ? v.NamePos : v.Pos, v.Pos, type, false, _currentCallableSymbol, v.Init?.End ?? v.Type?.End ?? v.NamePos);
                if (!_scope.Define(v.Name, type, v.IsConst, localSymbol)) {
                    Error(v.NamePos.Line > 0 ? v.NamePos : v.Pos, $"'{v.Name}' is already declared in this block");
                }
                _result.For(v).Type = type;
                break;
            }

            case ShortDeclStmt sd: {
                var initType = CheckExpr(sd.Init);
                var type = Default(sd.Init, initType);
                var shortSymbol = DeclareSymbol(sd.Name, SymbolKind.Variable,
                    sd.NamePos.Line > 0 ? sd.NamePos : sd.Pos, sd.Pos, type, false, _currentCallableSymbol, sd.Init.End);
                if (!_scope.Define(sd.Name, type, isConst: false, shortSymbol)) {
                    Error(sd.Pos, $"'{sd.Name}' is already declared in this block");
                }
                _result.For(sd).Type = type;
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
                _result.For(id).Type = targetType;
                break;
            }

            case ExprStmt es: {
                CheckExpr(es.Value);
                if (es.Value is not CallExpr) {
                    Error(es.Pos, "expression statements must be function or method calls in Knot");
                }
                break;
            }

            case IfStmt i: {
                CheckExpr(i.Cond);
                Pin(i.Cond, KnType.Bool, i.Cond.Pos, "the condition of an if statement");
                // 'if s is Dog { ... s.bark() ... }': the then branch sees s as a Dog, so the test
                // is useful for something. The same for the else branch of 'if !(s is Dog)'.
                CheckNarrowed(i.Then, NarrowedBy(i.Cond, negated: false));
                if (i.Else != null) CheckNarrowed(i.Else, NarrowedBy(i.Cond, negated: true));
                break;
            }

            case ForStmt f: {
                var saved = _scope;
                _scope = new Scope(saved);
                if (f.Init != null) CheckStmt(f.Init);
                if (f.Cond != null) {
                    CheckExpr(f.Cond);
                    Pin(f.Cond, KnType.Bool, f.Cond.Pos, "the condition of a for statement");
                }
                if (f.Post != null) CheckStmt(f.Post);
                _loopDepth++;
                CheckStmt(f.Body);
                _loopDepth--;
                _scope = saved;
                break;
            }

            case ForRangeStmt r: {
                var subjectType = CheckExpr(r.Subject);
                KnType keyType = KnType.Error;
                KnType valueType = KnType.Error;
                if (subjectType.Kind == TypeKind.List) {
                    keyType = KnType.Int;
                    valueType = subjectType.ElemType!;
                } else if (subjectType.Kind == TypeKind.Map) {
                    keyType = subjectType.KeyType!;
                    valueType = subjectType.ElemType!;
                } else if (subjectType.Kind is TypeKind.Int or TypeKind.Int32 or TypeKind.UntypedInt) {
                    // 'for i := range n': n counts 0..n-1 (Go 1.22). A count has one value, the
                    // index - both names get it so that 'for _, i := range n' reads the way the
                    // List form does, but two *named* bindings make no sense.
                    if (r.KeyName is not null and not "_" && r.ValueName is not null and not "_") {
                        Error(r.Pos, "cannot bind two names in a count loop: 'for i := range n' yields the index only");
                    }
                    // the loop variable has the type of the count, as it does in Go: an int32
                    // count counts in int32
                    keyType = subjectType.Kind == TypeKind.Int32 ? KnType.Int32 : KnType.Int;
                    valueType = keyType;
                } else if (subjectType.Kind == TypeKind.String) {
                    // range over a string walks its UTF-8 code points: the index is the byte offset
                    // (as Go's does) and the value is that code point as a one-character string -
                    // Knot has no rune type, so the character IS a string
                    keyType = KnType.Int;
                    valueType = KnType.String;
                } else if (subjectType.Kind != TypeKind.Error && TryIterator(subjectType, out var element)) {
                    // An iterator yields one value, so the single-name form binds that value
                    // (also with a '_' in front of it). Two names only make sense when the element
                    // is itself a Tuple: then they are its two halves.
                    bool twoNames = r.KeyName is not null and not "_" && r.ValueName is not null and not "_";
                    var record = new RangeIterator { Element = element, Destructured = twoNames };
                    if (twoNames) {
                        if (element.IsTuple && element.Elements!.Count == 2) {
                            keyType = element.Elements[0];
                            valueType = element.Elements[1];
                        } else {
                            Error(r.Pos, $"cannot bind two names in an iterator loop: an iterator yields " +
                                         $"one value, and {element.Display} is not a Tuple[A, B]");
                        }
                    } else {
                        // whichever name the loop writes gets the element
                        keyType = element;
                        valueType = element;
                    }
                    _result.For(r).Range = record;
                } else if (subjectType.Kind != TypeKind.Error) {
                    Error(r.Pos, $"cannot range over {subjectType.Display} (List[T], Map[K, V], string, a count " +
                                 $"(int64 or int32) and an iterator - a class or trait with 'func Next() (T, bool)' - can be ranged over)");
                }

                var saved = _scope;
                _scope = new Scope(saved);
                if (r.KeyName != null && r.KeyName != "_") {
                    var keySymbol = DeclareSymbol(r.KeyName, SymbolKind.Variable, r.KeyPos.Line > 0 ? r.KeyPos : r.Pos,
                        r.Pos, keyType, false, _currentCallableSymbol, r.Subject.End);
                    if (!_scope.Define(r.KeyName, keyType, isConst: false, keySymbol)) {
                        Error(r.Pos, $"'{r.KeyName}' is already declared in this block");
                    }
                }
                if (r.ValueName != null && r.ValueName != "_") {
                    var valueSymbol = DeclareSymbol(r.ValueName, SymbolKind.Variable,
                        r.ValuePos.Line > 0 ? r.ValuePos : r.Pos, r.Pos, valueType, false, _currentCallableSymbol, r.Subject.End);
                    if (!_scope.Define(r.ValueName, valueType, isConst: false, valueSymbol)) {
                        Error(r.Pos, $"'{r.ValueName}' is already declared in this block");
                    }
                }
                _loopDepth++;
                CheckStmt(r.Body);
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
                if (r.Values.Count == 0) {
                    if (fn.ReturnType.Kind is not (TypeKind.Void or TypeKind.Error)) {
                        Error(r.Pos, $"missing return value: '{fn.DisplayName}' returns {fn.ReturnType.Display}");
                    }
                    break;
                }
                if (fn.ReturnType.Kind == TypeKind.Void) {
                    Error(r.Pos, $"'{fn.DisplayName}' has no return value, but 'return' was given one");
                    foreach (var value in r.Values) CheckExpr(value);
                    break;
                }
                if (r.Values.Count == 1) {
                    CheckExpr(r.Values[0]);
                    Pin(r.Values[0], fn.ReturnType, r.Values[0].Pos, $"the return value of '{fn.DisplayName}'");
                    break;
                }
                // 'return a, b': the declared return type is the tuple type
                if (!fn.ReturnType.IsTuple) {
                    Error(r.Pos,
                        $"'{fn.DisplayName}' returns {fn.ReturnType.Display}, but 'return' was given {r.Values.Count} values (declare the return type as a Tuple)");
                    foreach (var value in r.Values) CheckExpr(value);
                    break;
                }
                var returnElements = fn.ReturnType.Elements!;
                if (r.Values.Count != returnElements.Count) {
                    Error(r.Pos,
                        $"'{fn.DisplayName}' returns {fn.ReturnType.Display}, so 'return' needs {returnElements.Count} value(s), got {r.Values.Count}");
                    foreach (var value in r.Values) CheckExpr(value);
                    break;
                }
                for (int i = 0; i < r.Values.Count; i++) {
                    CheckExpr(r.Values[i]);
                    Pin(r.Values[i], returnElements[i], r.Values[i].Pos, $"return value {i + 1} of '{fn.DisplayName}'");
                }
                break;
            }

            case DeferStmt d: {
                if (_currentFunction == null) {
                    Error(d.Pos, "'defer' outside of a function");
                    break;
                }
                // the call is checked like any other call at this point of the body: the callee and
                // the arguments must already be valid here, because they are evaluated here. The
                // result is thrown away - a deferred call's value has nobody to go to.
                CheckExpr(d.Call);
                break;
            }

            case MultiAssignStmt m: {
                var valueType = CheckExpr(m.Value);
                _result.For(m).Type = KnType.Void;
                if (valueType.Kind == TypeKind.Error) break;
                if (!valueType.IsTuple) {
                    Error(m.Pos, $"{valueType.Display} is not a tuple: 'a, b := ...' needs a Tuple[T1, T2] on the right side");
                    break;
                }
                var elements = valueType.Elements!;
                if (elements.Count != m.Names.Count) {
                    Error(m.Pos, $"{valueType.Display} has {elements.Count} element(s), but {m.Names.Count} name(s) were given");
                    break;
                }
                for (int i = 0; i < m.Names.Count; i++) {
                    string name = m.Names[i];
                    if (m.IsDefine) {
                        if (name == "_") continue;
                        var elementPos = i < m.NamePositions.Count ? m.NamePositions[i] : m.Pos;
                        var elementSymbol = DeclareSymbol(name, SymbolKind.Variable, elementPos, m.Pos,
                            elements[i], false, _currentCallableSymbol, m.Value.End);
                        if (!_scope.Define(name, elements[i], isConst: false, elementSymbol)) {
                            Error(m.Pos, $"'{name}' is already declared in this block");
                        }
                    } else {
                        if (name == "_") continue;
                        var local = _scope.Lookup(name);
                        if (local != null) {
                            if (local.IsConst) Error(m.Pos, $"cannot assign to constant '{name}'");
                            if (!local.Type.SameAs(elements[i])) {
                                Error(m.Pos, $"cannot use value of type {elements[i].Display} as {local.Type.Display} in this assignment");
                            }
                            continue;
                        }
                        if (_result.Globals.TryGetValue(name, out var g)) {
                            if (g.IsConst) Error(m.Pos, $"cannot assign to constant '{name}'");
                            else if (!g.Type.SameAs(elements[i])) {
                                Error(m.Pos, $"cannot use value of type {elements[i].Display} as {g.Type.Display} in this assignment");
                            }
                            continue;
                        }
                        Error(m.Pos, $"undefined: {name}");
                    }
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
            _result.For(a).Type = targetType;
            return;
        }
        if (a.Op == "=") {
            Pin(a.Value, targetType, a.Value.Pos, "this assignment");
        } else if (targetType.Kind == TypeKind.String) {
            Pin(a.Value, KnType.String, a.Value.Pos, "this assignment");
        } else if (targetType.IsNumeric) {
            if (!UnifyNumeric(targetType, valueType, out _, out _, out var pr)) {
                Error(a.Pos, $"invalid operation: {targetType.Display} {a.Op} {valueType.Display}");
            } else {
                Pin(a.Value, pr, a.Value.Pos, "this assignment");
            }
        } else {
            Error(a.Pos, $"invalid operation: {targetType.Display} {a.Op} {valueType.Display}");
        }
        _result.For(a).Type = targetType;
    }

    private KnType CheckAssignTarget(Expr target) {
        switch (target) {
            case IdentExpr id: {
                var local = _scope.Lookup(id.Name);
                if (local != null) {
                    if (local.IsConst) Error(id.Pos, $"cannot assign to constant '{id.Name}'");
                    _result.For(id).Type = local.Type;
                    return local.Type;
                }
                if (_result.Globals.TryGetValue(id.Name, out var g)) {
                    if (g.IsConst) Error(id.Pos, $"cannot assign to constant '{id.Name}'");
                    CheckGlobalVisibility(g, id.Pos);
                    _result.For(id).Type = g.Type;
                    return g.Type;
                }
                Error(id.Pos, $"undefined: {id.Name}");
                return KnType.Error;
            }
            case SelectorExpr sel: {
                // a write needs a setter, which a read (CheckExpr) would reject on a write-only
                // property — so the assignment target is resolved on its own
                if (sel.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null &&
                    ImportBinding(qualifier.Name) != null) {
                    Error(sel.Pos, "cannot assign to a name of an imported package");
                    return KnType.Error;
                }
                var receiverType = CheckExpr(sel.Target);
                if (receiverType.Kind == TypeKind.Error) return KnType.Error;
                if (sel.IsNullSafe || IsNullable(sel.Target)) {
                    Error(sel.Pos, "cannot assign through '?.': the target may be nil, so the left side of an assignment must be a plain property access");
                    return KnType.Error;
                }
                if (receiverType.IsNullableType) {
                    Error(sel.Pos, $"'Nullable[{receiverType.Underlying!.Display}]' members cannot be assigned: use '??' first");
                    return KnType.Error;
                }
                if (!receiverType.IsClass) {
                    Error(sel.Pos, $"type {receiverType.Display} has no property '{sel.Name}'");
                    return KnType.Error;
                }
                var owner = _result.Classes[receiverType.ClassName!];
                if (!owner.PropertyByName.TryGetValue(sel.Name, out var property)) {
                    Error(sel.Pos, owner.HasMethod(sel.Name)
                        ? $"method '{sel.Name}' of class '{owner.Name}' must be called: '{sel.Name}(...)'"
                        : $"class '{owner.Name}' has no property '{sel.Name}'");
                    return KnType.Error;
                }
                UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, property.Symbol, InstanceOf(owner));
                CheckPropertyVisible(owner, property, sel.Pos);
                if (!property.HasSetter) {
                    Error(sel.Pos, $"cannot assign to read-only property '{sel.Name}' of class '{owner.Name}' (it has no 'set')");
                    return KnType.Error;
                }
                return Set(sel, property.Type);
            }
            case IndexExpr idx: {
                // xs[i] = v and m[k] = v: the element type is what gets assigned (a class indexer
                // additionally needs a 'set')
                return CheckIndexAssignable(idx);
            }
            case SliceExpr slice:
                CheckSlice(slice);
                Error(target.Pos, "cannot assign to a substring: a string is immutable, so build a new one instead");
                return KnType.Error;
            default:
                Error(target.Pos, "cannot assign to this expression");
                return KnType.Error;
        }
    }

    private void CheckGlobalVisibility(VarInfo g, SourcePos usePos) {
        if (!g.Checked) {
            Error(usePos, $"'{g.Name}' must be declared before it is used (top-level declarations are initialized in source order)");
            return;
        }
        if (!Visible(g.IsPublic, g.File)) {
            Error(usePos, $"'{g.Name}' is private to package '{PackageOf(g.File)}' (declared in {g.File})");
        }
    }

    // ------------------------------------------------------------ expressions

    private KnType Set(Expr e, KnType t) {
        _result.For(e).Type = t;
        return t;
    }

    /// <summary>True when the expression is the result of a <c>?.</c> chain and may be nil.</summary>
    private bool IsNullable(Expr e) => _result.IsNullable(e);

    private void MarkNullable(Expr e) => _result.For(e).Nullable = true;



    private KnType CheckExpr(Expr e) {
        var t = CheckExprCore(e);
        _result.For(e).Type = t;
        return t;
    }

    private KnType CheckExprCore(Expr e) {
        switch (e) {
            case IntLit: return KnType.UntypedInt;
            case FloatLit: return KnType.UntypedFloat;
            case StringLit: return KnType.String;
            case RuneLit: return KnType.Int32;   // a rune literal is an int32 code point
            case BoolLit: return KnType.Bool;
            case NilLit: return KnType.Nil;
            case IdentExpr id: return CheckIdent(id);
            case UnaryExpr u: return CheckUnary(u);
            case BinaryExpr b: return CheckBinary(b);
            case CallExpr c: return CheckCall(c);
            case SelectorExpr s: return CheckSelector(s);
            case IsExpr isExpr: return CheckIs(isExpr);
            case FuncLitExpr lit: return CheckFuncLiteral(lit);
            case ClassLitExpr cl: return CheckClassLiteral(cl);
            case IndexExpr idx: return CheckIndex(idx);
            case SliceExpr slice: return CheckSlice(slice);
            case ListLitExpr lit: return CheckListLiteral(lit);
            case MapLitExpr lit: return CheckMapLiteral(lit);
            case TupleLitExpr lit: return CheckTupleLiteral(lit);
            case ErrorExpr: return KnType.Error;   // error recovery placeholder
            case ComptimeExpr ce:
                Error(ce.Pos, "internal error: a comptime expression survived expansion");
                return KnType.Error;
            default:
                Error(e.Pos, "internal error: unhandled expression kind");
                return KnType.Error;
        }
    }

    private KnType CheckIdent(IdentExpr id) {
        var local = _scope.Lookup(id.Name);
        if (local != null) {
            UseSymbol(id.Name, id.Pos, local.Symbol);
            return local.Type;
        }

        string localName = LocalRef(id.Name);
        if (_result.Globals.TryGetValue(localName, out var g)) {
            UseSymbol(id.Name, id.Pos, g.Symbol);
            CheckGlobalVisibility(g, id.Pos);
            return g.Type;
        }
        UseSymbol(id.Name, id.Pos, null);
        // a function name in a value position: its type is its signature
        if (_result.Functions.TryGetValue(localName, out var asValue)) {
            return KnType.FunctionOf(asValue.ParamTypes.ToList(), asValue.ReturnType);
        }
        // a generic function is instantiated per call, so it has no single type to hand out
        if (_genericFunctions.ContainsKey(localName)) {
            Error(id.Pos, $"generic function '{id.Name}' has no single type in Knot v1: it is instantiated when it is called");
            return KnType.Error;
        }
        if (_result.Classes.ContainsKey(localName)) {
            Error(id.Pos, $"class '{id.Name}' is not a value; construct one with '{id.Name}.new(...)' or a literal '{id.Name}{{...}}'");
            return KnType.Error;
        }
        if (IsTypeName(id.Name)) {
            Error(id.Pos, $"type '{id.Name}' is not a value");
            return KnType.Error;
        }
        if (id.Name == "this") {
            if (_currentFunction is { IsStatic: true })
                Error(id.Pos, $"'this' is not available in the static function '{_currentFunction.DisplayName}': a static function has no receiver");
            else
                Error(id.Pos, "'this' is only available inside a method or a property accessor");
            return KnType.Error;
        }
        if (id.Name == "value") {
            Error(id.Pos, "'value' is only available inside a 'set' accessor");
            return KnType.Error;
        }
        if (id.Name is "List" or "Map") {
            string example = id.Name == "List" ? "List[int64]{}" : "Map[string, int64]{}";
            Error(id.Pos, $"'{id.Name}' is a type, not a value; build one with a literal like {example}");
            return KnType.Error;
        }
        Error(id.Pos, $"undefined: {id.Name}");
        return KnType.Error;
    }

    private KnType CheckUnary(UnaryExpr u) {
        var t = CheckExpr(u.Operand);
        if (t.Kind == TypeKind.Error) return KnType.Error;
        if (u.Op == "!") {
            Pin(u.Operand, KnType.Bool, u.Operand.Pos, "the operand of '!'");
            return KnType.Bool;
        }
        // lifted negation: -Nullable[int64] is Nullable[int64]
        if (t.IsNullableType) {
            if (t.Underlying!.IsNumeric) return Set(u, t);
            Error(u.Pos, $"invalid operation: -{t.Display}");
            return KnType.Error;
        }
        if (t.IsNumeric) return t;
        Error(u.Pos, $"invalid operation: -{t.Display}");
        return KnType.Error;
    }

    private KnType CheckBinary(BinaryExpr b) {
        var lt = CheckExpr(b.Left);
        var rt = CheckExpr(b.Right);
        if (lt.Kind == TypeKind.Error || rt.Kind == TypeKind.Error) return KnType.Error;

        // 'a ?? b': the left side may be nil, the result is the non-nil type
        if (b.Op == "??") {
            if (lt.IsNullableType) {
                Pin(b.Right, lt.Underlying!, b.Right.Pos, "the right operand of '??'");
                return Set(b, lt.Underlying!);
            }
            if (lt.IsReference) {
                Pin(b.Right, lt, b.Right.Pos, "the right operand of '??'");
                return Set(b, lt);
            }
            Error(b.Pos, $"the left operand of '??' must be a value that can be nil (a class, List, Map or Nullable[T]), got {lt.Display}");
            return KnType.Error;
        }

        // lifted equality: Nullable[T] against nil, against T, or against another Nullable[T]
        if (b.Op is "==" or "!=" && (lt.IsNullableType || rt.IsNullableType)) {
            if (lt.Kind == TypeKind.Nil || rt.Kind == TypeKind.Nil) return Set(b, KnType.Bool);
            if (lt.IsNullableType && rt.IsNullableType) {
                if (!lt.Underlying!.SameAs(rt.Underlying!)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return KnType.Error;
                }
                return Set(b, KnType.Bool);
            }
            // one side is Nullable[T], the other a plain value (possibly an untyped constant)
            var underlying = lt.IsNullableType ? lt.Underlying! : rt.Underlying!;
            var other = lt.IsNullableType ? b.Right : b.Left;
            string context = (lt.IsNullableType ? "the right" : "the left") + $" operand of '{b.Op}'";
            int before = _diags.ErrorCount;
            Pin(other, underlying, other.Pos, context);
            return _diags.ErrorCount > before ? KnType.Error : Set(b, KnType.Bool);
        }

        // C# style lifted operators: a Nullable[T] operand is unwrapped for the operation and the
        // result of an arithmetic operator is Nullable[T] again (nil in -> nil out)
        bool lifted = lt.IsNullableType || rt.IsNullableType;
        var ltOp = lt.IsNullableType ? lt.Underlying! : lt;
        var rtOp = rt.IsNullableType ? rt.Underlying! : rt;

        switch (OpOf(b.Op)) {
            case OpKind.Logical:
                Pin(b.Left, KnType.Bool, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, KnType.Bool, b.Right.Pos, $"the right operand of '{b.Op}'");
                return KnType.Bool;

            case OpKind.ConcatOrArithmetic:
                if (ltOp.Kind == TypeKind.String || rtOp.Kind == TypeKind.String) {
                    if (ltOp.Kind != TypeKind.String || rtOp.Kind != TypeKind.String) {
                        Error(b.Pos, $"invalid operation: {lt.Display} + {rt.Display}");
                        return KnType.Error;
                    }
                    // Nullable[string] + string stays Nullable[string]
                    return Set(b, lifted ? KnType.NullableOf(KnType.String) : KnType.String);
                }
                return CheckArithmetic(b, lt, rt, ltOp, rtOp, lifted);

            case OpKind.Arithmetic:
                return CheckArithmetic(b, lt, rt, ltOp, rtOp, lifted);

            case OpKind.Relational: {
                if (ltOp.Kind == TypeKind.String || rtOp.Kind == TypeKind.String) {
                    if (ltOp.Kind != TypeKind.String || rtOp.Kind != TypeKind.String) {
                        Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                        return KnType.Error;
                    }
                    return Set(b, KnType.Bool);
                }
                if (!UnifyNumeric(ltOp, rtOp, out _, out var pl2, out var pr2)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return KnType.Error;
                }
                if (!lt.IsNullableType) Pin(b.Left, pl2, b.Left.Pos, $"the left operand of '{b.Op}'");
                if (!rt.IsNullableType) Pin(b.Right, pr2, b.Right.Pos, $"the right operand of '{b.Op}'");
                // C# lifted relational operators return a plain bool, false when a side has no value
                return Set(b, KnType.Bool);
            }

            case OpKind.Equality: {
                if (!UnifyEquality(lt, rt, out var pl3, out var pr3)) {
                    Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
                    return KnType.Error;
                }
                Pin(b.Left, pl3, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, pr3, b.Right.Pos, $"the right operand of '{b.Op}'");
                return KnType.Bool;
            }
        }
        Error(b.Pos, $"internal error: unknown operator '{b.Op}'");
        return KnType.Error;
    }

    private enum OpKind { Logical, ConcatOrArithmetic, Arithmetic, Relational, Equality }

    /// <summary>The operators CheckBinary knows, grouped by the rule that checks them.</summary>
    private static readonly Dictionary<string, OpKind> BinaryOpKinds = new(StringComparer.Ordinal) {
        ["&&"] = OpKind.Logical, ["||"] = OpKind.Logical,
        ["+"] = OpKind.ConcatOrArithmetic,
        ["-"] = OpKind.Arithmetic, ["*"] = OpKind.Arithmetic,
        ["/"] = OpKind.Arithmetic, ["%"] = OpKind.Arithmetic,
        ["<"] = OpKind.Relational, ["<="] = OpKind.Relational,
        [">"] = OpKind.Relational, [">="] = OpKind.Relational,
        ["=="] = OpKind.Equality, ["!="] = OpKind.Equality,
    };

    private static OpKind? OpOf(string op) => BinaryOpKinds.TryGetValue(op, out var kind) ? kind : null;

    private KnType CheckArithmetic(BinaryExpr b, KnType lt, KnType rt, KnType ltOp, KnType rtOp, bool lifted) {
        if (!UnifyNumeric(ltOp, rtOp, out var result, out var pl, out var pr)) {
            Error(b.Pos, $"invalid operation: {lt.Display} {b.Op} {rt.Display}");
            return KnType.Error;
        }
        if (b.Op == "%" && result.Kind is TypeKind.Float or TypeKind.UntypedFloat) {
            Error(b.Pos, "operator % requires int64 operands");
            return KnType.Error;
        }
        if (!lt.IsNullableType) Pin(b.Left, pl, b.Left.Pos, $"the left operand of '{b.Op}'");
        if (!rt.IsNullableType) Pin(b.Right, pr, b.Right.Pos, $"the right operand of '{b.Op}'");
        // a lifted operation yields Nullable[T] again: nil in, nil out
        return Set(b, lifted ? KnType.NullableOf(result) : result);
    }

    private static bool UnifyNumeric(KnType a, KnType b, out KnType result, out KnType pa, out KnType pb) {
        result = KnType.Error;
        pa = KnType.Error;
        pb = KnType.Error;
        if (!a.IsNumeric || !b.IsNumeric) return false;

        if (a.IsUntyped && b.IsUntyped) {
            result = pa = pb = (a.Kind == TypeKind.UntypedFloat || b.Kind == TypeKind.UntypedFloat)
                ? KnType.UntypedFloat
                : KnType.UntypedInt;
            return true;
        }
        if (a.IsUntyped != b.IsUntyped) {
            var concrete = a.IsUntyped ? b : a;
            var untyped = a.IsUntyped ? a : b;
            if (concrete.Kind is TypeKind.Int or TypeKind.Int32) {
                if (untyped.Kind != TypeKind.UntypedInt) return false;
                result = pa = pb = concrete;
                return true;
            }
            if (concrete.Kind == TypeKind.Float) {
                result = pa = pb = KnType.Float;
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

    private bool UnifyEquality(KnType a, KnType b, out KnType pa, out KnType pb) {
        pa = KnType.Error;
        pb = KnType.Error;
        if (a.IsNumeric && b.IsNumeric) {
            return UnifyNumeric(a, b, out _, out pa, out pb);
        }
        if (a.Kind == TypeKind.String && b.Kind == TypeKind.String) {
            pa = pb = KnType.String;
            return true;
        }
        if (a.Kind == TypeKind.Bool && b.Kind == TypeKind.Bool) {
            pa = pb = KnType.Bool;
            return true;
        }
        // tuples are values: compared element by element, so the same tuple type is required
        if (a.IsTuple && b.IsTuple && a.SameAs(b)) {
            pa = a;
            pb = b;
            return true;
        }
        if (a.Kind == TypeKind.Nil && b.Kind == TypeKind.Nil) {
            pa = pb = KnType.Nil;
            return true;
        }
        if (a.Kind == TypeKind.Nil && b.IsReference) {
            pa = KnType.Nil;
            pb = b;
            return true;
        }
        if (b.Kind == TypeKind.Nil && a.IsReference) {
            pa = a;
            pb = KnType.Nil;
            return true;
        }
        // classes, lists and maps are compared by reference identity (same type required)
        if (a.IsReference && b.IsReference && a.SameAs(b)) {
            pa = a;
            pb = b;
            return true;
        }
        // a trait value and a class that implements it are the same reference seen twice, so
        // 'pet == thatDog' is as meaningful as 'pet == nil'
        if (a.IsTrait && b.IsClass && ImplementsTrait(b.ClassName!, a.TraitName!)) {
            pa = a;
            pb = b;
            return true;
        }
        if (b.IsTrait && a.IsClass && ImplementsTrait(a.ClassName!, b.TraitName!)) {
            pa = a;
            pb = b;
            return true;
        }
        return false;
    }

    private KnType CheckCall(CallExpr c) {
        if (!NormalizeExplicitTypeArgs(c)) {
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        // 'Show(a)': a conversion to a trait, not a call of anything
        if (CheckTraitConversion(c) is { } converted) return converted;
        // a function value: 'f(1)' where f is a variable of type func(int64) int64. The callee is
        // checked as an expression first only when it is not a name that resolves to a function.
        if (c.Callee is IdentExpr id) {
            string key = LocalRef(id.Name);
            bool builtin = LanguageSurface.IsBuiltinFunction(id.Name) || id.Name is "print" or "println" || IsTypeName(id.Name);
            // a generic call ('First[int64](xs, 0)', or 'First(xs, 0)' with the arguments to
            // infer them from) names a template, not a value
            bool generic = c.TypeArgs.Count > 0 || _genericFunctions.ContainsKey(key);
            bool namedFunction = (_result.Functions.ContainsKey(key) && _scope.Lookup(id.Name) == null) ||
                                 SiblingStatic(id.Name) != null;
            if (!builtin && !generic && !namedFunction) {
                if (CheckCallexprValue(c) is { } fromValue) return fromValue;
            }
            return CheckIdentCall(c, id);
        }
        if (c.Callee is SelectorExpr sel) return CheckMethodCall(c, sel);
        // 'pick(0)(9)': the callee is an expression that has to produce a function value
        if (CheckCallexprValue(c) is { } fromCallExpr) return fromCallExpr;
        Error(c.Pos, "this expression is not callable: it is not a function value");
        return KnType.Error;
    }

    /// <summary>
    /// <c>Show(a)</c>, <c>shapes.Show(a)</c>, <c>Iterator[int64](c)</c>: an explicit upcast to a
    /// trait. Every implicit upcast already works - assignment, argument, field, literal - but
    /// nothing gave an expression a trait type of its own, so a value could not be converted where
    /// it stood: <c>xs := List[Show]{Show(a), Show(b)}</c> had no way to say what the list holds.
    ///
    /// Nothing about the value changes - a class already <em>is</em> its trait. What changes is the
    /// type the program knows it by, which is why the backends only have to cast and never to call.
    /// Null when the callee does not name a trait, so the caller goes on to functions, variables and
    /// the "undefined" error.
    /// </summary>
    private KnType? CheckTraitConversion(CallExpr c) {
        // a local of that name is a value, and a package qualifier has to be a package, not a variable
        if (c.Callee is IdentExpr bare && _scope.Lookup(bare.Name) != null) return null;
        if (c.Callee is SelectorExpr sel &&
            !(sel.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null)) return null;

        // The lookup is silent: 'Point.new(3, 4)' is a call of a static function, not a mistaken
        // conversion, and must not be told that 'Point' is not the name of a package. So the stored
        // name is built the way a type would be, but without reporting anything.
        string? stored;
        if (c.Callee is IdentExpr direct) {
            stored = LocalRef(direct.Name);
        } else if (c.Callee is SelectorExpr member && member.Target is IdentExpr qualifier2) {
            var import = ImportBinding(qualifier2.Name);
            stored = import == null
                ? null
                : (import.Target.Name ?? import.Target.DefaultName) + "." + member.Name;
        } else {
            return null;
        }
        if (stored == null) return null;
        // a function or a variable of the same name wins: there is something to call
        if (_result.Functions.ContainsKey(stored) || _genericFunctions.ContainsKey(stored) ||
            _result.Globals.ContainsKey(stored)) {
            return null;
        }

        var reference = TypeRefFromExpr(c.Callee);
        if (reference == null) return null;
        foreach (var arg in c.TypeArgs) reference.Args.Add(arg);

        TraitInfo? trait;
        string traitName;
        if (_genericTraits.ContainsKey(stored)) {
            // 'Iterator[int64](c)': the trait of the conversion is an instantiation of the template
            if (reference.Args.Count == 0) {
                Error(c.Pos, $"trait '{stored}' is generic: write the type arguments out, e.g. {stored}[int64](...)");
                return KnType.Error;
            }
            var resolved = ResolveType(reference);
            if (resolved.Kind != TypeKind.Trait || resolved.TraitName == null) return null;
            traitName = resolved.TraitName;
            if (!_result.Traits.TryGetValue(traitName, out trait)) return null;
        } else if (_result.Traits.TryGetValue(stored, out var known)) {
            if (reference.Args.Count > 0) {
                Error(c.Pos, $"trait '{known.Name}' takes no type arguments");
                return KnType.Error;
            }
            trait = known;
            traitName = stored;
        } else {
            return null;
        }

        if (c.Args.Count != 1) {
            Error(c.Pos, $"conversion to trait '{trait.Name}' takes exactly one argument");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        // the occurrence the editor needs: the name as written, not the stored one
        if (c.Callee is IdentExpr callee) UseSymbol(callee.Name, callee.Pos, trait.Symbol);
        else if (c.Callee is SelectorExpr member) {
            UseSymbol(member.Name, member.NamePos.Line > 0 ? member.NamePos : member.Pos, trait.Symbol);
        }

        var argument = CheckExpr(c.Args[0]);
        if (argument.Kind == TypeKind.Error) return KnType.Error;
        var target = KnType.Trait(traitName);
        // a literal has no type of its own yet: the message names what it would be
        string written = argument.Kind == TypeKind.UntypedInt ? "int64"
            : argument.Kind == TypeKind.UntypedFloat ? "float64" : argument.Display;
        if (argument.Kind == TypeKind.Trait) {
            // already what it is being converted to: the expression is typed, the value is the same
            if (argument.TraitName == traitName) {
                c.IsConversion = true;
                return target;
            }
            Error(c.Pos, $"cannot convert trait '{written}' to trait '{trait.Name}': a trait value cannot become another trait");
            return KnType.Error;
        }
        if (argument.Kind != TypeKind.Class) {
            Error(c.Pos, $"cannot convert {written} to trait '{trait.Name}': only a class can implement a trait");
            return KnType.Error;
        }
        if (!ImplementsTrait(argument, traitName)) {
            Error(c.Pos,
                $"cannot convert class '{written}' to trait '{trait.Name}': " +
                $"'{written}' does not implement '{trait.Name}'");
            return KnType.Error;
        }
        c.IsConversion = true;
        return target;
    }

    /// <summary>
    /// <c>First[int64](xs, 0)</c> and <c>fns[i](x)</c> are written the same way and the parser reads
    /// them the same way - an expression followed by an argument list. What tells them apart is the
    /// kind of the name, and only the checker knows that: a *generic function* takes the brackets
    /// back as type arguments, anything else stays an index expression.
    ///
    /// The parser only commits to type arguments when the brackets cannot be anything else
    /// (<c>twice[(int64, string)](x)</c>), so the ambiguity lands here. Returns false after
    /// reporting when a bracket that should hold types holds an expression.
    /// </summary>
    private bool NormalizeExplicitTypeArgs(CallExpr c) {
        if (c.TypeArgs.Count > 0) return true;              // the parser already read them as types
        if (c.Callee is not IndexExpr index) return true;

        switch (index.Target) {
            case IdentExpr id:
                // a generic function, or a generic trait being used as a conversion
                // ('Iterator[int64](c)'), writes its type arguments in the same brackets
                if (!_genericFunctions.ContainsKey(LocalRef(id.Name)) && !_genericTraits.ContainsKey(LocalRef(id.Name))) return true;
                break;
            case SelectorExpr sel when sel.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null:
                // 'shapes.First[int64](xs, 0)': the package decides
                var import = ImportBinding(qualifier.Name);
                if (import == null) return true;
                string packageName = import.Target.Name ?? import.Target.DefaultName;
                if (!_genericFunctions.ContainsKey(packageName + "." + sel.Name) &&
                    !_genericTraits.ContainsKey(packageName + "." + sel.Name)) return true;
                break;
            case SelectorExpr sel when LooksLikeTemplateMethodCall(sel):
                // 'xs.Map[string](f)', 'b.Map[string](f)': a method that is a family of functions.
                // The receiver's type decides when it is at hand; the set of names decides otherwise.
                break;
            default:
                return true;                               // 'a.b[i](x)': a method value, never generic
        }

        var typeArgs = new List<TypeRef>();
        foreach (var part in index.Indices) {
            string callee = Describe(index.Target);
            var typeRef = TypeRefFromExpr(part);
            if (typeRef == null) {
                Error(part.Pos, $"expected a type as a type argument of '{callee}', found an expression");
                return false;
            }
            if (part is IdentExpr name && _scope.Lookup(name.Name) != null) {
                Error(part.Pos, $"'{name.Name}' is a variable, not a type: '{callee}' is a generic function, so its brackets hold type arguments");
                return false;
            }
            typeArgs.Add(typeRef);
        }
        // the call is a generic one after all: from here on it looks exactly like the written-out
        // form, so instantiation, the interpreter and the C backend all take the same path
        c.TypeArgs = typeArgs;
        c.Callee = index.Target;
        return true;
    }

    /// <summary>
    /// True when the brackets of <c>b.Map[string](f)</c> or <c>xs.Map[string](f)</c> are type
    /// arguments of a method that is a family of functions. The receiver's static type answers it
    /// whenever the receiver is a name bound to one (a variable, a parameter, <c>this</c>); anything
    /// else falls back to the set of names such methods have in this program.
    /// </summary>
    private bool LooksLikeTemplateMethodCall(SelectorExpr sel) {
        if (_methodTemplateNames.Count == 0) return false;
        if (sel.Target is IdentExpr name && _scope.Lookup(name.Name) is { } local) {
            return _methodTemplates.ContainsKey((TemplateOwnerOf(local.Type), sel.Name));
        }
        return _methodTemplateNames.Contains(sel.Name);
    }

    /// <summary>
    /// Counts the import of the package that declared a method as used. A method of a builtin type
    /// is called through the value and never through the package's name - 's.Split(",")' does not
    /// mention 'strings' - so nothing else in the file would mark that import as used.
    /// </summary>
    private void MarkImportUsedFor(string file) {
        string package = PackageOf(file);
        if (package.Length == 0 || package == _currentPackage) return;
        if (!_importsOf.TryGetValue(_currentFile, out var bindings)) return;
        foreach (var import in bindings.Values) {
            if ((import.Target.Name ?? import.Target.DefaultName) != package) continue;
            import.Used = true;
            return;
        }
    }

    /// <summary>
    /// The owner a method of this type is registered under: "List" / "Map" for the containers, the
    /// type's own name for a builtin the standard library gave methods to, and the class's stored
    /// name - the template's, for an instance - for a class.
    /// </summary>
    private string TemplateOwnerOf(KnType type) {
        switch (type.Kind) {
            case TypeKind.List: return "List";
            case TypeKind.Map: return "Map";
            case TypeKind.Class:
                return _result.Classes.TryGetValue(type.ClassName ?? "", out var cls) ? _result.OwnerKeyOf(cls) : "";
            default:
                return type.Display;
        }
    }

    /// <summary>What a name looks like in a diagnostic (<c>a.b</c> for a selector).</summary>
    private static string Describe(Expr expr) => expr switch {
        IdentExpr id => id.Name,
        SelectorExpr sel => Describe(sel.Target) + "." + sel.Name,
        _ => "call",
    };

    /// <summary>
    /// Reads an expression as the type it spells: <c>int64</c>, <c>shapes.Point</c>,
    /// <c>List[int64]</c>. Null when the expression is not written like a type at all.
    /// </summary>
    private static TypeRef? TypeRefFromExpr(Expr expr) {
        switch (expr) {
            case IdentExpr id:
                return new TypeRef(id.Pos, id.Name, new List<TypeRef>());
            case SelectorExpr sel when sel.Target is IdentExpr qualifier:
                return new TypeRef(sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, $"{qualifier.Name}.{sel.Name}",
                    new List<TypeRef>()) { QualifierPos = qualifier.Pos };
            case IndexExpr index: {
                var target = TypeRefFromExpr(index.Target);
                if (target == null || target.Args.Count > 0) return null;
                var args = new List<TypeRef>();
                foreach (var part in index.Indices) {
                    var arg = TypeRefFromExpr(part);
                    if (arg == null) return null;
                    args.Add(arg);
                }
                return new TypeRef(target.Pos, target.Name, args) { QualifierPos = target.QualifierPos };
            }
            default:
                return null;
        }
    }

    /// <summary>Calls a value whose type is a function type; null when the callee is not one.</summary>
    private KnType? CheckCallexprValue(CallExpr c) {
        var calleeType = CheckExpr(c.Callee);
        if (calleeType.Kind == TypeKind.Error) {
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        if (!calleeType.IsFunction) return null;
        var paramTypes = calleeType.FunctionParams!.ToArray();
        CheckArguments(c, "a function value", paramTypes);
        return calleeType.FunctionReturn ?? KnType.Void;
    }

    private KnType CheckIdentCall(CallExpr c, IdentExpr id) {
        string name = id.Name;

        // builtin conversions
        if (IsTypeName(name)) {
            if (c.Args.Count != 1) {
                Error(c.Pos, $"conversion to {name} takes exactly one argument");
                return KnType.Error;
            }
            var argType = CheckExpr(c.Args[0]);
            if (argType.Kind == TypeKind.Error) return KnType.Error;
            switch (name) {
                case "int64":
                    if (!argType.IsNumeric) {
                        Error(c.Pos, $"cannot convert {argType.Display} to int64");
                        return KnType.Error;
                    }
                    return KnType.Int;
                case "int32":
                    if (!argType.IsNumeric) {
                        Error(c.Pos, $"cannot convert {argType.Display} to int32");
                        return KnType.Error;
                    }
                    return KnType.Int32;
                case "float64":
                    if (!argType.IsNumeric) {
                        Error(c.Pos, $"cannot convert {argType.Display} to float64");
                        return KnType.Error;
                    }
                    return KnType.Float;
                case "string":
                    if (argType.Kind != TypeKind.String) {
                        Error(c.Pos, $"cannot convert {argType.Display} to string (use str(x) to format a value)");
                        return KnType.Error;
                    }
                    return KnType.String;
                case "bool":
                    if (argType.Kind != TypeKind.Bool) {
                        Error(c.Pos, $"cannot convert {argType.Display} to bool");
                        return KnType.Error;
                    }
                    return KnType.Bool;
            }
        }

        // builtin functions
        switch (name) {
            case "print":
            case "println": {
                if (c.Args.Count == 0) {
                    Error(c.Pos, $"'{name}' needs at least one argument");
                    return KnType.Void;
                }
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Void;
            }
            case "len": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'len' takes exactly one argument");
                    return KnType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                if (t.Kind == TypeKind.Error) return KnType.Error;
                if (t.Kind is TypeKind.String or TypeKind.List or TypeKind.Map) return KnType.Int;
                Error(c.Pos, $"'len' expects a string, List[T] or Map[K, V], got {t.Display}");
                return KnType.Error;
            }

            case "append": {
                if (c.Args.Count != 2) {
                    Error(c.Pos, "'append' takes exactly two arguments: append(list, value)");
                    foreach (var a in c.Args) CheckExpr(a);
                    return KnType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                CheckExpr(c.Args[1]);
                if (t.Kind == TypeKind.Error) return KnType.Error;
                if (t.Kind != TypeKind.List) {
                    Error(c.Pos, $"'append' expects a List[T] as its first argument, got {t.Display}");
                    return KnType.Error;
                }
                Pin(c.Args[1], t.ElemType!, c.Args[1].Pos, $"an element of {t.Display}");
                return t;
            }

            case "has":
            case "delete": {
                if (c.Args.Count != 2) {
                    Error(c.Pos, $"'{name}' takes exactly two arguments: {name}(map, key)");
                    foreach (var a in c.Args) CheckExpr(a);
                    return KnType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                CheckExpr(c.Args[1]);
                if (t.Kind == TypeKind.Error) return KnType.Error;
                if (t.Kind != TypeKind.Map) {
                    Error(c.Pos, $"'{name}' expects a Map[K, V] as its first argument, got {t.Display}");
                    return KnType.Error;
                }
                Pin(c.Args[1], t.KeyType!, c.Args[1].Pos, $"a key of {t.Display}");
                return name == "has" ? KnType.Bool : KnType.Void;
            }

            case "keys":
            case "values": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, $"'{name}' takes exactly one argument: {name}(map)");
                    return KnType.Error;
                }
                var t = CheckExpr(c.Args[0]);
                if (t.Kind == TypeKind.Error) return KnType.Error;
                if (t.Kind != TypeKind.Map) {
                    Error(c.Pos, $"'{name}' expects a Map[K, V], got {t.Display}");
                    return KnType.Error;
                }
                return KnType.ListOf(name == "keys" ? t.KeyType! : t.ElemType!);
            }
            case "str": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'str' takes exactly one argument");
                    return KnType.Error;
                }
                CheckExpr(c.Args[0]);
                return KnType.String;
            }

            case "panic": {
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'panic' takes exactly one argument (the value to report)");
                    foreach (var a in c.Args) CheckExpr(a);
                    return KnType.Error;
                }
                CheckExpr(c.Args[0]);
                return KnType.Void;
            }

            case "parseFloat": {
                // the one native step of strconv.ParseFloat: a decimal number in, the nearest
                // float64 out. The text is validated in Knot (strconv.ParseFloat), so this only
                // ever sees a plain decimal and never has to decide what "1e" or "0x1p3" means.
                if (c.Args.Count != 1) {
                    Error(c.Pos, "'parseFloat' takes exactly one argument: parseFloat(\"1.5\")");
                    foreach (var a in c.Args) CheckExpr(a);
                    return KnType.Error;
                }
                var argument = CheckExpr(c.Args[0]);
                if (argument.Kind != TypeKind.Error && argument.Kind != TypeKind.String) {
                    Error(c.Args[0].Pos, $"'parseFloat' expects a string, got {argument.Display}");
                    return KnType.Error;
                }
                return KnType.Float;
            }
        }

        // a static function of the class this static function belongs to: inside 'Point.origin()'
        // the sibling 'new(0, 0)' needs no class name
        if (SiblingStatic(name) is { } sibling) {
            UseSymbol(name, id.Pos, sibling.Symbol);
            _result.For(c).PackageRef = sibling.Name;
            CheckArguments(c, sibling.DisplayName, sibling.ParamTypes);
            return sibling.ReturnType;
        }

        // generic function call with explicit type arguments
        string localName = LocalRef(name);
        if (_genericFunctions.TryGetValue(localName, out var generic)) {
            UseSymbol(name, id.Pos, _genericFunctionSymbols.TryGetValue(localName, out var genericSymbol) ? genericSymbol : null);
            // No type arguments written: the types of the arguments are asked for the answer, and
            // only when they do not give one does the call have to spell them out.
            if (c.TypeArgs.Count == 0) {
                // the arity is a different complaint, and it has to come first: a call that passes
                // the wrong number of arguments has nothing to infer from
                if (c.Args.Count != generic.Params.Count) {
                    Error(c.Pos, $"'{name}' expects {generic.Params.Count} argument(s), got {c.Args.Count}");
                    foreach (var a in c.Args) CheckExpr(a);
                    return KnType.Error;
                }
                var given = new List<KnType>();
                foreach (var a in c.Args) given.Add(CheckExpr(a));
                var inferred = InferTypeArguments(generic, given);
                if (inferred == null) {
                    string example = name + "[" + string.Join(", ", generic.TypeParams.Select(_ => "int64")) + "]";
                    Error(c.Pos, $"'{name}' is generic and its type arguments cannot be inferred from the arguments: " +
                                 $"write them out, e.g. {example}(...)");
                    return KnType.Error;
                }
                if (!Visible(generic.IsPublic, generic.File)) {
                    Error(id.Pos, $"function '{name}' is private to package '{PackageOf(generic.File)}' (declared in {generic.File})");
                }
                var inferredRefs = inferred.Select(t => ToTypeRef(t, c.Pos)).ToList();
                var inferredInstance = InstantiateFunction(generic, inferred, inferredRefs, c.Pos);
                if (inferredInstance == null) return KnType.Error;
                NoteInstance(id.Pos, inferredInstance.Name);
                PinArguments(c, InstanceName(LocalRef(name), inferred), inferredInstance.ParamTypes);
                _result.For(c).PackageRef = inferredInstance.Name;
                return inferredInstance.ReturnType;
            }
            if (c.TypeArgs.Count != generic.TypeParams.Count) {
                Error(c.Pos, $"'{name}' needs {generic.TypeParams.Count} type argument(s), got {c.TypeArgs.Count}");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            var argTypes = c.TypeArgs.Select(ResolveType).ToList();
            if (argTypes.Any(t => t.Kind == TypeKind.Error)) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            if (!Visible(generic.IsPublic, generic.File)) {
                Error(id.Pos, $"function '{name}' is private to package '{PackageOf(generic.File)}' (declared in {generic.File})");
            }
            var instance = InstantiateFunction(generic, argTypes, c.TypeArgs, c.Pos);
            if (instance == null) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            NoteInstance(id.Pos, instance.Name);
            CheckArguments(c, InstanceName(LocalRef(name), argTypes), instance.ParamTypes);
            _result.For(c).PackageRef = instance.Name;      // the instance this call is, for the interpreter
            return instance.ReturnType;
        }

        // user functions
        if (_result.Functions.TryGetValue(localName, out var fn)) {
            // A monomorphized copy ('First[int64]') is keyed by a name no source can write, so this
            // lookup only ever finds a function the program declared - whose own symbol is the one
            // the editor wants. Nothing has to be read back out of an instance's name.
            UseSymbol(name, id.Pos, fn.Symbol);
            if (!Visible(fn.IsPublic, fn.File)) {
                Error(id.Pos, $"function '{name}' is private to package '{PackageOf(fn.File)}' (declared in {fn.File})");
            }
            CheckArguments(c, name, fn.ParamTypes);
            _result.For(c).PackageRef = fn.Name;            // the function this call is, for the interpreter
            return fn.ReturnType;
        }

        if (_result.Globals.TryGetValue(localName, out var g)) {
            Error(id.Pos, $"'{name}' is a {(g.IsConst ? "constant" : "variable")}, not a function");
            return KnType.Error;
        }
        if (_result.Classes.ContainsKey(localName)) {
            Error(id.Pos, $"class '{name}' cannot be called; construct one with '{name}.new(...)' or a literal '{name}{{...}}'");
            return KnType.Error;
        }
        Error(id.Pos, $"undefined: {name}");
        return KnType.Error;
    }

    /// <summary>
    /// Pins arguments that were already checked - which is what an inferred call needs, because
    /// their types were read before the instantiation existed.
    /// </summary>
    private void PinArguments(CallExpr c, string name, KnType[] paramTypes) {
        if (c.Args.Count != paramTypes.Length) {
            Error(c.Pos, $"'{name}' expects {paramTypes.Length} argument(s), got {c.Args.Count}");
            return;
        }
        for (int i = 0; i < c.Args.Count; i++) {
            Pin(c.Args[i], paramTypes[i], c.Args[i].Pos, $"argument {i + 1} of '{name}'");
        }
    }

    private void CheckArguments(CallExpr c, string name, KnType[] paramTypes) {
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

    /// <summary>
    /// A call of a method that is not one function but a family of them: a builtin type's method
    /// from the standard library (<c>xs.Contains(3)</c>, <c>s.Split(",")</c>) or a class's method
    /// with type parameters of its own (<c>b.Map[string](f)</c>). All of them are one thing - a
    /// function whose first arguments are the receiver - so this resolves the call to that
    /// function's instance and puts the receiver in front: what the interpreter and the C++ backend
    /// see afterwards is an ordinary call, and neither of them needs to know a method was involved.
    ///
    /// The owner's own type arguments fill the function's leading type parameters (the list's
    /// element type, the box's <c>T</c>), so only the ones the receiver cannot supply are written:
    /// <c>xs.Map[string](f)</c>, <c>b.Map[string](f)</c>. Null when the receiver's type has no such
    /// method, which leaves the ordinary lookup - and its "has no method" error - to answer.
    /// </summary>
    private KnType? CheckTemplateMethodCall(CallExpr c, SelectorExpr sel, KnType receiver) {
        // the owner of the method and the type arguments the receiver supplies for it
        string owner;
        var ownerArgs = new List<KnType>();
        string display;
        switch (receiver.Kind) {
            case TypeKind.List:
                owner = "List";
                display = owner + "." + sel.Name;
                ownerArgs.Add(receiver.ElemType ?? KnType.Error);
                break;
            case TypeKind.Map:
                owner = "Map";
                display = owner + "." + sel.Name;
                ownerArgs.Add(receiver.KeyType ?? KnType.Error);
                ownerArgs.Add(receiver.ElemType ?? KnType.Error);
                break;
            // a builtin type the standard library gave methods to: 'impl string', 'impl int64'
            case TypeKind.String or TypeKind.Int or TypeKind.Int32 or TypeKind.Float or TypeKind.Bool:
                owner = receiver.Display;
                display = owner + "." + sel.Name;
                break;
            case TypeKind.Class:
                if (!_result.Classes.TryGetValue(receiver.ClassName!, out var cls)) return null;
                owner = _result.OwnerKeyOf(cls);
                display = cls.Name + "." + sel.Name;
                ownerArgs.AddRange(cls.TypeArguments);
                break;
            default:
                return null;
        }
        if (!_methodTemplates.TryGetValue((owner, sel.Name), out var template)) return null;
        var decl = template.Decl;
        int receiverArgs = template.ReceiverArgs;

        var argTypes = new List<KnType>(ownerArgs);
        var argRefs = ownerArgs.Select(t => ToTypeRef(t, sel.Pos)).ToList();
        // anything written in brackets is the rest of the type arguments: 'xs.Map[string](f)'
        foreach (var written in c.TypeArgs) {
            var resolved = ResolveType(written);
            if (resolved.Kind == TypeKind.Error) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            argTypes.Add(resolved);
            argRefs.Add(written);
        }
        int wanted = decl.TypeParams.Count;
        // The receiver already filled the class's parameters in. The method's own may be left out
        // too: the arguments say what they are, exactly as they do for a generic function.
        bool argsChecked = false;
        if (c.TypeArgs.Count == 0 && wanted > ownerArgs.Count) {
            int expectedArgs = decl.Params.Count - receiverArgs;
            if (c.Args.Count != expectedArgs) {
                Error(c.Pos, $"'{sel.Name}' expects {expectedArgs} argument(s), got {c.Args.Count}");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            var given = new List<KnType>();
            foreach (var a in c.Args) given.Add(CheckExpr(a));
            argsChecked = true;
            var prebound = new Dictionary<string, KnType>(StringComparer.Ordinal);
            for (int i = 0; i < ownerArgs.Count && i < decl.TypeParams.Count; i++) {
                prebound[decl.TypeParams[i].Name] = ownerArgs[i];
            }
            var patterns = decl.Params.Skip(receiverArgs).Select(p => p.Type).ToList();
            var inferred = InferTypeArguments(decl.TypeParams, patterns, decl.Where, given, prebound, sel.Pos);
            if (inferred == null) {
                int ownCount = wanted - template.OwnerParams;
                string example = $"{sel.Name}[" + string.Join(", ", Enumerable.Repeat("int64", Math.Max(ownCount, 0))) + "]";
                Error(c.Pos, $"'{display}' is generic and its type arguments cannot be inferred from the arguments: " +
                             $"write them out, e.g. {example}(...)");
                return KnType.Error;
            }
            for (int i = ownerArgs.Count; i < inferred.Count; i++) {
                argTypes.Add(inferred[i]);
                argRefs.Add(ToTypeRef(inferred[i], sel.Pos));
            }
        }
        if (argTypes.Count != wanted) {
            int own = wanted - template.OwnerParams;
            string example = $"{sel.Name}[" + string.Join(", ", Enumerable.Repeat("int64", Math.Max(own, 0))) + "]";
            Error(c.Pos, argTypes.Count > wanted
                ? $"'{display}' takes {own} type argument(s), got {c.TypeArgs.Count}"
                : $"'{display}' needs the type parameters the owner cannot supply: write {example}(...)");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }

        if (!Visible(decl.IsPublic, decl.File)) {
            Error(sel.Pos, $"method '{sel.Name}' is private to package '{PackageOf(decl.File)}' (declared in {decl.File})");
        }
        // the package that declared the method is used by calling it, even though the call never
        // names it: 's.Split(",")' is what 'import "std/strings"' is for
        MarkImportUsedFor(decl.File);
        FuncInfo? instance;
        if (wanted == 0) {
            // a method on a builtin scalar: one function, nothing to instantiate
            _result.Functions.TryGetValue(Qualified(decl.Name, decl.File), out instance);
        } else {
            instance = InstantiateFunction(decl, argTypes, argRefs, c.Pos);
        }
        if (instance == null) {
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        // a method of a builtin type that has no type parameters ('"x".ToUpper()') is one plain
        // function, not an instance of anything: there is nothing to say about what it became
        UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, instance.Symbol,
            instance.IsInstance ? instance.Name : null);
        instance.ReceiverSlots = receiverArgs;      // what an editor leaves out of the signature

        // the receiver is passed once for each name the body may use ('this', and the receiver's own
        // name when the method was written with one), so only what the author wrote is checked here
        int expected = instance.ParamTypes.Length - receiverArgs;
        if (c.Args.Count != expected) {
            Error(c.Pos, $"'{sel.Name}' expects {expected} argument(s), got {c.Args.Count}");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        for (int i = receiverArgs - 1; i >= 0; i--) c.Args.Insert(0, sel.Target);
        for (int i = receiverArgs; i < c.Args.Count; i++) {
            if (!argsChecked) CheckExpr(c.Args[i]);
            Pin(c.Args[i], instance.ParamTypes[i], c.Args[i].Pos, $"argument {i - receiverArgs + 1} of '{sel.Name}'");
        }
        _result.For(c).PackageRef = instance.Name;
        return instance.ReturnType;
    }

    /// <summary>
    /// An extension method from an <c>impl Iterator[T]</c> block. The receiver's trait instance
    /// supplies the block's type parameters (<c>T</c>) and the receiver's own static type supplies
    /// <c>I</c>, so calls stay statically dispatched and monomorphized. Null when the receiver
    /// implements no generic trait with such an extension method.
    /// </summary>
    private KnType? CheckTraitExtensionCall(CallExpr c, SelectorExpr sel, KnType receiver) {
        // Every generic trait the receiver implements is a place the method may live: a class can
        // implement more than one ('Iterator[int64]' and, say, 'Named[int64]'), and which of them
        // owns the name is decided by the name - not by the order the impls were declared in.
        var candidates = new List<TraitInfo>();
        if (receiver.IsTrait && receiver.TraitName != null &&
            _result.Traits.TryGetValue(receiver.TraitName, out var trait) && trait.Template != null) {
            candidates.Add(trait);
        } else if (receiver.IsClass && receiver.ClassName != null &&
                   _result.Classes.TryGetValue(receiver.ClassName, out var cls)) {
            foreach (var impl in cls.Impls) {
                if (impl.Trait.Template != null) candidates.Add(impl.Trait);
            }
        }
        TraitInfo? found = null;
        MethodTemplate? template = null;
        foreach (var candidate in candidates) {
            var candidateTemplate = candidate.Template!;
            string candidateStored = Qualified(candidateTemplate.Name, candidateTemplate.File);
            if (!_traitExtensionTemplates.TryGetValue((candidateStored, sel.Name), out var match)) continue;
            if (found != null) {
                Error(sel.Pos, $"'{sel.Name}' is an extension method of both '{found.Template!.Name}' and " +
                               $"'{candidateTemplate.Name}', and {receiver.Display} implements both - " +
                               "call it on a value whose type names one of them");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            found = candidate;
            template = match;
        }
        if (found?.Template == null || template == null) return null;

        var decl = template.Decl;
        int wanted = decl.TypeParams.Count;
        var argTypes = new List<KnType>();
        var argRefs = new List<TypeRef>();
        argTypes.AddRange(found.TypeArguments);
        foreach (var a in found.TypeArguments) argRefs.Add(ToTypeRef(a, sel.Pos));
        argTypes.Add(receiver);
        argRefs.Add(ToTypeRef(receiver, sel.Pos));
        foreach (var written in c.TypeArgs) {
            var resolved = ResolveType(written);
            if (resolved.Kind == TypeKind.Error) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            argTypes.Add(resolved);
            argRefs.Add(written);
        }
        bool argsChecked = false;
        if (c.TypeArgs.Count == 0 && wanted > argTypes.Count) {
            int expected = decl.Params.Count - template.ReceiverArgs;
            if (c.Args.Count != expected) {
                Error(c.Pos, $"'{sel.Name}' expects {expected} argument(s), got {c.Args.Count}");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            var given = new List<KnType>();
            foreach (var a in c.Args) given.Add(CheckExpr(a));
            argsChecked = true;
            var prebound = new Dictionary<string, KnType>(StringComparer.Ordinal);
            for (int i = 0; i < argTypes.Count && i < decl.TypeParams.Count; i++) {
                prebound[decl.TypeParams[i].Name] = argTypes[i];
            }
            var patterns = decl.Params.Skip(template.ReceiverArgs).Select(p => p.Type).ToList();
            var inferred = InferTypeArguments(decl.TypeParams, patterns, decl.Where, given, prebound, sel.Pos);
            if (inferred == null) {
                int ownCount = wanted - argTypes.Count;
                string example = $"{sel.Name}[" + string.Join(", ", Enumerable.Repeat("int64", Math.Max(ownCount, 0))) + "]";
                Error(c.Pos, $"'{sel.Name}' is generic and its type arguments cannot be inferred from the arguments: " +
                             $"write them out, e.g. {example}(...)");
                return KnType.Error;
            }
            for (int i = argTypes.Count; i < inferred.Count; i++) {
                argTypes.Add(inferred[i]);
                argRefs.Add(ToTypeRef(inferred[i], sel.Pos));
            }
        }
        if (argTypes.Count != wanted) {
            int own = wanted - template.OwnerParams - 1;
            string example = $"{sel.Name}[" + string.Join(", ", Enumerable.Repeat("int64", Math.Max(own, 0))) + "]";
            Error(c.Pos, argTypes.Count > wanted
                ? $"'{sel.Name}' takes {own} type argument(s), got {c.TypeArgs.Count}"
                : $"'{sel.Name}' needs the type parameters the receiver cannot supply: write {example}(...)");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        if (!Visible(decl.IsPublic, decl.File)) {
            Error(sel.Pos, $"method '{sel.Name}' is private to package '{PackageOf(decl.File)}' (declared in {decl.File})");
        }
        MarkImportUsedFor(decl.File);
        var instance = InstantiateFunction(decl, argTypes, argRefs, c.Pos);
        if (instance == null) {
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, instance.Symbol,
            instance.IsInstance ? instance.Name : null);
        instance.ReceiverSlots = template.ReceiverArgs;
        int expectedArgs = instance.ParamTypes.Length - template.ReceiverArgs;
        if (c.Args.Count != expectedArgs) {
            Error(c.Pos, $"'{sel.Name}' expects {expectedArgs} argument(s), got {c.Args.Count}");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        c.Args.Insert(0, sel.Target);
        for (int i = template.ReceiverArgs; i < c.Args.Count; i++) {
            if (!argsChecked) CheckExpr(c.Args[i]);
            Pin(c.Args[i], instance.ParamTypes[i], c.Args[i].Pos, $"argument {i - template.ReceiverArgs + 1} of '{sel.Name}'");
        }
        _result.For(c).PackageRef = instance.Name;
        return instance.ReturnType;
    }

    private KnType CheckMethodCall(CallExpr c, SelectorExpr sel) {
        if (sel.Name.Length == 0) {
            CheckExpr(sel.Target);
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        // 'shapes.Distance(a, b)': calling a function of an imported package
        if (sel.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null) {
            var import = ImportBinding(qualifier.Name);
            if (import != null) return CheckPackageCall(c, sel, qualifier, import);
        }
        // 'Point.new(1, 2)': a static function, called through the class name
        if (ResolveClassTarget(sel.Target) is { } staticOwner) {
            return CheckStaticCall(c, sel, staticOwner.Class, staticOwner.Import, staticOwner.Package);
        }

        var targetType = CheckExpr(sel.Target);
        bool targetNullable = IsNullable(sel.Target);
        if (targetType.Kind == TypeKind.Error) return KnType.Error;
        if (sel.IsNullSafe && !targetType.IsReference) {
            Error(sel.Pos, $"'?.' needs a reference operand, but {targetType.Display} can never be nil");
            return KnType.Error;
        }
        // a call through a trait-typed value: the signature is the trait's, the implementation is
        // whatever class the value turns out to be at run time (dynamic dispatch)
        if (targetType.IsTrait) {
            var trait = _result.Traits[targetType.TraitName!];
            if (trait.MethodOf(sel.Name, out _) is not { } signature) {
                // a trait value can still call an extension method of its trait template
                if (CheckTraitExtensionCall(c, sel, targetType) is { } fromTrait) return fromTrait;
                UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, null);
                Error(sel.Pos, $"trait '{trait.Name}' has no method '{sel.Name}'");
                return KnType.Error;
            }
            UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, signature.Symbol);
            CheckArguments(c, $"{trait.Name}.{sel.Name}", signature.ParamTypes);
            if (sel.IsNullSafe || targetNullable) {
                MarkNullable(c);
                return Lifted(signature.ReturnType);
            }
            return signature.ReturnType;
        }
        // extension methods of a generic trait (impl Iterator[T]): statically dispatched on the
        // receiver's concrete type, so the pipeline monomorphizes without virtual calls
        if (CheckTraitExtensionCall(c, sel, targetType) is { } fromTraitExt) return fromTraitExt;
        // a method that is a family of functions rather than one: a builtin type's method from the
        // standard library, or a class's method with type parameters of its own. The receiver
        // becomes the first argument of the function it is resolved to.
        if (CheckTemplateMethodCall(c, sel, targetType) is { } fromTemplate) return fromTemplate;
        if (!targetType.IsClass) {
            Error(sel.Pos, $"type {targetType.Display} has no method '{sel.Name}'");
            return KnType.Error;
        }
        var cls = _result.Classes[targetType.ClassName!];
        if (!cls.Methods.TryGetValue(sel.Name, out var method)) {
            UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, null);
            Error(sel.Pos, $"class '{cls.Name}' has no method '{sel.Name}'");
            return KnType.Error;
        }
        UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, method.Symbol ?? cls.Symbol, InstanceOf(cls));
        if (!Visible(method.IsPublic, method.File)) {
            Error(sel.Pos, $"method '{sel.Name}' of class '{cls.Name}' is private to package '{PackageOf(method.File)}' (declared in {method.File})");
        }
        CheckArguments(c, $"{cls.Name}.{sel.Name}", method.ParamTypes);
        if (sel.IsNullSafe || targetNullable) {
            MarkNullable(c);
            return Lifted(method.ReturnType);
        }
        return method.ReturnType;
    }

    /// <summary>
    /// The type of a value read through a null-safe chain: a value type becomes <c>Nullable[T]</c>
    /// (it can be nil), while a reference type can hold nil anyway and stays as it is.
    /// </summary>
    private static KnType Lifted(KnType type) {
        if (type.IsReference || type.IsNullableType || type.Kind == TypeKind.Error) return type;
        return KnType.NullableOf(type);
    }

    /// <summary>
    /// <c>shapes.Limit</c>: a global of an imported package, named through the package. Only
    /// <c>public</c> declarations cross a package boundary.
    /// </summary>
    private KnType CheckPackageMember(SelectorExpr sel, IdentExpr qualifier, Knot.Modules.ResolvedImport import) {
        import.Used = true;
        RecordPackageRef(qualifier.Pos, qualifier.Name, import);
        string packageName = import.Target.Name ?? import.Target.DefaultName;
        string qualified = packageName + "." + sel.Name;
        var namePos = sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos;

        if (_result.Globals.TryGetValue(qualified, out var global)) {
            UseSymbol(sel.Name, namePos, global.Symbol);
            _result.For(sel).PackageRef = qualified;
            if (!Visible(global.IsPublic, global.File)) {
                Error(sel.Pos, $"'{sel.Name}' is private to package '{PackageOf(global.File)}' (declared in {global.File})");
                return KnType.Error;
            }
            return global.Type;
        }
        UseSymbol(sel.Name, namePos, null);
        if (_result.Functions.ContainsKey(qualified) || _genericFunctions.ContainsKey(qualified)) {
            Error(sel.Pos, $"'{sel.Name}' is a function of package '{packageName}': call it as {qualifier.Name}.{sel.Name}(...)");
            return KnType.Error;
        }
        if (_result.Classes.ContainsKey(qualified) || _genericClasses.ContainsKey(qualified)) {
            Error(sel.Pos, $"'{sel.Name}' is a class of package '{packageName}': use '{qualifier.Name}.{sel.Name}' as a type");
            return KnType.Error;
        }
        Error(sel.Pos, $"package '{packageName}' has no name '{sel.Name}'");
        return KnType.Error;
    }

    /// <summary><c>shapes.Distance(a, b)</c> / <c>shapes.First[int64](xs, 0)</c>: a function of an imported package.</summary>
    private KnType CheckPackageCall(CallExpr c, SelectorExpr sel, IdentExpr qualifier, Knot.Modules.ResolvedImport import) {
        import.Used = true;
        RecordPackageRef(qualifier.Pos, qualifier.Name, import);
        string packageName = import.Target.Name ?? import.Target.DefaultName;
        string qualified = packageName + "." + sel.Name;
        var namePos = sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos;

        if (_genericFunctions.TryGetValue(qualified, out var generic)) {
            UseSymbol(sel.Name, namePos, _genericFunctionSymbols.TryGetValue(qualified, out var symbol) ? symbol : null);
            if (c.TypeArgs.Count == 0) {
                string example = $"{qualifier.Name}.{sel.Name}[" +
                                 string.Join(", ", generic.TypeParams.Select(_ => "int64")) + "]";
                Error(c.Pos, $"'{qualified}' is generic: the type arguments must be written explicitly, e.g. {example}(...)");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            if (c.TypeArgs.Count != generic.TypeParams.Count) {
                Error(c.Pos, $"'{qualified}' needs {generic.TypeParams.Count} type argument(s), got {c.TypeArgs.Count}");
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            var argTypes = c.TypeArgs.Select(ResolveType).ToList();
            if (argTypes.Any(t => t.Kind == TypeKind.Error)) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            if (!Visible(generic.IsPublic, generic.File)) {
                Error(sel.Pos, $"function '{sel.Name}' is private to package '{PackageOf(generic.File)}' (declared in {generic.File})");
            }
            var instance = InstantiateFunction(generic, argTypes, c.TypeArgs, c.Pos);
            if (instance == null) {
                foreach (var a in c.Args) CheckExpr(a);
                return KnType.Error;
            }
            NoteInstance(sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, instance.Name);
            CheckArguments(c, InstanceName(qualified, argTypes), instance.ParamTypes);
            _result.For(c).PackageRef = instance.Name;
            return instance.ReturnType;
        }

        if (_result.Functions.TryGetValue(qualified, out var fn)) {
            UseSymbol(sel.Name, namePos, fn.Symbol);
            _result.For(c).PackageRef = fn.Name;
            if (!Visible(fn.IsPublic, fn.File)) {
                Error(sel.Pos, $"function '{sel.Name}' is private to package '{PackageOf(fn.File)}' (declared in {fn.File})");
            }
            CheckArguments(c, qualified, fn.ParamTypes);
            return fn.ReturnType;
        }

        UseSymbol(sel.Name, namePos, null);
        if (_result.Globals.ContainsKey(qualified)) {
            Error(sel.Pos, $"'{qualified}' is a value, not a function");
            return KnType.Error;
        }
        if (_result.Classes.ContainsKey(qualified) || _genericClasses.ContainsKey(qualified)) {
            Error(sel.Pos, $"class '{qualified}' cannot be called; use '{qualified}{{...}}' to construct one");
            return KnType.Error;
        }
        Error(sel.Pos, $"package '{packageName}' has no function '{sel.Name}'");
        return KnType.Error;
    }

    /// <summary>
    /// <c>x is T</c>: true when the value is a T at run time. Knot has no inheritance, so most
    /// combinations are already decided by the static type and are folded here; what is left is
    /// the interesting half - a trait-typed value tested against a class or another trait, where
    /// only the value's own class can answer.
    /// </summary>
    /// <summary>
    /// A function literal. It is checked like a function body, except that the scope it closes
    /// over is the enclosing one: that is what makes the captured names resolve, and (in the
    /// interpreter) what makes them <em>shared</em> rather than copied. The result is a value of
    /// the function type its signature gives.
    /// </summary>
    private KnType CheckFuncLiteral(FuncLitExpr lit) {
        var parameters = lit.Params.Select(p => ResolveType(p.Type)).ToList();
        if (parameters.Any(p => p.Kind == TypeKind.Error)) return KnType.Error;
        var returnType = lit.ReturnType == null ? KnType.Void : ResolveType(lit.ReturnType);
        if (returnType.Kind == TypeKind.Error) return KnType.Error;

        string name = $"closure@{lit.Pos.Line}";
        var decl = new FuncDecl(lit.Pos, name, isPublic: false, _currentFile, null, lit.Params, lit.ReturnType, lit.Body) {
            NamePos = lit.Pos,
        };
        var info = new FuncInfo(name, false, _currentFile, lit.Pos, decl) {
            ParamNames = lit.Params.Select(p => p.Name).ToArray(),
            ParamTypes = parameters.ToArray(),
            ReturnType = returnType,
        };
        _result.For(lit).Literal = info;

        // the body is checked with the enclosing scope as its parent
        var savedScope = _scope;
        var savedFunction = _currentFunction;
        var savedCallable = _currentCallableSymbol;
        int savedLoopDepth = _loopDepth;
        _scope = new Scope(savedScope);
        _currentFunction = info;
        _currentCallableSymbol = DeclareSymbol(name, SymbolKind.Function,
            lit.Pos, lit.Pos, returnType, false, null, lit.End);
        info.Symbol = _currentCallableSymbol;
        _loopDepth = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lit.Params.Count; i++) {
            var p = lit.Params[i];
            if (!seen.Add(p.Name)) Error(p.NamePos.Line > 0 ? p.NamePos : p.Pos, $"duplicate parameter '{p.Name}'");
            var symbol = DeclareSymbol(p.Name, SymbolKind.Parameter,
                p.NamePos.Line > 0 ? p.NamePos : p.Pos, p.Pos, parameters[i], false, info.Symbol, p.Type.End);
            info.ParameterSymbols.Add(symbol);
            _scope.Define(p.Name, parameters[i], isConst: false, symbol);
        }
        try {
            CheckStmt(lit.Body);
            if (returnType.Kind != TypeKind.Void && returnType.Kind != TypeKind.Error && !DefinitelyReturns(lit.Body)) {
                Error(lit.Pos, $"a function literal that returns {returnType.Display} must end with a return statement");
            }
        } finally {
            _scope = savedScope;
            _currentFunction = savedFunction;
            _currentCallableSymbol = savedCallable;
            _loopDepth = savedLoopDepth;
        }
        return KnType.FunctionOf(parameters, returnType == KnType.Void ? null : returnType);
    }
    private KnType CheckIs(IsExpr isExpr) {
        var target = CheckExpr(isExpr.Target);
        var wanted = ResolveType(isExpr.Type);
        var check = new IsCheck(wanted);
        _result.For(isExpr).Is = check;
        if (target.Kind == TypeKind.Error || wanted.Kind == TypeKind.Error) {
            check.Static = true;
            return Set(isExpr, KnType.Bool);
        }

        // '' is never a value of any type
        if (target.Kind == TypeKind.Nil) {
            check.Static = true;
            check.Result = false;
            return Set(isExpr, KnType.Bool);
        }
        // untyped constants are int64 / float64 by the time they reach a value
        var staticType = target.IsUntyped ? (target.Kind == TypeKind.UntypedInt ? KnType.Int : KnType.Float) : target;

        if (staticType.SameAs(wanted)) {
            check.Static = true;
            check.Result = true;
            return Set(isExpr, KnType.Bool);
        }
        // a class value's own class is its static type (there is no inheritance to surprise us),
        // so testing it against a trait is an impl lookup and against another class is false
        if (staticType.IsClass && wanted.IsTrait) {
            check.Static = true;
            check.Result = ImplementsTrait(staticType.ClassName!, wanted.TraitName!);
            return Set(isExpr, KnType.Bool);
        }
        if (staticType.IsClass && wanted.IsClass) {
            check.Static = true;
            check.Result = false;
            return Set(isExpr, KnType.Bool);
        }
        // two different value types, containers, tuples: the static type answers
        if (!staticType.IsTrait && !wanted.IsTrait && !wanted.IsClass) {
            check.Static = true;
            check.Result = false;
            return Set(isExpr, KnType.Bool);
        }
        if (!staticType.IsTrait && !staticType.IsClass) {
            check.Static = true;
            check.Result = false;
            return Set(isExpr, KnType.Bool);
        }
        // a trait-typed value and a trait: a class can implement both, so only the value knows
        return Set(isExpr, KnType.Bool);
    }

    /// <summary>
    /// The variable an <c>if x is T</c> narrows inside one of its branches, and the type it narrows
    /// to. <paramref name="negated"/> asks for the else side: '<c>if !(x is T)</c>' narrows there,
    /// and '<c>if x is T</c>' narrows in the then branch.
    /// </summary>
    private (string Name, KnType Type)? NarrowedBy(Expr cond, bool negated) {
        bool flipped = false;
        while (cond is UnaryExpr { Op: "!" } u) {
            flipped = !flipped;
            cond = u.Operand;
        }
        if (cond is not IsExpr isExpr || isExpr.Target is not IdentExpr id) return null;
        if (negated == !flipped) return null;                    // narrowing belongs to the other branch
        if (_result.IsCheckAt(isExpr) is not { } check) return null;
        if (check.Static) return null;                            // nothing to narrow: it was already decided
        if (check.Type.Kind == TypeKind.Error || check.Type.IsTrait) return null;   // only a class/builtin type
        return (id.Name, check.Type);
    }
    private KnType CheckSelector(SelectorExpr sel) {
        // 'x.' with the name still being typed: the parser reported the missing name and kept the
        // selector so the receiver is checked - its type is what an editor completes against - but
        // there is nothing to look up and nothing more to say about it
        if (sel.Name.Length == 0) {
            CheckExpr(sel.Target);
            return KnType.Error;
        }
        // 'pkg.Name': a constant or variable of an imported package, named through the package
        if (sel.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null) {
            var import = ImportBinding(qualifier.Name);
            if (import != null) return CheckPackageMember(sel, qualifier, import);
        }
        // 'Point.new' used as a value: a static function is a function value
        if (ResolveClassTarget(sel.Target) is { } staticOwner) {
            return CheckStaticValue(sel, staticOwner.Class, staticOwner.Import, staticOwner.Package);
        }

        var targetType = CheckExpr(sel.Target);
        bool targetNullable = IsNullable(sel.Target);
        if (targetType.Kind == TypeKind.Error) return KnType.Error;

        // C# aligned members of Nullable[T]
        if (targetType.IsNullableType) {
            switch (sel.Name) {
                case "HasValue":
                    return KnType.Bool;
                case "Value":
                    return targetType.Underlying!;
                default:
                    Error(sel.Pos, $"Nullable[{targetType.Underlying!.Display}] has no member '{sel.Name}' (only 'HasValue', 'Value' and '??')");
                    return KnType.Error;
            }
        }

        // tuple elements: t.Item2 (always) and t.sum (when the type carries the name)
        if (targetType.IsTuple) {
            if (sel.IsNullSafe) {
                Error(sel.Pos, "'?.' cannot be used on a tuple: a tuple value is never nil");
                return KnType.Error;
            }
            int elementIndex = ResolveTupleMember(targetType, sel.Name);
            if (elementIndex < 0) {
                string items = string.Join(", ", Enumerable.Range(1, targetType.Elements!.Count).Select(i => $"Item{i}"));
                var named = targetType.ElementNames?.Where(n => n != null).ToList();
                string hint = named is { Count: > 0 }
                    ? $" (elements are {items}, named {string.Join(", ", named)})"
                    : $" (elements are {items})";
                Error(sel.Pos, $"{targetType.Display} has no element '{sel.Name}'{hint}");
                return KnType.Error;
            }
            _result.For(sel).TupleIndex = elementIndex;
            return targetType.Elements![elementIndex];
        }

        if (sel.IsNullSafe && !targetType.IsReference) {
            Error(sel.Pos, $"'?.' needs a reference operand, but {targetType.Display} can never be nil");
            return KnType.Error;
        }
        // a trait value exposes only the trait's methods: the properties of a class are not part
        // of the promise the trait makes, so there is nothing to look up here
        if (targetType.IsTrait) {
            var trait = _result.Traits[targetType.TraitName!];
                if (trait.MethodOf(sel.Name, out _) is { } signature) {
                UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, signature.Symbol);
                Error(sel.Pos, $"method '{sel.Name}' of trait '{trait.Name}' must be called: '{sel.Name}(...)'");
                return KnType.Error;
            }
            Error(sel.Pos, $"trait '{trait.Name}' has no property '{sel.Name}' " +
                           $"(a {trait.Name} value only exposes the trait's methods)");
            return KnType.Error;
        }
        if (!targetType.IsClass) {
            Error(sel.Pos, $"type {targetType.Display} has no property '{sel.Name}'");
            return KnType.Error;
        }
        var cls = _result.Classes[targetType.ClassName!];
        if (cls.PropertyByName.TryGetValue(sel.Name, out var property)) {
            // through an instance the property's type is that instance's, not the template's
            UseSymbol(sel.Name, sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos, property.Symbol, InstanceOf(cls));
            CheckPropertyVisible(cls, property, sel.Pos);
            if (!property.HasGetter) {
                Error(sel.Pos, $"property '{sel.Name}' of class '{cls.Name}' has no getter (it can only be assigned)");
                return KnType.Error;
            }
            // '?.' starts a null-safe chain: everything read through it may be nil
            if (sel.IsNullSafe || targetNullable) {
                MarkNullable(sel);
                return Lifted(property.Type);
            }
            return property.Type;
        }
        if (cls.HasMethod(sel.Name)) {
            Error(sel.Pos, $"method '{sel.Name}' of class '{cls.Name}' must be called: '{sel.Name}(...)'");
            return KnType.Error;
        }
        Error(sel.Pos, $"class '{cls.Name}' has no property or method '{sel.Name}'");
        return KnType.Error;
    }

    /// <summary>Checks a branch with one name temporarily narrowed to a better type.</summary>
    private void CheckNarrowed(Stmt branch, (string Name, KnType Type)? narrowing) {
        if (narrowing is not { } narrowed) {
            CheckStmt(branch);
            return;
        }
        var local = _scope.Lookup(narrowed.Name);
        var saved = _scope;
        _scope = new Scope(saved);
        // the same symbol, a sharper type: completion, hover and the backends keep seeing one variable
        _scope.Define(narrowed.Name, narrowed.Type, local?.IsConst ?? false, local?.Symbol);
        CheckStmt(branch);
        _scope = saved;
    }
    private void CheckPropertyVisible(ClassInfo cls, PropertyInfo property, SourcePos usePos) {
        if (Visible(property.IsPublic, cls.File)) return;
        Error(usePos, $"property '{property.Name}' of class '{cls.Name}' is private to package '{PackageOf(cls.File)}' (declared in {cls.File})");
    }

    private KnType CheckTupleLiteral(TupleLitExpr lit) {
        var type = ResolveType(lit.Type);
        if (!type.IsTuple) {
            foreach (var item in lit.Items) CheckExpr(item.Value);
            return KnType.Error;
        }
        var elements = type.Elements!;
        if (lit.Items.Count != elements.Count) {
            Error(lit.Pos, $"{type.Display} needs {elements.Count} element(s), got {lit.Items.Count}");
            foreach (var item in lit.Items) CheckExpr(item.Value);
            return KnType.Error;
        }
        var names = type.ElementNames;
        for (int i = 0; i < lit.Items.Count; i++) {
            var item = lit.Items[i];
            if (item.Name != null) {
                int index = IndexOfTupleName(names, item.Name);
                if (index < 0) {
                    Error(item.Pos, $"{type.Display} has no element named '{item.Name}'");
                    CheckExpr(item.Value);
                    continue;
                }
                CheckExpr(item.Value);
                Pin(item.Value, elements[index], item.Value.Pos, $"element '{item.Name}' of {type.Display}");
                continue;
            }
            CheckExpr(item.Value);
            Pin(item.Value, elements[i], item.Value.Pos, $"element {i + 1} of {type.Display}");
        }
        return type;
    }

    private static int IndexOfTupleName(IReadOnlyList<string?>? names, string name) {
        if (names == null) return -1;
        for (int i = 0; i < names.Count; i++) {
            if (names[i] == name) return i;
        }
        return -1;
    }

    /// <summary>
    /// Resolves <c>t.Item2</c> / <c>t.sum</c> on a tuple; returns the element index or -1.
    /// </summary>
    private static int ResolveTupleMember(KnType tuple, string member) {
        if (member.StartsWith("Item", StringComparison.Ordinal) && member.Length > 4 &&
            int.TryParse(member.AsSpan(4), out int position) && position >= 1 && position <= tuple.Elements!.Count) {
            return position - 1;
        }
        return IndexOfTupleName(tuple.ElementNames, member);
    }

    private KnType CheckIndex(IndexExpr idx) {
        var target = CheckExpr(idx.Target);
        if (target.Kind == TypeKind.Error) {
            foreach (var index in idx.Indices) CheckExpr(index);
            return KnType.Error;
        }
        if (target.Kind == TypeKind.List) {
            if (!CheckSingleIndex(idx, "a list")) return KnType.Error;
            CheckExpr(idx.Indices[0]);
            Pin(idx.Indices[0], KnType.Int, idx.Indices[0].Pos, $"an index into {target.Display}");
            return target.ElemType!;
        }
        if (target.Kind == TypeKind.Map) {
            if (!CheckSingleIndex(idx, "a map")) return KnType.Error;
            CheckExpr(idx.Indices[0]);
            Pin(idx.Indices[0], target.KeyType!, idx.Indices[0].Pos, $"a key of {target.Display}");
            return target.ElemType!;
        }
        if (target.Kind == TypeKind.String) {
            // s[i] is the byte at offset i, as a number: a string is a sequence of UTF-8 bytes and
            // its length is a byte length, so the index is a byte offset like the one a range
            // loop over the string hands out. (A byte is not text, so it is an int64: the
            // character at that offset is what 'for _, ch := range s' gives.)
            if (!CheckSingleIndex(idx, "a string")) return KnType.Error;
            CheckExpr(idx.Indices[0]);
            Pin(idx.Indices[0], KnType.Int, idx.Indices[0].Pos, "an index into a string");
            return KnType.Int;
        }
        if (target.IsClass) return CheckClassIndex(idx, target, forWrite: false);

        foreach (var index in idx.Indices) CheckExpr(index);
        Error(idx.Pos, $"type {target.Display} cannot be indexed (only List[T], Map[K, V], a string and a class with an 'index' declaration can)");
        return KnType.Error;
    }

    /// <summary>
    /// <c>s[from:to]</c>: a substring in byte offsets, another string (not a view that outlives the
    /// original in any way the program can see). Either side may be left out.
    /// </summary>
    private KnType CheckSlice(SliceExpr slice) {
        var target = CheckExpr(slice.Target);
        if (slice.From != null) {
            CheckExpr(slice.From);
            Pin(slice.From, KnType.Int, slice.From.Pos, "a substring start");
        }
        if (slice.To != null) {
            CheckExpr(slice.To);
            Pin(slice.To, KnType.Int, slice.To.Pos, "a substring end");
        }
        if (target.Kind == TypeKind.Error) return KnType.Error;
        if (target.Kind != TypeKind.String) {
            Error(slice.Pos, $"type {target.Display} cannot be sliced (only a string can: a List[T] has " +
                             "list.Slice(xs, from, to), which copies)");
            return KnType.Error;
        }
        return KnType.String;
    }

    /// <summary>Lists and maps have exactly one index; anything else is a mistake worth naming.</summary>
    private bool CheckSingleIndex(IndexExpr idx, string what) {
        if (idx.Indices.Count == 1) return true;
        foreach (var index in idx.Indices) CheckExpr(index);
        Error(idx.Pos, $"{what} takes one index, got {idx.Indices.Count}");
        return false;
    }

    /// <summary>
    /// <c>g[i]</c> (or <c>g[row, col]</c>) on a class: the indexer's parameters are checked like
    /// arguments, and a read needs a getter / a write a setter.
    /// </summary>
    private KnType CheckClassIndex(IndexExpr idx, KnType target, bool forWrite) {
        var cls = _result.Classes[target.ClassName!];
        if (cls.Indexer is not { } indexer) {
            foreach (var index in idx.Indices) CheckExpr(index);
            Error(idx.Pos, $"class '{cls.Name}' cannot be indexed: give it an 'index(i int64) int64' declaration");
            return KnType.Error;
        }

        if (idx.Indices.Count != indexer.Arity) {
            Error(idx.Pos, $"class '{cls.Name}' is indexed with {indexer.Arity} value(s) ({string.Join(", ", indexer.IndexTypes.Select(t => t.Display))}), got {idx.Indices.Count}");
            foreach (var index in idx.Indices) CheckExpr(index);
            return KnType.Error;
        }
        for (int i = 0; i < idx.Indices.Count; i++) {
            CheckExpr(idx.Indices[i]);
            Pin(idx.Indices[i], indexer.IndexTypes[i], idx.Indices[i].Pos,
                $"index {i + 1} of class '{cls.Name}'");
        }

        if (forWrite) {
            if (!indexer.HasSetter) {
                Error(idx.Pos, $"cannot assign to an element of class '{cls.Name}': its indexer has no 'set'");
                return KnType.Error;
            }
        } else if (!indexer.HasGetter) {
            Error(idx.Pos, $"cannot read an element of class '{cls.Name}': its indexer has no 'get'");
            return KnType.Error;
        }
        return Set(idx, indexer.ElementType);
    }

    /// <summary>The write half of 'g[i] = v': only a class indexer needs a separate check.</summary>
    private KnType CheckIndexAssignable(IndexExpr idx) {
        var target = CheckExpr(idx.Target);
        if (target.Kind == TypeKind.Error) {
            foreach (var index in idx.Indices) CheckExpr(index);
            return KnType.Error;
        }
        if (target.IsClass) return CheckClassIndex(idx, target, forWrite: true);
        return CheckIndex(idx);
    }

    private KnType CheckListLiteral(ListLitExpr lit) {
        var type = ResolveType(lit.Type);
        if (type.Kind != TypeKind.List) {
            foreach (var item in lit.Items) CheckExpr(item);
            return KnType.Error;
        }
        foreach (var item in lit.Items) {
            CheckExpr(item);
            Pin(item, type.ElemType!, item.Pos, $"an element of {type.Display}");
        }
        return type;
    }

    private KnType CheckMapLiteral(MapLitExpr lit) {
        var type = ResolveType(lit.Type);
        if (type.Kind != TypeKind.Map) {
            foreach (var entry in lit.Entries) {
                CheckExpr(entry.Key);
                CheckExpr(entry.Value);
            }
            return KnType.Error;
        }
        foreach (var entry in lit.Entries) {
            CheckExpr(entry.Key);
            Pin(entry.Key, type.KeyType!, entry.Key.Pos, $"a key of {type.Display}");
            CheckExpr(entry.Value);
            Pin(entry.Value, type.ElemType!, entry.Value.Pos, $"a value of {type.Display}");
        }
        return type;
    }

    private KnType CheckClassLiteral(ClassLitExpr cl) {
        // 'Box{v: 1}': the type arguments may be left out - the initializers say what they are,
        // the way a call's arguments say what a generic function's are. Working that out needs
        // the initializers checked, so their types are kept and nothing is checked twice.
        var known = new Dictionary<FieldInit, KnType>();
        var literalType = cl.Type.Args.Count == 0 && GenericClassOfLiteral(cl.Type) is { } generic
            ? InferClassLiteral(cl, generic, known)
            : ResolveType(cl.Type);
        if (literalType.Kind == TypeKind.Error) {
            foreach (var init in cl.Inits) InitType(init, known);
            return KnType.Error;
        }
        if (!literalType.IsClass) {
            Error(cl.Pos, $"'{cl.Type}' is not a class; only classes, List[T] and Map[K, V] can be built with a literal");
            foreach (var init in cl.Inits) InitType(init, known);
            return KnType.Error;
        }
        var cls = _result.Classes[literalType.ClassName!];
        _result.For(cl).PackageRef = cls.Name;      // the literal builds this class, whatever its local name
        if (!Visible(cls.IsPublic, cls.File)) {
            Error(cl.Pos, $"class '{cls.Name}' is private to package '{PackageOf(cls.File)}' (declared in {cls.File})");
        }

        var assigned = new HashSet<string>();
        int positional = 0;
        foreach (var init in cl.Inits) {
            if (init.Name == null) {
                // positional initializers fill the auto-properties in declaration order
                if (cls.HasComputedProperty) {
                    Error(init.Pos, $"class '{cls.Name}' has computed properties, so its literal must name every value, e.g. {cls.Name}{{x: 1}}");
                    InitType(init, known);
                    continue;
                }
                if (positional >= cls.Properties.Count) {
                    Error(init.Pos, $"too many initializers for class '{cls.Name}' ({cls.Properties.Count} propert{(cls.Properties.Count == 1 ? "y" : "ies")})");
                    InitType(init, known);
                    continue;
                }
                var slot = cls.Properties[positional++];
                InitProperty(cls, slot, init, assigned, known);
                continue;
            }
            if (!cls.PropertyByName.TryGetValue(init.Name, out var property)) {
                Error(init.Pos, $"class '{cls.Name}' has no property named '{init.Name}'");
                InitType(init, known);
                continue;
            }
            InitProperty(cls, property, init, assigned, known);
        }
        return KnType.Class(cls.Name);
    }

    /// <summary>One initializer of a class literal: a backing slot, or a setter call for a computed property.</summary>
    private void InitProperty(ClassInfo cls, PropertyInfo property, FieldInit init, HashSet<string> assigned,
                              Dictionary<FieldInit, KnType> known) {
        if (!assigned.Add(property.Name)) {
            Error(init.Pos, $"duplicate initializer for property '{property.Name}'");
        }
        CheckPropertyVisible(cls, property, init.Pos);
        if (!property.IsAuto && !property.HasSetter) {
            Error(init.Pos, $"property '{property.Name}' of class '{cls.Name}' is read-only (it has no 'set'), so a literal cannot set it");
        }
        InitType(init, known);
        Pin(init.Value, property.Type, init.Value.Pos, $"property '{property.Name}' of class '{cls.Name}'");
    }

    /// <summary>
    /// The type of a literal's initializer, checked once: inference has usually looked at it
    /// already, and checking an expression twice would report whatever is wrong with it twice.
    /// </summary>
    private KnType InitType(FieldInit init, Dictionary<FieldInit, KnType> known) {
        if (known.TryGetValue(init, out var type)) return type;
        var checkedType = CheckExpr(init.Value);
        known[init] = checkedType;
        return checkedType;
    }

    /// <summary>
    /// The generic class a literal's type name points at, when it wrote no type arguments: the
    /// case where the initializers can say what they are. The name is resolved the way
    /// <see cref="ResolveType"/> resolves it - a local name, or 'pkg.Name' through an import -
    /// but nothing is reported here, because the ordinary path reports what is wrong with it.
    /// </summary>
    private ClassDecl? GenericClassOfLiteral(TypeRef type) {
        if (type.Args.Count > 0) return null;
        string storedName;
        int dot = type.Name.IndexOf('.');
        if (dot > 0) {
            var import = ImportBinding(type.Name.Substring(0, dot));
            if (import == null) return null;
            storedName = (import.Target.Name ?? import.Target.DefaultName) + "." + type.Name.Substring(dot + 1);
        } else {
            storedName = LocalRef(type.Name);
            if (!_genericClasses.ContainsKey(storedName)) storedName = type.Name;
        }
        return _genericClasses.TryGetValue(storedName, out var generic) ? generic : null;
    }

    /// <summary>
    /// Works out 'Box{v: 1}' the way a generic call works out its type arguments: each
    /// initializer is the type of the property it fills, matched against the type of the value.
    /// A parameter the initializers do not pin down may still be said by the class's <c>where</c>
    /// form; what is left over has to be written out.
    /// </summary>
    private KnType InferClassLiteral(ClassLitExpr cl, ClassDecl generic, Dictionary<FieldInit, KnType> known) {
        var typeParams = new HashSet<string>(generic.TypeParams.Select(p => p.Name), StringComparer.Ordinal);
        var bindings = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
        int positional = 0;
        foreach (var init in cl.Inits) {
            var valueType = CheckExpr(init.Value);
            known[init] = valueType;
            PropertyDecl? property;
            if (init.Name == null) {
                property = positional < generic.Properties.Count ? generic.Properties[positional] : null;
                positional++;
            } else {
                property = generic.Properties.FirstOrDefault(p => p.Name == init.Name);
            }
            // an initializer that names nothing the class has is reported by the loop below; it
            // just cannot say anything about the type arguments here
            if (property != null) MatchType(property.Type, valueType, typeParams, bindings);
        }
        if (generic.TypeParams.Any(p => !bindings.ContainsKey(p.Name)) && generic.Where != null && _expander != null) {
            var knownShapes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var param in generic.TypeParams) {
                if (bindings.TryGetValue(param.Name, out var already)) knownShapes[param.Name] = DefaultOf(already.Type).Display;
            }
            var claimed = _expander.ProbeBindings(generic.Where, knownShapes);
            if (claimed != null) {
                foreach (var kv in claimed) {
                    if (!typeParams.Contains(kv.Key) || bindings.ContainsKey(kv.Key)) continue;
                    var spelled = ResolveType(TypeShapes.ToTypeRef(Comptime.TypeSyntax.Parse(kv.Value), cl.Type.Pos));
                    if (spelled.Kind != TypeKind.Error) bindings[kv.Key] = new TypeBinding(spelled, false);
                }
            }
        }
        var args = new List<TypeRef>();
        foreach (var param in generic.TypeParams) {
            if (!bindings.TryGetValue(param.Name, out var bound)) {
                string example = $"{generic.Name}[" + string.Join(", ", Enumerable.Repeat("int64", generic.TypeParams.Count)) + "]";
                Error(cl.Pos, $"'{generic.Name}' needs {generic.TypeParams.Count} type argument(s): the initializers cannot infer " +
                              $"them, so write them out, e.g. {example}{{...}}");
                // the literal is unusable, but its own mistakes are still worth saying: they are
                // what the ordinary path would have reported next
                int slot = 0;
                foreach (var init in cl.Inits) {
                    if (init.Name == null) {
                        slot++;
                        if (slot > generic.Properties.Count) {
                            Error(init.Pos, $"too many initializers for class '{generic.Name}' ({generic.Properties.Count} propert{(generic.Properties.Count == 1 ? "y" : "ies")})");
                        }
                        continue;
                    }
                    if (generic.Properties.All(p => p.Name != init.Name)) {
                        Error(init.Pos, $"class '{generic.Name}' has no property named '{init.Name}'");
                    }
                }
                return KnType.Error;
            }
            args.Add(ToTypeRef(bound.Soft ? DefaultOf(bound.Type) : bound.Type, cl.Type.Pos));
        }
        // the class name is written as it was - only the arguments are new - so the ordinary
        // path still sees it, resolves it and counts the use of whatever it names
        var spelledType = new TypeRef(cl.Type.Pos, cl.Type.Name, args) { QualifierPos = cl.Type.QualifierPos };
        return ResolveType(spelledType);
    }

}
