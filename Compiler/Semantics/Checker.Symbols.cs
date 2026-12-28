using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

public sealed partial class Checker {
    // -------------------------------------------------------------- symbol table

    /// <summary>Declarations already registered, keyed by position (monomorphized copies share them).</summary>
    private readonly Dictionary<(string File, int Offset), Symbol> _declaredAt = new();

    /// <summary>Symbols of generic templates, which have no ClassInfo/FuncInfo of their own.</summary>
    private readonly Dictionary<string, Symbol> _genericClassSymbols = new();
    private readonly Dictionary<string, Symbol> _genericFunctionSymbols = new();

    /// <summary>
    /// Every method that is not one function but a family of them: the standard library's methods
    /// on a builtin type (<c>impl List[T]</c>, <c>impl string</c>) and a class's methods with type
    /// parameters of their own (<c>func (b Box[T]) Map[U](…)</c>). They are all the same thing - a
    /// function whose first arguments are the receiver - so they live in one table, keyed by the
    /// owner's stored name ('List', 'string', 'Box', 'shapes.Box') and the method's name.
    /// </summary>
    private readonly Dictionary<(string Owner, string Method), MethodTemplate> _methodTemplates = new();

    /// <summary>
    /// Extension methods declared in <c>impl Iterator[T]</c> blocks, keyed by the trait template's
    /// stored name and the method name. Unlike trait methods they are not virtual: the receiver's
    /// concrete static type is passed as a type parameter, so every call is monomorphized.
    /// </summary>
    private readonly Dictionary<(string Trait, string Method), MethodTemplate> _traitExtensionTemplates = new();

    /// <summary>The names those methods have, for the brackets the parser cannot decide alone.</summary>
    private readonly HashSet<string> _methodTemplateNames = new(StringComparer.Ordinal);

    /// <summary>
    /// One entry of <see cref="_methodTemplates"/>: the function the method became, how many leading
    /// parameters the receiver is passed as, and how many type parameters the owner supplies.
    /// </summary>
    private sealed class MethodTemplate {
        public FuncDecl Decl { get; }
        public int ReceiverArgs { get; }
        public int OwnerParams { get; }

        public MethodTemplate(FuncDecl decl, int receiverArgs, int ownerParams) {
            Decl = decl;
            ReceiverArgs = receiverArgs;
            OwnerParams = ownerParams;
        }
    }

    /// <summary>Registers a declared name and returns its symbol.</summary>
    private Symbol DeclareSymbol(string name, SymbolKind kind, SourcePos declaration, SourcePos scope,
        KnType type, bool isPublic = false, Symbol? owner = null, SourcePos declaredEnd = default) {
        // monomorphized copies are checked once per instantiation but declared only once
        if (declaration.Line > 0 && _declaredAt.TryGetValue((declaration.File, declaration.Offset), out var existing)) {
            return existing;
        }
        var symbol = new Symbol(name, kind, declaration, scope, isPublic) { Type = type, Owner = owner, DeclaredEnd = declaredEnd };
        _result.Symbols.Add(symbol);
        if (declaration.Line > 0) _declaredAt[(declaration.File, declaration.Offset)] = symbol;
        RecordOccurrence(new NameOccurrence(name, declaration, isDeclaration: true) { Symbol = symbol });
        return symbol;
    }

    /// <summary>Registers a use of a name and links it to the symbol it resolves to.</summary>
    private void UseSymbol(string name, SourcePos position, Symbol? symbol, string? instance = null) {
        if (position.Line <= 0) return; // positions are always known in practice; guard anyway
        RecordOccurrence(new NameOccurrence(name, position, isDeclaration: false) { Symbol = symbol, Instance = instance });
        if (symbol != null) symbol.References.Add(position);
    }

    /// <summary>
    /// The instance a class is, when it is one: 'Box[int64]'. A class that is not an instance of
    /// a template has no other name than its own, so its members carry nothing extra.
    /// </summary>
    private static string? InstanceOf(ClassInfo cls) => cls.TypeArguments.Count > 0 ? cls.Name : null;

