using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

public sealed partial class Checker {
    /// <summary>
    /// Traits first (so a constraint can resolve a name to a trait), then their impl blocks: the
    /// methods an impl writes become ordinary methods of the class, and the trait's defaults are
    /// copied in for whichever methods the impl left out.
    /// </summary>
    /// <summary>
    /// Traits are collected in two passes. The names first, before the classes: a class property
    /// may be typed with a trait (<c>public pet Show</c>), and property types are resolved while
    /// the classes are collected. The method signatures come afterwards, when the classes they
    /// mention exist.
    /// </summary>
    private void CollectTraitNames() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not TraitDecl trait) continue;
                string name = Qualified(trait.Name, trait.File);
                if (_genericTraits.ContainsKey(name) || _result.Traits.ContainsKey(name)) {
                    Error(trait.NamePos, $"trait '{trait.Name}' is already declared at {_genericTraits.GetValueOrDefault(name)?.Pos ?? _result.Traits[name].Pos}");
                    continue;
                }
                if (trait.IsGeneric) {
                    // a template is not a type: it is instantiated wherever it is named with type
                    // arguments, so only the declaration is kept here
                    _genericTraits[name] = trait;
                    // ...but it is still a declaration the editor has to be able to show, hover and
                    // jump to, even if nothing in the program instantiates it: outline entry, one
                    // symbol per type parameter, and one per method
                    var symbol = DeclareSymbol(trait.Name, SymbolKind.Trait,
                        trait.NamePos.Line > 0 ? trait.NamePos : trait.Pos, trait.Pos,
                        KnType.Trait(name), trait.IsPublic, null, trait.End);
                    _genericTraitSymbols[name] = symbol;
                    DeclareTypeParameters(trait, trait.TypeParams, symbol);
                    foreach (var method in trait.Methods) {
                        var methodSymbol = DeclareSymbol(method.Name, SymbolKind.Method,
                            method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
                            KnType.Error, trait.IsPublic, symbol, method.Body?.End ?? method.Pos);
                        methodSymbol.Signature = SignatureOf("func", trait.TypeParams.Select(p => p.Name),
                            method.Params, method.ReturnType);
                    }
                    continue;
                }
                var info = new TraitInfo(name, trait.IsPublic, trait.File, trait.Pos);
                info.Symbol = DeclareSymbol(trait.Name, SymbolKind.Trait,
                    trait.NamePos.Line > 0 ? trait.NamePos : trait.Pos, trait.Pos, KnType.Error, trait.IsPublic, null, trait.End);
                info.Symbol.Signature = "trait " + trait.Name + TypeParameterList(trait.TypeParams);
                _result.Traits[name] = info;
            }
        }
    }

    /// <summary>
    /// Declares one <c>TypeParameter</c> symbol per type parameter of a generic declaration and
    /// records what the declaration does with it.
    ///
    /// This exists because a generic body is only ever *checked* through its monomorphized copies,
    /// where the type arguments have already been substituted in - so the <c>T</c> the author
    /// wrote would never reach the symbol table, and the editor would have nothing to hover,
    /// highlight, complete or rename.
    /// </summary>
    private void DeclareTypeParameters(Node declaration, IReadOnlyList<TypeParamDecl> typeParams, Symbol? owner) {
        if (typeParams.Count == 0) return;
        var byName = new Dictionary<string, Symbol>(StringComparer.Ordinal);
        foreach (var param in typeParams) {
            if (byName.ContainsKey(param.Name)) {
                Error(param.Pos, $"duplicate type parameter '{param.Name}'");
                continue;
            }
            byName[param.Name] = DeclareSymbol(param.Name, SymbolKind.TypeParameter,
                param.Pos, param.Pos, KnType.Error, isPublic: false, owner, param.End);
        }
        var refs = new List<TypeRef>();
        CollectTypeRefs(declaration, refs);
        foreach (var type in refs) {
            if (type.Args.Count == 0 && byName.TryGetValue(type.Name, out var symbol)) {
                UseSymbol(type.Name, type.Pos, symbol);
            }
        }
    }

    /// <summary>Every type written inside a declaration: signatures, member types, locals, literal arguments.</summary>
    private static void CollectTypeRefs(Node? node, List<TypeRef> into) {
        switch (node) {
            case null:
                return;
            case TypeRef type:
                into.Add(type);
                foreach (var arg in type.Args) CollectTypeRefs(arg, into);
                CollectTypeRefs(type.ReturnType, into);
                return;
            case TraitDecl trait:
                foreach (var method in trait.Methods) CollectTypeRefs(method, into);
                return;
            case TraitMethodDecl method:
                foreach (var p in method.Params) CollectTypeRefs(p.Type, into);
                CollectTypeRefs(method.ReturnType, into);
                CollectTypeRefs(method.Body, into);
                return;
            case ClassDecl cls:
                foreach (var property in cls.Properties) CollectTypeRefs(property, into);
                CollectTypeRefs(cls.Indexer, into);
                return;
            case PropertyDecl property:
                CollectTypeRefs(property.Type, into);
                CollectTypeRefs(property.Getter, into);
                CollectTypeRefs(property.Setter, into);
                return;
            case IndexerDecl indexer:
                CollectTypeRefs(indexer.Type, into);
                foreach (var p in indexer.Params) CollectTypeRefs(p.Type, into);
                CollectTypeRefs(indexer.Getter, into);
                CollectTypeRefs(indexer.Setter, into);
                return;
            case ImplDecl impl:
                foreach (var method in impl.Methods) CollectTypeRefs(method, into);
                return;
            case FuncDecl fn:
                if (fn.Receiver != null) CollectTypeRefs(fn.Receiver.Type, into);
                foreach (var p in fn.Params) CollectTypeRefs(p.Type, into);
                CollectTypeRefs(fn.ReturnType, into);
                CollectTypeRefs(fn.Body, into);
                return;
            case BlockStmt block:
                foreach (var stmt in block.Stmts) CollectTypeRefs(stmt, into);
                return;
            case LocalVarDecl decl:
                CollectTypeRefs(decl.Type, into);
                CollectTypeRefs(decl.Init, into);
                return;
            case ShortDeclStmt shortDecl: CollectTypeRefs(shortDecl.Init, into); return;
            case MultiAssignStmt multi: CollectTypeRefs(multi.Value, into); return;
            case AssignStmt assign:
                CollectTypeRefs(assign.Target, into);
                CollectTypeRefs(assign.Value, into);
                return;
            case IncDecStmt incDec: CollectTypeRefs(incDec.Target, into); return;
            case ExprStmt exprStmt: CollectTypeRefs(exprStmt.Value, into); return;
            case IfStmt ifStmt:
                CollectTypeRefs(ifStmt.Cond, into);
                CollectTypeRefs(ifStmt.Then, into);
                CollectTypeRefs(ifStmt.Else, into);
                return;
            case ForStmt forStmt:
                CollectTypeRefs(forStmt.Init, into);
                CollectTypeRefs(forStmt.Cond, into);
                CollectTypeRefs(forStmt.Post, into);
                CollectTypeRefs(forStmt.Body, into);
                return;
            case ForRangeStmt range:
                CollectTypeRefs(range.Subject, into);
                CollectTypeRefs(range.Body, into);
                return;
            case DeferStmt defer: CollectTypeRefs(defer.Call, into); return;
            case ReturnStmt ret:
                foreach (var value in ret.Values) CollectTypeRefs(value, into);
                return;
            case UnaryExpr unary: CollectTypeRefs(unary.Operand, into); return;
            case BinaryExpr binary:
                CollectTypeRefs(binary.Left, into);
                CollectTypeRefs(binary.Right, into);
                return;
            case CallExpr call:
                CollectTypeRefs(call.Callee, into);
                foreach (var typeArg in call.TypeArgs) CollectTypeRefs(typeArg, into);
                foreach (var arg in call.Args) CollectTypeRefs(arg, into);
                return;
            case SelectorExpr selector: CollectTypeRefs(selector.Target, into); return;
            case IsExpr isExpr:
                CollectTypeRefs(isExpr.Target, into);
                CollectTypeRefs(isExpr.Type, into);
                return;
            case IndexExpr index:
                CollectTypeRefs(index.Target, into);
                foreach (var part in index.Indices) CollectTypeRefs(part, into);
                return;
            case SliceExpr slice:
                CollectTypeRefs(slice.Target, into);
                CollectTypeRefs(slice.From, into);
                CollectTypeRefs(slice.To, into);
                return;
            case ListLitExpr listLit:
                CollectTypeRefs(listLit.Type, into);
                foreach (var item in listLit.Items) CollectTypeRefs(item, into);
                return;
            case MapLitExpr mapLit:
                CollectTypeRefs(mapLit.Type, into);
                foreach (var entry in mapLit.Entries) {
                    CollectTypeRefs(entry.Key, into);
                    CollectTypeRefs(entry.Value, into);
                }
                return;
            case TupleLitExpr tupleLit:
                CollectTypeRefs(tupleLit.Type, into);
                foreach (var item in tupleLit.Items) CollectTypeRefs(item.Value, into);
                return;
            case ClassLitExpr classLit:
                CollectTypeRefs(classLit.Type, into);
                foreach (var init in classLit.Inits) CollectTypeRefs(init.Value, into);
                return;
            case FuncLitExpr literal:
                foreach (var p in literal.Params) CollectTypeRefs(p.Type, into);
                CollectTypeRefs(literal.ReturnType, into);
                CollectTypeRefs(literal.Body, into);
                return;
        }
    }

    /// <summary>
    /// Whether a type can be ranged over as an iterator, and what it yields. The protocol is the
    /// method's shape, not its name's owner: anything with <c>func Next() (T, bool)</c> - a class
    /// or a trait - is an iterator, so a trait-typed value and a plain class both work.
    /// </summary>
    private bool TryIterator(KnType type, out KnType element) {
        element = KnType.Error;
        KnType returnType;
        switch (type.Kind) {
            case TypeKind.Trait: {
                if (type.TraitName == null || !_result.Traits.TryGetValue(type.TraitName, out var trait)) return false;
                if (!trait.MethodByName.TryGetValue("Next", out var signature)) return false;
                if (signature.ParamTypes.Length != 0) return false;
                returnType = signature.ReturnType;
                break;
            }
            case TypeKind.Class: {
                if (type.ClassName == null || !_result.Classes.TryGetValue(type.ClassName, out var cls)) return false;
                if (!cls.Methods.TryGetValue("Next", out var method)) return false;
                if (!method.IsInstanceMethod || method.ParamTypes.Length != 0) return false;
                returnType = method.ReturnType;
                break;
            }
            default:
                return false;
        }
        // the protocol is '(T, bool)': a Tuple of exactly two elements, the second of them a bool
        if (!returnType.IsTuple || returnType.Elements!.Count != 2) return false;
        if (returnType.Elements[1].Kind != TypeKind.Bool) return false;
        element = returnType.Elements[0];
        return true;
    }

    /// <summary>
    /// Creates (or returns) the monomorphized instance of a generic trait: <c>Iterator[int64]</c>.
    /// The instance is an ordinary <see cref="TraitInfo"/> in the trait table, so everything that
    /// already understands a trait - impls, trait-typed values, dispatch, `is` - works on it
    /// without knowing it came from a template.
    /// </summary>
    private string? InstantiateTrait(TraitDecl generic, List<KnType> argTypes, List<TypeRef> argRefs, SourcePos usePos) {
        string instanceName = InstanceName(Qualified(generic.Name, generic.File), argTypes);
        if (_result.Traits.TryGetValue(instanceName, out var existing)) return existing.Name;

        // a trait's own type parameters carry the same constraints a class's or a function's do
        // ('trait Holder[T: Show]'), and they gate the instantiation the same way: an instance whose
        // arguments do not satisfy them does not exist, so nothing can name or implement it
        if (!ConstraintsSatisfied(generic.TypeParams, argTypes, null, Qualified(generic.Name, generic.File), usePos, generic.File)) {
            return null;
        }

        var substitution = BuildSubstitution(generic.TypeParams, argTypes, usePos);
        var specialized = new Specializer(substitution).Trait(generic, instanceName);
        var info = new TraitInfo(instanceName, generic.IsPublic, generic.File, generic.Pos) { Template = generic };
        info.TypeArguments.AddRange(argTypes);
        // the instance is the template as far as an editor is concerned: same declaration, same
        // symbol, so hover and go-to-definition land on the 'trait Iterator[T]' the author wrote
        string templateName = Qualified(generic.Name, generic.File);
        info.Symbol = _genericTraitSymbols.TryGetValue(templateName, out var templateSymbol)
            ? templateSymbol
            : DeclareSymbol(generic.Name, SymbolKind.Trait,
                generic.NamePos.Line > 0 ? generic.NamePos : generic.Pos, generic.Pos,
                KnType.Trait(instanceName), generic.IsPublic, null, generic.End);

        var saved = _typeSubstitution;
        _typeSubstitution = substitution;
        // resolve in the declaring package, exactly like a class or function instantiation
        string savedFile = _currentFile;
        string savedPackage = _currentPackage;
        _currentFile = generic.File;
        _currentPackage = PackageOf(generic.File);
        try {
            foreach (var method in specialized.Methods) {
                var minfo = new TraitMethodInfo(method.Name, method, method.Pos) {
                    ParamTypes = method.Params.Select(p => ResolveType(p.Type)).ToArray(),
                    ReturnType = method.ReturnType == null ? KnType.Void : ResolveType(method.ReturnType),
                };
                if (info.MethodByName.ContainsKey(method.Name)) {
                    Error(method.NamePos.Line > 0 ? method.NamePos : method.Pos,
                        $"trait '{generic.Name}' already has a method named '{method.Name}'");
                    continue;
                }
                minfo.Symbol = DeclareSymbol(method.Name, SymbolKind.Method,
                    method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
                    minfo.ReturnType, generic.IsPublic, info.Symbol, method.Body?.End ?? method.Pos);
                // the template declared it with no type (T is not a type yet): the first
                // instantiation is what fills in a signature the editor can show
                if (minfo.Symbol != null && minfo.Symbol.Type.Kind == TypeKind.Error) {
                    minfo.Symbol.Type = minfo.ReturnType;
                }
                info.Methods.Add(minfo);
                info.MethodByName[method.Name] = minfo;
            }
        } finally {
            _typeSubstitution = saved;
            _currentFile = savedFile;
            _currentPackage = savedPackage;
        }
        _result.Traits[instanceName] = info;
        _ = usePos;
        return instanceName;
    }

    /// <summary>The method signatures of every trait, once the classes exist to resolve them.</summary>
    private void CollectTraits() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not TraitDecl trait) continue;
                string name = Qualified(trait.Name, trait.File);
                if (!_result.Traits.TryGetValue(name, out var info)) continue;
                // a second trait of the same name was already reported: only the first one gets
                // its signatures resolved (and its symbol owns the name)
                if (info.Pos.File != trait.Pos.File || info.Pos.Offset != trait.Pos.Offset) continue;
                if (_result.Classes.TryGetValue(name, out var clash)) {
                    // the class owns the name: this trait is not a type anybody can name
                    Error(trait.NamePos, $"'{trait.Name}' is already declared as a class");
                    _result.Traits.Remove(name);
                    continue;
                }
                // the trait is a type: hover on its name should say so, not "<error>"
                if (info.Symbol != null) info.Symbol.Type = KnType.Trait(name);
                // 'trait Both: Base, Named': the traits a class implementing this one must have too
                foreach (var super in trait.Supertraits) {
                    var resolvedSuper = ImplTrait(super);
                    if (resolvedSuper == null) continue;
                    if (resolvedSuper == info) {
                        Error(super.Pos, $"trait '{trait.Name}' cannot build on itself");
                        continue;
                    }
                    info.Supertraits.Add(resolvedSuper);
                }
                if (info.Symbol != null && trait.Supertraits.Count > 0) {
                    info.Symbol.Signature = $"trait {trait.Name}{TypeParameterList(trait.TypeParams)}: " +
                                            string.Join(", ", trait.Supertraits.Select(s => s.ToString()));
                }
                foreach (var method in trait.Methods) {
                    var paramTypes = method.Params.Select(p => ResolveType(p.Type)).ToArray();
                    var minfo = new TraitMethodInfo(method.Name, method, method.Pos) {
                        ParamTypes = paramTypes,
                        ReturnType = method.ReturnType == null ? KnType.Void : ResolveType(method.ReturnType),
                    };
                    if (info.MethodByName.ContainsKey(method.Name)) {
                        Error(method.NamePos.Line > 0 ? method.NamePos : method.Pos, $"trait '{trait.Name}' already has a method named '{method.Name}'");
                        continue;
                    }
                    minfo.Symbol = DeclareSymbol(method.Name, SymbolKind.Method,
                        method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
                        minfo.ReturnType, trait.IsPublic, info.Symbol, method.Body?.End ?? method.Pos);
                    info.Methods.Add(minfo);
                    info.MethodByName[method.Name] = minfo;
                }
            }
        }
    }

    /// <summary>
    /// Impl blocks run once the classes' own methods are known, so a clash between an impl method
    /// and a method the class declares is reported at the impl — which is where the promise was made.
    /// </summary>
    private void RegisterImpls() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not ImplDecl impl) continue;
                RegisterImpl(impl);
            }
        }
        // 'trait Both: Base' promises Base as well: a class that implements Both has to implement
        // it. Checked after every block is registered, so the two may be written in any order.
        foreach (var cls in _result.ClassOrder) CheckSupertraits(cls);
    }

    /// <summary>Every supertrait promised by a class's impls must be implemented too.</summary>
    private void CheckSupertraits(ClassInfo cls) {
        foreach (var impl in cls.Impls) {
            foreach (var super in impl.Trait.Supertraits) {
                if (cls.ImplOf(super.Name) != null) continue;
                Error(impl.Pos,
                    $"class '{cls.Name}' implements '{impl.Trait.Name}', which builds on '{super.Name}': " +
                    $"write 'impl {super.Name} for {cls.Name}' as well");
            }
        }
    }

    private void RegisterImpl(ImplDecl impl) {
        if (impl.Trait == null) {
            RegisterInherentImpl(impl);
            return;
        }
        if (impl.IsGeneric) {
            // 'impl Iterator[U] for WhereIter[U]': a template whose receiver parameters are filled
            // in when the generic class is instantiated, the same way its own methods are.
            string templateName = StoredName(impl.Receiver);
            if (_genericClasses.ContainsKey(templateName)) {
                if (!_traitImplTemplates.TryGetValue(templateName, out var list)) {
                    list = new List<ImplDecl>();
                    _traitImplTemplates[templateName] = list;
                }
                list.Add(impl);
                return;
            }
        }
        TraitInfo? trait = ImplTrait(impl.Trait);
        if (trait == null) return;
        string? className = ImplClassName(impl.Receiver, inherent: false);
        if (className == null) return;
        var cls = _result.Classes[className];
        RegisterConcreteImpl(impl, trait, cls);
    }

    private void RegisterConcreteImpl(ImplDecl impl, TraitInfo trait, ClassInfo cls) {
        if (!Visible(trait.IsPublic, trait.File)) {
            Error(impl.Trait!.Pos, $"trait '{trait.Name}' is private to package '{PackageOf(trait.File)}' (declared in {trait.File})");
        }
        if (!Visible(cls.IsPublic, cls.File)) {
            Error(impl.Receiver.Pos, $"class '{cls.Name}' is private to package '{PackageOf(cls.File)}' (declared in {cls.File})");
        }
        if (!ImplAllowed(impl, cls, trait)) return;
        // A class has one method namespace, so it can carry one 'Next' - which means one
        // instantiation of a generic trait. (The C++ side has the same wall: two bases that each
        // declare a pure virtual 'Next' with a different result cannot both be overridden.)
        if (trait.Template != null && cls.Impls.FirstOrDefault(i => i.Trait.Template == trait.Template) is { } other) {
            Error(impl.Pos,
                $"class '{cls.Name}' already implements '{other.Trait.Name}': a class can implement only " +
                $"one instantiation of trait '{trait.Template.Name}' (it has one " +
                $"'{other.Trait.Methods[0].Name}' method)");
            CheckImplMethodsOnly(cls, trait, impl);
            return;
        }
        if (cls.ImplOf(trait.Name) is { } existing) {
            // the trait is taken, but the methods written here are still code: check them
            // without letting them take a name (or the class would gain two of everything)
            Error(impl.Pos, $"class '{cls.Name}' already implements '{trait.Name}' at {existing.Pos}");
            CheckImplMethodsOnly(cls, trait, impl);
            return;
        }

        var info = new ImplInfo(trait, cls, impl.Pos, impl.File);
        var attempted = new HashSet<string>();
        foreach (var method in impl.Methods) {
            attempted.Add(method.Name);
            if (!trait.MethodByName.TryGetValue(method.Name, out var signature)) {
                Error(method.Pos, $"'{method.Name}' is not a method of trait '{trait.Name}'");
                CheckImplMethodOnly(cls, trait, method);
                continue;
            }
            if (cls.Methods.ContainsKey(method.Name)) {
                Error(method.Pos, $"class '{cls.Name}' already has a method named '{method.Name}' at {cls.Methods[method.Name].Pos}");
                CheckImplMethodOnly(cls, trait, method);
                continue;
            }
            DeclareImplMethod(cls, trait, method, signature);
        }

        // trait defaults fill in whatever the impl left out (a method the impl tried to write but
        // got wrong is reported as wrong, not as missing)
        foreach (var signature in trait.Methods) {
            if (cls.Methods.ContainsKey(signature.Name) || attempted.Contains(signature.Name)) continue;
            if (signature.Decl?.Body == null) {
                Error(impl.Pos, $"impl {trait.Name} for {cls.Name} is missing '{signature.Name}' ({signature.Signature})");
                continue;
            }
            DeclareTraitDefault(cls, trait, signature);
        }

        cls.Impls.Add(info);
    }

    /// <summary>
    /// Turns one impl (or trait-default) method into a method of the class. The receiver is the
    /// implicit <c>this</c>, exactly like a property accessor's.
    /// </summary>
    private FuncInfo? DeclareImplMethod(ClassInfo cls, TraitInfo trait, FuncDecl method, TraitMethodInfo signature) =>
        DeclareImplMethod(cls, trait, signature, method.Pos, method.NamePos, method.File,
            method.Params, method.ReturnType, method.Body!, fromTrait: false);

    /// <summary>A trait default copied into a class that did not override it.</summary>
    private FuncInfo? DeclareTraitDefault(ClassInfo cls, TraitInfo trait, TraitMethodInfo signature) =>
        DeclareImplMethod(cls, trait, signature, signature.Pos,
            signature.Decl!.NamePos.Line > 0 ? signature.Decl.NamePos : signature.Pos, trait.File,
            signature.Decl.Params, signature.Decl.ReturnType, signature.Decl.Body!, fromTrait: true);

    /// <summary>Every method of an impl block that cannot take a name on the class (see below).</summary>
    private void CheckImplMethodsOnly(ClassInfo cls, TraitInfo trait, ImplDecl impl) {
        foreach (var method in impl.Methods) CheckImplMethodOnly(cls, trait, method);
    }

    /// <summary>
    /// Checks the body of an impl method that cannot take a name on the class: a repeat of a trait
    /// the class already implements, a method the trait does not have, or one the class declares
    /// itself. The body is still code someone wrote, so it is type-checked — it just never becomes
    /// <c>cls.Methods[name]</c>, which stays the method the class really has.
    /// </summary>
    private void CheckImplMethodOnly(ClassInfo cls, TraitInfo trait, FuncDecl method) {
        var receiver = new Param(method.Pos, "this", LocalClassRefFor(cls)) { NamePos = SourcePos.None };
        var decl = new FuncDecl(method.Pos, method.Name, trait.IsPublic, method.File, receiver,
            method.Params, method.ReturnType, method.Body ?? new BlockStmt(method.Pos, new List<Stmt>())) {
            NamePos = method.NamePos,
        };
        var info = new FuncInfo(method.Name, trait.IsPublic, decl.File, decl.Pos, decl) {
            Owner = cls,
            ReceiverType = KnType.Class(cls.Name),
        };
        info.ParamNames = decl.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = decl.Params.Select(p => ResolveType(p.Type)).ToArray();
        info.ReturnType = decl.ReturnType == null ? KnType.Void : ResolveType(decl.ReturnType);
        _shadowFunctions.Add(info);
    }

    private FuncInfo? DeclareImplMethod(ClassInfo cls, TraitInfo trait, TraitMethodInfo signature,
        SourcePos pos, SourcePos namePos, string file, List<Param> parameters, TypeRef? returnType,
        BlockStmt body, bool fromTrait) {
        var receiver = new Param(pos, "this", LocalClassRefFor(cls)) { NamePos = SourcePos.None };
        var decl = new FuncDecl(pos, signature.Name, trait.IsPublic, file, receiver, parameters, returnType, body) {
            NamePos = namePos,
        };

        var info = new FuncInfo(signature.Name, trait.IsPublic, decl.File, decl.Pos, decl) {
            Owner = cls,
            ReceiverType = KnType.Class(cls.Name),
        };
        info.ParamNames = decl.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = decl.Params.Select(p => ResolveType(p.Type)).ToArray();
        info.ReturnType = decl.ReturnType == null ? KnType.Void : ResolveType(decl.ReturnType);

        // a default keeps the trait method's symbol (its declaration position); an impl method
        // declares its own
        if (!fromTrait) {
            info.Symbol = DeclareSymbol(signature.Name, SymbolKind.Method,
                namePos.Line > 0 ? namePos : pos, pos,
                info.ReturnType, trait.IsPublic, cls.Symbol, decl.End);
            info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), decl.Params, decl.ReturnType);
        }

        // the signature has to be the trait's, or the promise is not kept
        string got = $"{signature.Name}({string.Join(", ", info.ParamTypes.Select(t => t.Display))}) : {info.ReturnType.Display}";
        bool matches = info.ParamTypes.Length == signature.ParamTypes.Length;
        for (int i = 0; matches && i < info.ParamTypes.Length; i++) {
            matches = info.ParamTypes[i].SameAs(signature.ParamTypes[i]);
        }
        if (!fromTrait && (!matches || !info.ReturnType.SameAs(signature.ReturnType))) {
            Error(pos, $"method '{signature.Name}' of impl {trait.Name} for {cls.Name} does not match the trait: " +
                       $"expected {signature.Signature}, got {got}");
            // the class does not gain a method with the wrong signature, but the body the author
            // wrote is still checked
            _shadowFunctions.Add(info);
            return null;
        }

        cls.Methods[signature.Name] = info;
        cls.MethodOrder.Add(info);
        _result.Methods.Add(info);
        return info;
    }

    /// <summary>The type a method of this class receives (the class itself).</summary>
    private static TypeRef LocalClassRefFor(ClassInfo cls) =>
        new TypeRef(SourcePos.None, cls.Name, new List<TypeRef>());

    /// <summary>
    /// The class an expression names: <c>Point</c> (the current package) or <c>shapes.Point</c>
    /// (through an import). Null when the expression is a value - a variable that holds a Point is an
    /// ordinary receiver, not a class name.
    /// </summary>
    private (ClassInfo Class, Knot.Modules.ResolvedImport? Import, string? Package)? ResolveClassTarget(Expr target) {
        if (target is IdentExpr id) {
            if (_scope.Lookup(id.Name) != null) return null;
            return _result.Classes.TryGetValue(LocalRef(id.Name), out var cls) ? (cls, null, null) : null;
        }
        if (target is SelectorExpr member && member.Target is IdentExpr qualifier && _scope.Lookup(qualifier.Name) == null) {
            var import = ImportBinding(qualifier.Name);
            if (import == null) return null;
            string packageName = import.Target.Name ?? import.Target.DefaultName;
            return _result.Classes.TryGetValue(packageName + "." + member.Name, out var cls)
                ? (cls, import, packageName)
                : null;
        }
        return null;
    }

    /// <summary>
    /// <c>Point.new(1, 2)</c>: a static function of a class. It is an ordinary function of the program
    /// named <c>Point.new</c>, so the call is recorded the way a package function call is and the
    /// interpreter and the C backend resolve it with no special case of their own.
    /// </summary>
    private KnType CheckStaticCall(CallExpr c, SelectorExpr sel, ClassInfo cls,
        Knot.Modules.ResolvedImport? import, string? packageName) {
        ResolveStatic(sel, cls, import, packageName, out var fn, out string key);
        if (fn == null) {
            Error(sel.Pos, $"class '{cls.Name}' has no static function '{sel.Name}'");
            foreach (var a in c.Args) CheckExpr(a);
            return KnType.Error;
        }
        if (c.TypeArgs.Count > 0) {
            Error(c.Pos, $"'{cls.Name}.{sel.Name}' is not generic: remove the type arguments");
        }
        _result.For(c).PackageRef = key;
        CheckArguments(c, $"{cls.Name}.{sel.Name}", fn.ParamTypes);
        return fn.ReturnType;
    }

    /// <summary><c>Point.new</c> in a value position: a static function is a function value like any other.</summary>
    private KnType CheckStaticValue(SelectorExpr sel, ClassInfo cls,
        Knot.Modules.ResolvedImport? import, string? packageName) {
        ResolveStatic(sel, cls, import, packageName, out var fn, out string key);
        if (fn == null) {
            Error(sel.Pos, $"class '{cls.Name}' has no static function '{sel.Name}'");
            return KnType.Error;
        }
        _result.For(sel).PackageRef = key;
        return KnType.FunctionOf(fn.ParamTypes.ToList(), fn.ReturnType);
    }

    /// <summary>
    /// The static function a bare name means inside another static function of the same class:
    /// in <c>impl Point</c>, <c>origin()</c> may call <c>new(0, 0)</c> without writing <c>Point.</c>.
    /// </summary>
    private FuncInfo? SiblingStatic(string name) {
        if (_currentFunction is not { IsStatic: true, Owner: { } owner }) return null;
        if (_scope.Lookup(name) != null) return null;
        string key = Qualified($"{owner.Name}.{name}", owner.File);
        return _result.Functions.TryGetValue(key, out var fn) && fn.IsStatic ? fn : null;
    }

    /// <summary>Finds <c>Class.name</c> and checks that it is reachable from here.</summary>
    private void ResolveStatic(SelectorExpr sel, ClassInfo cls, Knot.Modules.ResolvedImport? import,
        string? packageName, out FuncInfo? fn, out string key) {
        if (import != null && sel.Target is SelectorExpr qualified && qualified.Target is IdentExpr qualifier) {
            import.Used = true;
            RecordPackageRef(qualifier.Pos, qualifier.Name, import);
        }
        key = Qualified($"{cls.Name}.{sel.Name}", cls.File);
        fn = _result.Functions.TryGetValue(key, out var found) && found.IsStatic ? found : null;
        var namePos = sel.NamePos.Line > 0 ? sel.NamePos : sel.Pos;
        UseSymbol(sel.Name, namePos, fn?.Symbol);
        if (fn == null) return;
        if (import != null && !Visible(cls.IsPublic, cls.File)) {
            Error(sel.Pos, $"class '{cls.Name}' is private to package '{packageName}' (declared in {cls.File})");
        } else if (!Visible(fn.IsPublic, fn.File)) {
            Error(sel.Pos, $"static function '{cls.Name}.{sel.Name}' is private to package '{PackageOf(fn.File)}' (declared in {fn.File})");
        }
    }

    /// <summary>
    /// <c>impl Point { static func new(…) Point { … } }</c>: the inherent impl block. It adds methods
    /// to the class (exactly like a trait impl's, minus the promise) and static functions, which have
    /// no receiver and are called through the class name - so a constructor is just a static function
    /// called <c>new</c>, and a factory is any other name.
    /// </summary>
    /// <summary>
    /// <c>impl Iterator[T] { … }</c>: extension methods available on every implementation of a
    /// generic trait. Each method becomes a generic function whose first parameter is the receiver
    /// type <c>I</c>, e.g. <c>Iterator.Where[T, I](this I, pred func(T) bool) WhereIter[I, T]</c>.
    /// At a call the receiver's concrete static type is filled in for <c>I</c>, so the whole chain
    /// monomorphizes to direct calls with no virtual dispatch (Rust's <c>impl Iterator</c> model).
    /// </summary>
    private void RegisterTraitExtensionImpl(ImplDecl impl, TraitDecl traitTemplate, string traitStored) {
        if (PackageOf(impl.File) != PackageOf(traitTemplate.File)) {
            Error(impl.Pos,
                $"cannot add methods to trait '{traitTemplate.Name}' here: it is declared in " +
                $"{traitTemplate.File} (package '{PackageOf(traitTemplate.File)}')\n" +
                "  write the impl in that package");
            return;
        }
        var implParams = new List<string>();
        foreach (var arg in impl.Receiver.Args) {
            if (arg.Args.Count > 0 || !char.IsUpper(arg.Name[0])) {
                Error(arg.Pos, $"'{arg}' is not a type parameter name: write the receiver as " +
                               $"impl {impl.Receiver.Name}[T] so the block declares the parameters its methods work for");
                continue;
            }
            if (implParams.Contains(arg.Name)) {
                Error(arg.Pos, $"duplicate type parameter '{arg.Name}' in '{impl.Receiver}'");
                continue;
            }
            implParams.Add(arg.Name);
        }
        if (implParams.Count != traitTemplate.TypeParams.Count) {
            Error(impl.Receiver.Pos,
                $"'{traitTemplate.Name}' needs {traitTemplate.TypeParams.Count} type argument(s), got {implParams.Count}");
            return;
        }
        foreach (var method in impl.Methods) {
            if (method.IsStatic) {
                Error(method.Pos, $"'{method.Name}' cannot be a static method of '{impl.Receiver}': " +
                                  "write it as a plain function in the package instead");
                continue;
            }
            RegisterTraitExtensionMethod(traitTemplate, traitStored, implParams, method);
        }
    }

    private void RegisterTraitExtensionMethod(TraitDecl traitTemplate, string traitStored,
        List<string> implParams, FuncDecl method) {
        if (method.Params.Count == 0 || method.Params[0].Name != "this") {
            Error(method.Pos, $"extension method '{method.Name}' of '{traitTemplate.Name}' must start " +
                              "with a 'this I' parameter naming the concrete receiver type");
            return;
        }
        string receiverParam = method.Params[0].Type.Name;
        if (method.TypeParams.All(t => t.Name != receiverParam) || implParams.Contains(receiverParam)) {
            Error(method.Params[0].Type.Pos,
                $"'{receiverParam}' must be a type parameter of '{method.Name}' (write 'func {method.Name}[{receiverParam}](this {receiverParam}, …)')");
            return;
        }
        if (_traitExtensionTemplates.TryGetValue((traitStored, method.Name), out var taken)) {
            Error(method.NamePos, $"'{traitTemplate.Name}' already has an extension method named '{method.Name}' at {taken.Decl.Pos}");
            return;
        }
        string declName = traitTemplate.Name + "." + method.Name;
        string key = Qualified(declName, method.File);
        if (_genericFunctions.ContainsKey(key)) {
            Error(method.NamePos, $"'{declName}' is already declared at {_genericFunctions[key].Pos}");
            return;
        }
        var decl = new FuncDecl(method.Pos, declName, method.IsPublic, method.File, null, method.Params,
            method.ReturnType, method.Body) {
            NamePos = method.NamePos,
            Where = method.Where,
        };
        foreach (var name in implParams) decl.TypeParams.Add(new TypeParamDecl(method.Pos, name));
        foreach (var own in method.TypeParams) {
            if (decl.TypeParams.Any(t => t.Name == own.Name)) {
                Error(own.Pos, $"'{own.Name}' is already a type parameter of '{traitTemplate.Name}'");
                continue;
            }
            decl.TypeParams.Add(own);
        }
        _genericFunctions[key] = decl;
        _traitExtensionTemplates[(traitStored, method.Name)] =
            new MethodTemplate(decl, 1, implParams.Count);
        _methodTemplateNames.Add(method.Name);

        Symbol? ownerSymbol = _genericTraitSymbols.GetValueOrDefault(traitStored);
        var symbol = DeclareSymbol(method.Name, SymbolKind.Method,
            method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos, KnType.Error, method.IsPublic, ownerSymbol, method.End);
        symbol.Signature = SignatureOf("func", decl.TypeParams.Select(p => p.Name),
            method.Params.Skip(1).ToList(), method.ReturnType);
        _genericFunctionSymbols[key] = symbol;
        if (!_result.MethodTemplates.TryGetValue(traitStored, out var traitMethods)) {
            _result.MethodTemplates[traitStored] = traitMethods = new List<Symbol>();
        }
        traitMethods.Add(symbol);
        DeclareTypeParameters(decl, decl.TypeParams, symbol);
    }

    /// <summary>
    /// True for an impl block on one of the builtin types: <c>impl List[T]</c>, <c>impl Map[K, V]</c>
    /// or <c>impl string</c>. No package declares them, so the standard library owns their methods.
    /// A container names the type parameters its methods work for; a scalar has none to name.
    /// </summary>
    private static bool IsContainerType(TypeRef receiver) =>
        receiver.Name is "List" or "Map" ? receiver.Args.Count > 0
            : receiver.Name is "string" or "int64" or "int32" or "float64" or "bool";

    /// <summary>
    /// Methods on the builtin containers. <c>impl List[T] { func Contains(v T) bool }</c> becomes a
    /// generic function <c>Contains[T](this List[T], v T) bool</c>, and <c>xs.Contains(3)</c> is
    /// resolved to a call of it with the container as the first argument (see CheckCall). Nothing
    /// in the interpreter or the C++ backend has to know that a method was involved: after the
    /// resolution it is an ordinary call, which is why the two backends cannot disagree about it.
    ///
    /// Only the standard library may do this. The containers are not declared by any package, so
    /// the orphan rule needs an owner for them: 'std/...' is it.
    /// </summary>
    private void RegisterContainerImpl(ImplDecl impl) {
        var receiver = impl.Receiver;
        if (!Knot.Stdlib.Stdlib.IsStdPath(impl.File)) {
            Error(impl.Pos,
                $"cannot add methods to '{receiver}': the builtin types belong to the standard library\n" +
                $"  'impl {receiver}' can only be written in a package under std/ (import the standard " +
                "library package that declares the methods and use them)");
            return;
        }
        foreach (var arg in receiver.Args) {
            if (arg.Args.Count > 0 || !char.IsUpper(arg.Name[0]) || arg.Name.Length > 2) {
                Error(arg.Pos, $"'{arg}' is not a type parameter name: write the receiver as impl {receiver.Name}[T] " +
                               "(or [K, V]) so the block declares the parameters its methods work for");
            }
        }
        foreach (var method in impl.Methods) {
            if (method.IsStatic) {
                Error(method.Pos, $"'{method.Name}' cannot be a static method of '{receiver.Name}': " +
                                  "write it as a plain function in the package instead");
                continue;
            }
            RegisterContainerMethod(impl, receiver, method);
        }
    }

    private void RegisterContainerMethod(ImplDecl impl, TypeRef receiver, FuncDecl method) {
        string storedName = LocalRef(method.Name);
        if (_genericFunctions.TryGetValue(storedName, out var clash)) {
            Error(method.NamePos, $"package '{PackageOf(impl.File)}' already declares '{method.Name}' at {clash.Pos}: " +
                                  $"a method of '{receiver.Name}' would take the same name");
            return;
        }
        if (_methodTemplates.TryGetValue((receiver.Name, method.Name), out var taken)) {
            Error(method.NamePos, $"'{receiver.Name}' already has a method named '{method.Name}' at {taken.Decl.Pos}");
            return;
        }

        // the method as a generic function: the container is the first parameter, the receiver's
        // type arguments are the function's first type parameters, and any the method declares for
        // itself follow - that is the order a call fills them in ('xs.Map[string](f)': T from the
        // receiver, U written out)
        // a generic template's body is checked only when instantiated, so an import used only by
        // its signature would otherwise look unused when the declaring package is compiled alone
        MarkImportsInType(method.ReturnType, impl.File);
        foreach (var p in method.Params) MarkImportsInType(p.Type, impl.File);

        var parameters = new List<Param> { new(receiver.Pos, "this", receiver) };
        parameters.AddRange(method.Params);
        var decl = new FuncDecl(method.Pos, method.Name, method.IsPublic, impl.File, null, parameters,
            method.ReturnType, method.Body) {
            NamePos = method.NamePos,
            Where = method.Where,
        };
        foreach (var arg in receiver.Args) decl.TypeParams.Add(new TypeParamDecl(arg.Pos, arg.Name));
        foreach (var own in method.TypeParams) {
            if (decl.TypeParams.Any(t => t.Name == own.Name)) {
                Error(own.Pos, $"'{own.Name}' is already a type parameter of '{receiver.Name}'");
                continue;
            }
            decl.TypeParams.Add(own);
        }

        _methodTemplates[(receiver.Name, method.Name)] = new MethodTemplate(decl, 1, receiver.Args.Count);
        _methodTemplateNames.Add(method.Name);
        var symbol = DeclareSymbol(method.Name, SymbolKind.Method,
            method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos, KnType.Error, method.IsPublic, null, method.End);
        // a method of List[T] works for whatever T the list holds, so it has no single type to
        // show: the editor gets the signature it was written with instead of an unresolved one
        var ownerParams = receiver.Args.Select(a => a.Name).Concat(method.TypeParams.Select(t => t.Name));
        symbol.Signature = SignatureOf("func", ownerParams, method.Params, method.ReturnType);

        if (decl.TypeParams.Count == 0) {
            // 'impl string { public func Split(sep string) … }': nothing is left to instantiate - the
            // method is one function, its receiver the first parameter, and the call of a method is
            // the call of that function with the receiver in front
            string key = Qualified(decl.Name, decl.File);
            var info = new FuncInfo(key, method.IsPublic, method.File, method.Pos, decl) { Symbol = symbol };
            info.ParamNames = decl.Params.Select(p => p.Name).ToArray();
            info.ParamTypes = decl.Params.Select(p => ResolveType(p.Type)).ToArray();
            info.ReturnType = decl.ReturnType == null ? KnType.Void : ResolveType(decl.ReturnType);
            if (_result.Functions.TryGetValue(key, out var existing)) {
                Error(method.NamePos, $"'{key}' is already declared at {existing.Pos}");
            } else {
                _result.Functions[key] = info;
            }
        } else {
            // a container's method: the receiver's type arguments are the function's first type
            // parameters, and any the method declares for itself follow - that is the order a call
            // fills them in ('xs.Map[string](f)': T from the receiver, U written out)
            _genericFunctions[storedName] = decl;
            _genericFunctionSymbols[storedName] = symbol;
            DeclareTypeParameters(decl, decl.TypeParams, symbol);
        }
        if (!_result.MethodTemplates.TryGetValue(receiver.Name, out var ownerMethods)) {
            _result.MethodTemplates[receiver.Name] = ownerMethods = new List<Symbol>();
        }
        ownerMethods.Add(symbol);
    }

    /// <summary>
    /// A method with type parameters of its own: <c>func (b Box[T]) Map[U](f func(T) U) U</c>.
    ///
    /// <c>ClassInfo.Methods</c> holds one entry per name, and a generic method is not one function
    /// but a family of them - so it is registered the way a container's method already is: as a
    /// generic function that takes the receiver as an argument. <c>b.Map[string](f)</c> becomes a
    /// call of <c>Box.Map[int64, string](b, f)</c>, and nothing in the interpreter or the C backend
    /// has to know a method was involved - which is why the two backends cannot disagree about it.
    ///
    /// The receiver is passed twice, under the name the author wrote ('b') and as 'this': a method
    /// body may use either, and a call of a plain function has only its parameters to go by.
    /// </summary>
    private void RegisterGenericMethod(FuncDecl fn, ClassInfo? fromImpl = null) {
        // a method written in an 'impl Class' block has no receiver of its own: the block's class is
        // the receiver, and 'this' is the only name it has
        string receiverName = fromImpl?.Name ?? LocalRef(fn.Receiver!.Type.Name);
        ClassDecl? template = fromImpl == null ? _genericClasses.GetValueOrDefault(receiverName) : null;
        ClassInfo? owner = fromImpl;
        if (template == null && owner == null && !_result.Classes.TryGetValue(receiverName, out owner)) {
            Error(fn.Receiver!.Pos, $"unknown receiver type '{fn.Receiver.Type}' (methods must be declared on a class)");
            return;
        }
        // the key a generic method is registered under: the class, or the template an instance
        string classStored = template != null ? Qualified(template.Name, template.File) : owner!.Name;
        string classSimple = template != null ? template.Name : owner!.Name;
        var classParams = template?.TypeParams ?? new List<TypeParamDecl>();
        var receiverType = fromImpl != null ? LocalClassRefFor(fromImpl) : fn.Receiver!.Type;
        string receiverParamName = fromImpl != null ? "this" : fn.Receiver!.Name;

        // the receiver names the class's parameters, in order, exactly as a plain method's does
        if (receiverType.Args.Count != classParams.Count) {
            Error(receiverType.Pos,
                $"'{classSimple}' needs {classParams.Count} type argument(s), got {receiverType.Args.Count}");
            return;
        }
        for (int i = 0; i < classParams.Count; i++) {
            if (receiverType.Args[i].Name != classParams[i].Name) {
                Error(receiverType.Args[i].Pos,
                    $"receiver type argument '{receiverType.Args[i]}' must be the class type parameter '{classParams[i].Name}'");
            }
        }

        if (_methodTemplates.TryGetValue((classStored, fn.Name), out var taken)) {
            Error(fn.NamePos, $"class '{classSimple}' already has a method named '{fn.Name}' at {taken.Decl.Pos}");
            return;
        }
        if (owner?.Methods.ContainsKey(fn.Name) == true) {
            Error(fn.NamePos, $"class '{classSimple}' already has a method named '{fn.Name}' at {owner.Methods[fn.Name].Pos}");
            return;
        }

        // the method as a generic function: the receiver is its first argument ('this' too, for a
        // body that says 'this.v' rather than 'b.v'), the class's parameters are its first type
        // parameters, and the method's own follow - the order a call fills them in
        var parameters = new List<Param> { new(receiverType.Pos, receiverParamName, receiverType) };
        if (receiverParamName != "this") parameters.Add(new(receiverType.Pos, "this", receiverType));
        parameters.AddRange(fn.Params);
        var decl = new FuncDecl(fn.Pos, classSimple + "." + fn.Name, fn.IsPublic, fn.File, null, parameters,
            fn.ReturnType, fn.Body) {
            NamePos = fn.NamePos,
            Where = fn.Where,
        };
        decl.TypeParams.AddRange(classParams);
        foreach (var own in fn.TypeParams) {
            if (decl.TypeParams.Any(t => t.Name == own.Name)) {
                Error(own.Pos, $"'{own.Name}' is already a type parameter of '{classSimple}'");
                continue;
            }
            decl.TypeParams.Add(own);
        }

        string key = Qualified(decl.Name, decl.File);
        if (_genericFunctions.TryGetValue(key, out var clash)) {
            Error(fn.NamePos, $"'{decl.Name}' is already declared at {clash.Pos}");
            return;
        }
        _genericFunctions[key] = decl;
        _methodTemplates[(classStored, fn.Name)] = new MethodTemplate(decl, parameters.Count - fn.Params.Count, classParams.Count);
        _methodTemplateNames.Add(fn.Name);

        // what the editor shows: the method under its class, with the signature it was written with
        Symbol? ownerSymbol = template != null
            ? _genericClassSymbols.GetValueOrDefault(receiverName)
            : owner?.Symbol;
        var symbol = DeclareSymbol(fn.Name, SymbolKind.Method,
            fn.NamePos.Line > 0 ? fn.NamePos : fn.Pos, fn.Pos, KnType.Error, fn.IsPublic, ownerSymbol, fn.End);
        symbol.Signature = SignatureOf("func", decl.TypeParams.Select(p => p.Name), fn.Params, fn.ReturnType);
        _genericFunctionSymbols[key] = symbol;
        if (!_result.MethodTemplates.TryGetValue(classStored, out var classMethods)) {
            _result.MethodTemplates[classStored] = classMethods = new List<Symbol>();
        }
        classMethods.Add(symbol);
        DeclareTypeParameters(decl, decl.TypeParams, symbol);
    }

    /// <summary>
    /// The trait an impl names, qualified ('traits.Show') or not. Null after reporting when the
    /// name is not a trait. The trait of an impl is resolved the same way a type is, so
    /// <c>impl traits.Iterator[int64] for C</c> works from any package, not only from the one that
    /// declares the trait.
    /// </summary>
    private TraitInfo? ImplTrait(TypeRef reference) {
        string stored = StoredName(reference);
        if (_genericTraits.ContainsKey(stored)) {
            // 'impl Iterator[int64] for Countdown': the trait of the impl is an instantiation
            var resolved = ResolveType(reference);
            return resolved.Kind == TypeKind.Trait ? _result.Traits[resolved.TraitName!] : null;
        }
        if (_result.Traits.TryGetValue(stored, out var named)) return named;
        Error(reference.Pos, $"unknown trait '{reference}'");
        return null;
    }

    /// <summary>The class an impl is for. Null after reporting when the name is not a class.</summary>
    private string? ImplClassName(TypeRef receiver, bool inherent) {
        string stored = StoredName(receiver);
        if (_result.Classes.ContainsKey(stored)) return stored;
        if (_genericClasses.ContainsKey(stored)) {
            Error(receiver.Pos, inherent
                ? $"impl blocks for generic classes are not supported yet ('{receiver}' is a template)"
                : $"impls for generic classes are not supported yet ('{receiver}' is a template)");
            return null;
        }
        Error(receiver.Pos, inherent
            ? $"unknown class '{receiver}' (an impl block needs a class)"
            : $"unknown class '{receiver}' (only classes can implement traits)");
        return null;
    }

    /// <summary>
    /// The name a type reference stores: 'Point' in this package, 'shapes.Point' through an import.
    /// Unlike a type position there is no builtin to fall back on, so this is only the naming step.
    /// </summary>
    private string StoredName(TypeRef type) {
        int dot = type.Name.IndexOf('.');
        if (dot <= 0) return LocalRef(type.Name);
        string? qualified = QualifiedFromImport(type.Name.Substring(0, dot), type.Name.Substring(dot + 1),
            type.Pos, type.QualifierPos);
        return qualified ?? type.Name;
    }

    /// <summary>
    /// The orphan rule: an impl belongs to the package that declares the class, or to the package
    /// that declares the trait. Without it any package could hang methods on any class it can see,
    /// so what a class <em>is</em> would depend on which packages a program happens to import - and
    /// two packages could each claim the same trait for the same class. (The second one is an error
    /// anyway, but an error whose position depends on load order is worse than a rule.)
    /// </summary>
    private bool ImplAllowed(ImplDecl impl, ClassInfo cls, TraitInfo? trait) {
        string here = PackageOf(impl.File);
        if (here == PackageOf(cls.File)) return true;
        if (trait != null && here == PackageOf(trait.File)) return true;

        if (trait == null) {
            Error(impl.Pos,
                $"cannot add methods to class '{cls.Name}' here: it is declared in another package\n" +
                $"  class '{cls.Name}' is declared in {cls.File} (package '{PackageOf(cls.File)}')\n" +
                "write the impl in that package");
            return false;
        }
        Error(impl.Pos,
            $"cannot implement '{trait.Name}' for '{cls.Name}' here: package '{here}' declares neither of them\n" +
            $"  trait '{trait.Name}' is declared in {trait.File}\n" +
            $"  class '{cls.Name}' is declared in {cls.File}\n" +
            "write the impl in one of those two packages");
        return false;
    }

    private void RegisterInherentImpl(ImplDecl impl) {
        // 'impl List[T] { … }' / 'impl Map[K, V] { … }': an impl block on a builtin container.
        // The receiver's type arguments are the block's own parameters, exactly like the ones a
        // generic function declares, so every method becomes a generic function that takes the
        // container as its first parameter (see RegisterContainerMethod).
        if (IsContainerType(impl.Receiver)) {
            RegisterContainerImpl(impl);
            return;
        }
        // 'impl Iterator[T] { … }': extension methods on every implementation of a generic trait.
        // They are monomorphized on the receiver's concrete type (see RegisterTraitExtensionImpl).
        string traitStored = StoredName(impl.Receiver);
        if (_genericTraits.TryGetValue(traitStored, out var traitTemplate)) {
            RegisterTraitExtensionImpl(impl, traitTemplate, traitStored);
            return;
        }
        string? className = ImplClassName(impl.Receiver, inherent: true);
        if (className == null) return;
        var cls = _result.Classes[className];
        if (!ImplAllowed(impl, cls, null)) return;
        foreach (var method in impl.Methods) {
            if (method.IsStatic) {
                RegisterStaticFunction(cls, method);
                continue;
            }
            if (method.TypeParams.Count > 0) {
                // 'impl Box { func Map[U](…)' is the same family of functions as a generic method
                // written with a receiver: the block supplies the receiver
                RegisterGenericMethod(method, cls);
                continue;
            }
            if (cls.Methods.TryGetValue(method.Name, out var existing)) {
                Error(method.Pos, $"class '{cls.Name}' already has a method named '{method.Name}' at {existing.Pos}");
                CheckInherentMethodOnly(cls, method);
                continue;
            }
            DeclareInherentMethod(cls, method);
        }
    }

    /// <summary>
    /// One <c>static func</c>: registered as a function of the program named <c>Class.name</c>, so it
    /// is called, type-checked, emitted and printed like any other function - it simply has no
    /// receiver to pass.
    /// </summary>
    private void RegisterStaticFunction(ClassInfo cls, FuncDecl method) {
        string key = Qualified($"{cls.Name}.{method.Name}", method.File);
        if (_result.Functions.TryGetValue(key, out var clash)) {
            Error(method.Pos, $"class '{cls.Name}' already has a static function '{method.Name}' at {clash.Pos}");
            return;
        }
        var info = new FuncInfo(key, method.IsPublic, method.File, method.Pos, method) {
            Owner = cls,
            IsStatic = true,
        };
        info.ParamNames = method.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = method.Params.Select(p => ResolveType(p.Type)).ToArray();
        info.ReturnType = method.ReturnType == null ? KnType.Void : ResolveType(method.ReturnType);
        info.Symbol = DeclareSymbol($"{cls.Name}.{method.Name}", SymbolKind.Function,
            method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
            info.ReturnType, method.IsPublic, cls.Symbol, method.End);
        info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), method.Params, method.ReturnType);
        _result.Functions[key] = info;
    }

    /// <summary>An instance method written in an inherent impl block: the receiver is the implicit <c>this</c>.</summary>
    private FuncInfo? DeclareInherentMethod(ClassInfo cls, FuncDecl method) {
        var receiver = new Param(method.Pos, "this", LocalClassRefFor(cls)) { NamePos = SourcePos.None };
        var decl = new FuncDecl(method.Pos, method.Name, method.IsPublic, method.File, receiver,
            method.Params, method.ReturnType, method.Body ?? new BlockStmt(method.Pos, new List<Stmt>())) {
            NamePos = method.NamePos,
        };
        var info = new FuncInfo(method.Name, method.IsPublic, decl.File, decl.Pos, decl) {
            Owner = cls,
            ReceiverType = KnType.Class(cls.Name),
        };
        info.ParamNames = decl.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = decl.Params.Select(p => ResolveType(p.Type)).ToArray();
        info.ReturnType = decl.ReturnType == null ? KnType.Void : ResolveType(decl.ReturnType);
        info.Symbol = DeclareSymbol(method.Name, SymbolKind.Method,
            method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
            info.ReturnType, method.IsPublic, cls.Symbol, decl.End);
        info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), decl.Params, decl.ReturnType);
        cls.Methods[method.Name] = info;
        cls.MethodOrder.Add(info);
        _result.Methods.Add(info);
        return info;
    }

    /// <summary>Checks the body of an inherent method that cannot take the name (the class already has one).</summary>
    private void CheckInherentMethodOnly(ClassInfo cls, FuncDecl method) {
        var receiver = new Param(method.Pos, "this", LocalClassRefFor(cls)) { NamePos = SourcePos.None };
        var decl = new FuncDecl(method.Pos, method.Name, method.IsPublic, method.File, receiver,
            method.Params, method.ReturnType, method.Body ?? new BlockStmt(method.Pos, new List<Stmt>())) {
            NamePos = method.NamePos,
        };
        var info = new FuncInfo(method.Name, method.IsPublic, decl.File, decl.Pos, decl) {
            Owner = cls,
            ReceiverType = KnType.Class(cls.Name),
        };
        info.ParamNames = decl.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = decl.Params.Select(p => ResolveType(p.Type)).ToArray();
        info.ReturnType = decl.ReturnType == null ? KnType.Void : ResolveType(decl.ReturnType);
        _shadowFunctions.Add(info);
    }

    /// <summary>Marks an import used when a qualified type name in a template's signature needs it.</summary>
    private void MarkImportsInType(TypeRef? type, string file) {
        if (type == null) return;
        int dot = type.Name.IndexOf('.');
        if (dot > 0 && _importsOf.TryGetValue(file, out var bindings)
            && bindings.TryGetValue(type.Name.Substring(0, dot), out var import)) {
            import.Used = true;
        }
        foreach (var arg in type.Args) MarkImportsInType(arg, file);
        MarkImportsInType(type.ReturnType, file);
    }

    /// <summary>An import nobody referenced is worth a warning, never an error (user request).</summary>
    private void ReportUnusedImports() {
        foreach (var import in _allImports) {
            if (import.Used) continue;
            // a package that declares nothing but comptime forms cannot be referenced by name at
            // all: what it contributes lives in the lisp namespace ('std/ctype' adds the type
            // predicates), so there is nothing for "unused" to mean
            if (ComptimeOnly(import.Target)) continue;
            _diags.Warning(import.Decl.Pos.Line > 0 ? import.Decl.Pos : SourcePos.None,
                $"imported package '{import.Binding}' is not used");
        }
    }

    /// <summary>True when every declaration in the package is a comptime form.</summary>
    private bool ComptimeOnly(Knot.Modules.PackageUnit package) {
        bool any = false;
        foreach (var file in _files) {
            if (file.Package != package.Name) continue;
            foreach (var decl in file.Program.Decls) {
                any = true;
                if (decl is not TopLevelComptime) return false;
            }
        }
        return any;
    }

    /// <summary>Checks the bodies of every instantiation that was requested while checking.</summary>
    private void DrainPendingInstances() {
        while (_pendingInstances.Count > 0) {
            var work = _pendingInstances.Dequeue();
            work();
        }
    }

}