    /// <summary>
    /// Says which instance a use just recorded resolved to. The occurrence is written before the
    /// type arguments are known (the name is used whatever the call turns out to be), so the
    /// answer is filled in afterwards: 'Add' at this position is 'Add[int64]'.
    /// </summary>
    private void NoteInstance(SourcePos position, string? instance) {
        if (instance == null || position.Line <= 0) return;
        if (!_result.NamesByFile.TryGetValue(position.File, out var list)) return;
        for (int i = list.Count - 1; i >= 0; i--) {
            var occurrence = list[i];
            if (occurrence.IsDeclaration || occurrence.Position.Offset != position.Offset) continue;
            occurrence.Instance = instance;
            return;
        }
    }

    private void RecordOccurrence(NameOccurrence occurrence) {
        _result.Names.Add(occurrence);
        if (!_result.NamesByFile.TryGetValue(occurrence.Position.File, out var list)) {
            list = new List<NameOccurrence>();
            _result.NamesByFile[occurrence.Position.File] = list;
        }
        list.Add(occurrence);
    }

    private void SortOccurrences() {
        _result.Names.Sort((a, b) => a.Position.File == b.Position.File
            ? a.Position.Offset.CompareTo(b.Position.Offset)
            : string.CompareOrdinal(a.Position.File, b.Position.File));
        foreach (var list in _result.NamesByFile.Values) {
            list.Sort((a, b) => a.Position.Offset.CompareTo(b.Position.Offset));
        }
    }

    private void CollectClasses() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not ClassDecl cls) continue;
                string name = Qualified(cls.Name, cls.File);
                if (cls.IsGeneric) {
                    // generic classes are templates: no ClassInfo exists until an instance is requested
                    if (!_genericClassSymbols.ContainsKey(name)) {
                        _genericClassSymbols[name] = DeclareSymbol(cls.Name, SymbolKind.Class,
                            cls.NamePos.Line > 0 ? cls.NamePos : cls.Pos, cls.Pos, KnType.Error, cls.IsPublic, null, cls.End);
                        _genericClassSymbols[name].Signature =
                            "class " + cls.Name + TypeParameterList(cls.TypeParams);
                        DeclareTypeParameters(cls, cls.TypeParams, _genericClassSymbols[name]);
                    }
                    // the template has no ClassInfo, but its properties still belong in the outline
                    foreach (var property in cls.Properties) {
                        var propertySymbol = DeclareSymbol(property.Name, SymbolKind.Property,
                            property.NamePos.Line > 0 ? property.NamePos : property.Pos, property.Pos,
                            KnType.Error, property.IsPublic, _genericClassSymbols[name], property.End);
                        // its type is written in terms of the class's parameters ('value T')
                        propertySymbol.Signature = property.Type.ToString();
                    }
                    if (!_genericClasses.TryAdd(name, cls)) {
                        Error(cls.NamePos, $"class '{cls.Name}' is already declared at {_genericClasses[name].Pos}");
                    }
                    if (_result.Classes.ContainsKey(name)) {
                        Error(cls.NamePos, $"'{cls.Name}' is already declared as a non-generic class at {_result.Classes[name].Pos}");
                    }
                    continue;
                }

                if (_result.Classes.ContainsKey(name)) {
                    // the second declaration is an error, but its members still have to be checked:
                    // they join the class the first declaration created (see the pass below)
                    Error(cls.NamePos, $"class '{cls.Name}' is already declared at {_result.Classes[name].Pos}");
                    DeclareSymbol(cls.Name, SymbolKind.Class,
                        cls.NamePos.Line > 0 ? cls.NamePos : cls.Pos, cls.Pos, KnType.Class(name), cls.IsPublic, null, cls.End);
                    _classOf[cls] = _result.Classes[name];
                    continue;
                }
                var info = new ClassInfo(name, cls.IsPublic, cls.File, cls.Pos);
                info.Symbol = DeclareSymbol(cls.Name, SymbolKind.Class,
                    cls.NamePos.Line > 0 ? cls.NamePos : cls.Pos, cls.Pos, KnType.Class(name), cls.IsPublic, null, cls.End);
                _result.Classes[name] = info;
                _result.ClassOrder.Add(info);
                _classOf[cls] = info;
            }
        }

        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not ClassDecl cls) continue;
                // a repeated class name maps to the class its first declaration created: the
                // members of the second one are analyzed as if they were written in the first
                if (!_classOf.TryGetValue(cls, out var info)) continue;

                // a second declaration of the same class name continues the slot numbering of the
                // first one, so merging its members cannot make two properties share a slot
                int slot = info.Fields.Count;
                foreach (var property in cls.Properties) {
                    var type = ResolveType(property.Type);
                    if (info.PropertyByName.ContainsKey(property.Name)) {
                        Error(property.NamePos, $"class '{cls.Name}' already has a property named '{property.Name}'");
                        continue;
                    }

                    // an auto-property gets a backing slot; a computed one gets hidden accessors
                    FieldInfo? backing = null;
                    if (property.IsAuto) {
                        backing = new FieldInfo(property.Name, type, property.IsPublic, slot++, property.Pos);
                        info.Fields.Add(backing);
                        info.FieldByName[property.Name] = backing;
                    }

                    var pinfo = new PropertyInfo(property.Name, type, property.IsPublic,
                        backing?.Index ?? -1, property.HasGetter, property.HasSetter, property.Pos);
                    pinfo.Symbol = DeclareSymbol(property.Name, SymbolKind.Property,
                        property.NamePos.Line > 0 ? property.NamePos : property.Pos, property.Pos,
                        type, property.IsPublic, info.Symbol, property.End);
                    if (backing != null) backing.Symbol = pinfo.Symbol;
                    info.Properties.Add(pinfo);
                    info.PropertyByName[property.Name] = pinfo;

                    if (property.IsAuto) continue;
                    foreach (var accessor in AccessorDecls(cls, property, LocalClassRef(cls))) {
                        DeclareAccessor(info, pinfo, accessor, property.IsPublic);
                    }
                }

                // the indexer: g[i] / g[row, col]
                if (cls.Indexer != null) {
                    DeclareIndexer(info, cls, cls.Indexer, IndexerDecls(cls, cls.Indexer, LocalClassRef(cls)));
                }
            }
        }
    }

    /// <summary>A copy of a type reference with no source position (for compiler-made declarations).</summary>
    private static TypeRef Unlocated(TypeRef type) {
        var copy = new TypeRef(SourcePos.None, type.Name, type.Args.Select(Unlocated).ToList());
        copy.ArgNames.AddRange(type.ArgNames);
        return copy;
    }

    /// <summary>The type a method of this class receives: <c>Point</c>, or <c>Box[T]</c> for a template.</summary>
    private static TypeRef LocalClassRef(ClassDecl cls) =>
        new TypeRef(SourcePos.None, cls.Name,
            cls.TypeParams.Select(tp => new TypeRef(SourcePos.None, tp.Name, new List<TypeRef>())).ToList());

    /// <summary>
    /// The hidden methods a computed property's accessors become. The receiver is named
    /// <c>this</c> — which is also how source code inside an accessor reaches the object — and a
    /// setter takes its new value in a parameter called <c>value</c>.
    /// </summary>
    private static List<FuncDecl> AccessorDecls(ClassDecl cls, PropertyDecl property, TypeRef receiverType) {
        var decls = new List<FuncDecl>();
        if (property.HasGetter) {
            decls.Add(new FuncDecl(property.Pos, property.Name + GetterSuffix, property.IsPublic, cls.File,
                Receiver(property, receiverType), new List<Param>(), Unlocated(property.Type),
                property.Getter ?? new BlockStmt(property.Pos, new List<Stmt>())) {
                NamePos = property.NamePos,
            });
        }
        if (property.HasSetter) {
            var value = new Param(property.Pos, "value", Unlocated(property.Type)) { NamePos = property.NamePos };
            decls.Add(new FuncDecl(property.Pos, property.Name + SetterSuffix, property.IsPublic, cls.File,
                Receiver(property, receiverType), new List<Param> { value }, null,
                property.Setter ?? new BlockStmt(property.Pos, new List<Stmt>())) {
                NamePos = property.NamePos,
            });
        }
        return decls;
    }

    private const string GetterSuffix = "__get";
    private const string SetterSuffix = "__set";

    private static Param Receiver(PropertyDecl property, TypeRef receiverType) =>
        new Param(property.Pos, "this", receiverType) { NamePos = property.NamePos };

    /// <summary>
    /// Registers one hidden accessor method on a class: it is a normal method to the checker and
    /// the interpreter, but marked synthetic so no editor or dump ever shows it.
    /// </summary>
    private void DeclareAccessor(ClassInfo info, PropertyInfo property, FuncDecl decl, bool isPublic) {
        bool getter = decl.Name.EndsWith(GetterSuffix, StringComparison.Ordinal);
        var accessor = RegisterAccessor(info, decl, isPublic,
            getter ? property.Type : KnType.Void,
            decl.Params.Select(_ => property.Type).ToArray(),
            $"property '{property.Name}' {(getter ? "getter" : "setter")}");
        if (getter) property.Getter = accessor; else property.Setter = accessor;
    }

    /// <summary>The hidden methods an indexer's accessors become: <c>index__get(i)</c> / <c>index__set(i, value)</c>.</summary>
    private static List<FuncDecl> IndexerDecls(ClassDecl cls, IndexerDecl indexer, TypeRef receiverType) {
        var decls = new List<FuncDecl>();
        var receiver = new Param(indexer.Pos, "this", receiverType) { NamePos = indexer.NamePos };
        List<Param> IndexParams() => indexer.Params
            .Select(p => new Param(p.Pos, p.Name, Unlocated(p.Type)) { NamePos = p.NamePos })
            .ToList();

        if (indexer.HasGetter) {
            decls.Add(new FuncDecl(indexer.Pos, "index" + GetterSuffix, indexer.IsPublic, cls.File,
                receiver, IndexParams(), Unlocated(indexer.Type),
                indexer.Getter ?? new BlockStmt(indexer.Pos, new List<Stmt>())) {
                NamePos = indexer.NamePos,
            });
        }
        if (indexer.HasSetter) {
            var parameters = IndexParams();
            parameters.Add(new Param(indexer.Pos, "value", Unlocated(indexer.Type)) { NamePos = indexer.NamePos });
            decls.Add(new FuncDecl(indexer.Pos, "index" + SetterSuffix, indexer.IsPublic, cls.File,
                receiver, parameters, null,
                indexer.Setter ?? new BlockStmt(indexer.Pos, new List<Stmt>())) {
                NamePos = indexer.NamePos,
            });
        }
        return decls;
    }

    /// <summary>Registers one hidden accessor: a method to the checker, invisible everywhere else.</summary>
    private FuncInfo RegisterAccessor(ClassInfo info, FuncDecl decl, bool isPublic, KnType returnType,
        KnType[] paramTypes, string label) {
        var accessor = new FuncInfo(decl.Name, isPublic, decl.File, decl.Pos, decl) {
            Owner = info,
            ReceiverType = KnType.Class(info.Name),
            IsSynthetic = true,
            SyntheticLabel = label,
        };
        accessor.ParamNames = decl.Params.Select(p => p.Name).ToArray();
        accessor.ParamTypes = paramTypes;
        accessor.ReturnType = returnType;
        info.Methods[decl.Name] = accessor;
        info.MethodOrder.Add(accessor);
        _result.Methods.Add(accessor);
        return accessor;
    }

    /// <summary>Resolves an indexer's index types and value type and attaches its hidden accessors.</summary>
    private void DeclareIndexer(ClassInfo info, ClassDecl cls, IndexerDecl indexer, List<FuncDecl> accessors) {
        var pinfo = new IndexerInfo(indexer.IsPublic, indexer.HasGetter, indexer.HasSetter, indexer.Pos);
        foreach (var p in indexer.Params) {
            pinfo.IndexNames.Add(p.Name);
            pinfo.IndexTypes.Add(ResolveType(p.Type));
        }
        pinfo.ElementType = ResolveType(indexer.Type);
        info.Indexer = pinfo;

        foreach (var decl in accessors) {
            bool getter = decl.Name.EndsWith(GetterSuffix, StringComparison.Ordinal);
            var types = new List<KnType>(pinfo.IndexTypes);
            if (!getter) types.Add(pinfo.ElementType);            // the setter's last parameter is 'value'
            var accessor = RegisterAccessor(info, decl, indexer.IsPublic,
                getter ? pinfo.ElementType : KnType.Void,
                types.ToArray(),
                $"the indexer {(getter ? "getter" : "setter")}");
            if (getter) pinfo.Getter = accessor; else pinfo.Setter = accessor;
        }
    }

    /// <summary>
    /// <c>extern func</c>: a function C provides. It is registered like any other function - so calls
    /// type-check, and the interpreter and the C backend resolve it the same way - but it has no body
    /// to check, and its parameters and result must be types that cross the C boundary.
    /// </summary>
    private void CollectExtern(ExternFuncDecl ext) {
        string key = Qualified(ext.Name, ext.File);
        if (_result.Functions.ContainsKey(key)) {
            Error(ext.Pos, $"function '{ext.Name}' is already declared at {_result.Functions[key].Pos}");
            return;
        }
        var synth = new FuncDecl(ext.Pos, ext.Name, ext.IsPublic, ext.File, null, ext.Params,
            ext.ReturnType, new BlockStmt(ext.Pos)) {
            NamePos = ext.NamePos,
        };
        var info = new FuncInfo(key, ext.IsPublic, ext.File, ext.Pos, synth) {
            IsExtern = true,
            ExternName = ext.CName,
        };
        var paramTypes = new List<KnType>();
        for (int i = 0; i < ext.Params.Count; i++) {
            var type = ResolveType(ext.Params[i].Type);
            if (type.Kind != TypeKind.Error && !ExternTypeOk(type)) {
                Error(ext.Params[i].Pos, $"'{ext.Params[i].Name}' is {type.Display}: an extern function takes int64, float64, bool or string");
                type = KnType.Error;
            }
            paramTypes.Add(type);
        }
        var returnType = ext.ReturnType == null ? KnType.Void : ResolveType(ext.ReturnType);
        if (returnType.Kind != TypeKind.Error && returnType.Kind != TypeKind.Void && !ExternTypeOk(returnType)) {
            Error(ext.Pos, $"an extern function returns int64, float64, bool, string or nothing, not {returnType.Display}");
            returnType = KnType.Error;
        }
        info.ParamNames = ext.Params.Select(p => p.Name).ToArray();
        info.ParamTypes = paramTypes.ToArray();
        info.ReturnType = returnType;
        info.Symbol = DeclareSymbol(ext.Name, SymbolKind.Function,
            ext.NamePos.Line > 0 ? ext.NamePos : ext.Pos, ext.Pos, returnType, ext.IsPublic, null, ext.End);
        info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), ext.Params, ext.ReturnType);
        _result.Functions[key] = info;
    }

    /// <summary>The types that have a C counterpart in an extern declaration.</summary>
    private static bool ExternTypeOk(KnType type) =>
        type.Kind is TypeKind.Int or TypeKind.Int32 or TypeKind.Float or TypeKind.Bool or TypeKind.String;

    private void CollectFunctions() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is ExternFuncDecl externDecl) {
                    CollectExtern(externDecl);      // "extern" is a C# keyword, so no such variable name
                    continue;
                }
                if (decl is not FuncDecl fn) continue;

                // plain functions are keyed by their (possibly qualified) name; methods stay simple
                // because they are found through their class
                var info = new FuncInfo(fn.Receiver == null ? Qualified(fn.Name, fn.File) : fn.Name, fn.IsPublic, fn.File, fn.Pos, fn);

                if (fn.IsGeneric) {
                    // 'func (b Box[T]) Map[U](f func(T) U) U': a method that is generic in its own
                    // right. It becomes a generic function like a container's method does.
                    if (fn.Receiver != null) {
                        RegisterGenericMethod(fn);
                        continue;
                    }
                    string genericName = Qualified(fn.Name, fn.File);
                    if (!_genericFunctionSymbols.ContainsKey(genericName)) {
                        _genericFunctionSymbols[genericName] = DeclareSymbol(fn.Name, SymbolKind.Function,
                            fn.NamePos.Line > 0 ? fn.NamePos : fn.Pos, fn.Pos, KnType.Error, fn.IsPublic, null, fn.End);
                        _genericFunctionSymbols[genericName].Signature =
                            SignatureOf("func", fn.TypeParams.Select(p => p.Name), fn.Params, fn.ReturnType);
                    }
                    DeclareTypeParameters(fn, fn.TypeParams, _genericFunctionSymbols[genericName]);
                    if (!_genericFunctions.TryAdd(genericName, fn)) {
                        Error(fn.NamePos, $"function '{fn.Name}' is already declared at {_genericFunctions[genericName].Pos}");
                    }
                    continue;
                }

                // a method whose receiver is a generic class: kept with the template, specialized
                // for every instantiation of that class
                string receiverName = fn.Receiver == null ? "" : LocalRef(fn.Receiver.Type.Name);
                if (fn.Receiver != null && _genericClasses.ContainsKey(receiverName)) {
                    if (fn.Where != null) {
                        Error(fn.Pos, "a method cannot have its own 'where' clause; put it on the class");
                        continue;
                    }
                    var gcls = _genericClasses[receiverName];
                    if (fn.Receiver.Type.Args.Count != gcls.TypeParams.Count) {
                        Error(fn.Receiver.Pos, $"'{gcls.Name}' needs {gcls.TypeParams.Count} type argument(s), got {fn.Receiver.Type.Args.Count}");
                        continue;
                    }
                    for (int i = 0; i < gcls.TypeParams.Count; i++) {
                        if (fn.Receiver.Type.Args[i].Name != gcls.TypeParams[i].Name) {
                            Error(fn.Receiver.Type.Args[i].Pos, $"receiver type argument '{fn.Receiver.Type.Args[i]}' must be the class type parameter '{gcls.TypeParams[i].Name}'");
                        }
                    }
                    if (!_genericMethods.TryGetValue(receiverName, out var list)) {
                        list = new List<FuncDecl>();
                        _genericMethods[receiverName] = list;
                    }
                    if (list.Any(m => m.Name == fn.Name)) {
                        Error(fn.NamePos, $"class '{gcls.Name}' already has a method named '{fn.Name}'");
                        continue;
                    }
                    list.Add(fn);
                    continue;
                }


                if (fn.Receiver != null && fn.Receiver.Type.Args.Count > 0) {
                    Error(fn.Receiver.Pos, $"'{fn.Receiver.Type}' is not a class; methods must be declared on a class");
                    continue;
                }

                var paramTypes = new List<KnType>();
                info.ParamNames = fn.Params.Select(p => p.Name).ToArray();
                var seen = new HashSet<string>();
                foreach (var p in fn.Params) {
                    if (!seen.Add(p.Name)) Error(p.NamePos.Line > 0 ? p.NamePos : p.Pos, $"duplicate parameter '{p.Name}'");
                    paramTypes.Add(ResolveType(p.Type));
                }
                info.ParamTypes = paramTypes.ToArray();
                info.ReturnType = fn.ReturnType == null ? KnType.Void : ResolveType(fn.ReturnType);

                if (fn.Receiver == null) {
                    string functionName = Qualified(fn.Name, fn.File);
                    // a duplicate keeps its name out of the program, but the declaration and its
                    // body are still analyzed: no blank editor, no error avalanche below it
                    bool duplicate = false;
                    if (_result.Functions.ContainsKey(functionName)) {
                        Error(fn.NamePos, $"function '{fn.Name}' is already declared at {_result.Functions[functionName].Pos}");
                        duplicate = true;
                    } else if (_result.Classes.ContainsKey(functionName)) {
                        Error(fn.NamePos, $"'{fn.Name}' is already declared as a class");
                        duplicate = true;
                    }
                    info.Symbol = DeclareSymbol(fn.Name, SymbolKind.Function,
                        fn.NamePos.Line > 0 ? fn.NamePos : fn.Pos, fn.Pos, info.ReturnType, fn.IsPublic, null, fn.End);
                    // the signature as written, parameters and all: what an editor shows for a
                    // function is the whole of it, not just what it returns
                    info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), fn.Params, fn.ReturnType);
                    for (int i = 0; i < fn.Params.Count && i < info.ParamTypes.Length; i++) {
                        var p = fn.Params[i];
                        info.ParameterSymbols.Add(DeclareSymbol(p.Name, SymbolKind.Parameter,
                            p.NamePos.Line > 0 ? p.NamePos : p.Pos, p.Pos, info.ParamTypes[i], false, info.Symbol, p.Type.End));
                    }
                    if (duplicate) {
                        _shadowFunctions.Add(info);
                        continue;
                    }
                    _result.Functions[functionName] = info;
                    continue;
                }

                if (fn.Receiver.Type.Args.Count > 0 || !_result.Classes.TryGetValue(receiverName, out var owner)) {
                    Error(fn.Receiver.Pos, $"unknown receiver type '{fn.Receiver.Type}' (methods must be declared on a class)");
                    continue;
                }
                bool methodDuplicate = false;
                if (owner.PropertyByName.ContainsKey(fn.Name)) {
                    Error(fn.NamePos, $"class '{owner.Name}' already has a property named '{fn.Name}'");
                    methodDuplicate = true;
                } else if (owner.Methods.ContainsKey(fn.Name)) {
                    Error(fn.NamePos, $"class '{owner.Name}' already has a method named '{fn.Name}' at {owner.Methods[fn.Name].Pos}");
                    methodDuplicate = true;
                }
                if (seen.Contains(fn.Receiver.Name)) {
                    Error(fn.Receiver.Pos, $"receiver '{fn.Receiver.Name}' collides with a parameter name");
                }
                info.Owner = owner;
                info.ReceiverType = KnType.Class(owner.Name);
                // the receiver type is a use of the class name: definition, references and rename
                // must find it too
                UseSymbol(fn.Receiver.Type.Name, fn.Receiver.Type.Pos, owner.Symbol);
                info.Symbol = DeclareSymbol(fn.Name, SymbolKind.Method,
                    fn.NamePos.Line > 0 ? fn.NamePos : fn.Pos, fn.Pos, info.ReturnType, fn.IsPublic, owner.Symbol, fn.End);
                info.Symbol.Signature = SignatureOf("func", Enumerable.Empty<string>(), fn.Params, fn.ReturnType);
                for (int i = 0; i < fn.Params.Count && i < info.ParamTypes.Length; i++) {
                    var p = fn.Params[i];
                    info.ParameterSymbols.Add(DeclareSymbol(p.Name, SymbolKind.Parameter,
                        p.NamePos.Line > 0 ? p.NamePos : p.Pos, p.Pos, info.ParamTypes[i], false, info.Symbol, p.Type.End));
                }
                if (methodDuplicate) {
                    // the class keeps its first method, the second one is only checked
                    _shadowFunctions.Add(info);
                    continue;
                }
                owner.Methods[fn.Name] = info;
                owner.MethodOrder.Add(info);
                _result.Methods.Add(info);
            }
        }
    }

    private void RegisterGlobals() {
        foreach (var file in _files) {
            _currentFile = file.Path;
            _currentPackage = file.Package;
            foreach (var decl in file.Program.Decls) {
                if (decl is not ValueDecl vd) continue;
                string globalName = Qualified(vd.Name, vd.File);
                bool duplicate = false;
                if (_result.Globals.ContainsKey(globalName)) {
                    Error(vd.NamePos, $"'{vd.Name}' is already declared at {_result.Globals[globalName].Pos}");
                    duplicate = true;
                } else if (_result.Functions.ContainsKey(globalName) || _result.Classes.ContainsKey(globalName)) {
                    Error(vd.NamePos, $"'{vd.Name}' is already declared as a {(vd.IsConst ? "constant" : "variable")} name that collides with another declaration");
                    duplicate = true;
                }
                var info = new VarInfo(globalName, vd.IsPublic, vd.IsConst, vd.File, vd.Pos, vd.Type, vd.Init);
                info.Symbol = DeclareSymbol(vd.Name, vd.IsConst ? SymbolKind.Constant : SymbolKind.Variable,
                    vd.NamePos.Line > 0 ? vd.NamePos : vd.Pos, vd.Pos, KnType.Error, vd.IsPublic, null, vd.Init?.End ?? vd.Type?.End ?? vd.NamePos);
                if (duplicate) {
                    // checked like any other global, just not reachable under that name
                    _shadowGlobals.Add(info);
                    continue;
                }
                _result.Globals[globalName] = info;
                _result.GlobalOrder.Add(info);
            }
        }
    }

}
