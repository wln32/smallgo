using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

/// <summary>
/// Name resolution and type checking for Knot v1. Every expression node gets a resolved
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

    /// <summary>Symbol of the callable being checked (instances resolve to their template's).</summary>
    private Symbol? _currentCallableSymbol;
    private string _currentFile = "";

    /// <summary>Package of the file being checked: what "private" is relative to.</summary>
    private string _currentPackage = "main";

    /// <summary>Package of every file in this compilation, keyed by path.</summary>
    private readonly Dictionary<string, string> _packageOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Package the program starts in: names there are stored unqualified.</summary>
    private readonly string _entryPackage = "main";

    /// <summary>Import bindings per file: the name a file writes → the package it names.</summary>
    private readonly Dictionary<string, Dictionary<string, Knot.Modules.ResolvedImport>> _importsOf =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every import of the program, for the unused-import warning at the end.</summary>
    private readonly List<Knot.Modules.ResolvedImport> _allImports = new();
    private int _loopDepth;

    // ---- generics
    /// <summary>Generic class declarations, keyed by their declared name.</summary>
    private readonly Dictionary<string, ClassDecl> _genericClasses = new();

    /// <summary>Generic function declarations, keyed by their declared name.</summary>
    private readonly Dictionary<string, FuncDecl> _genericFunctions = new();

    /// <summary>Method declarations whose receiver is a generic class, keyed by class name.</summary>
    private readonly Dictionary<string, List<FuncDecl>> _genericMethods = new();

    /// <summary>
    /// Trait templates: <c>trait Iterator[T]</c>. A template is not a type - only an instantiation
    /// of it is - so it lives here instead of in <see cref="CheckResult.Traits"/>, the same way a
    /// generic class lives in <see cref="_genericClasses"/> and not in the class table.
    /// </summary>
    private readonly Dictionary<string, TraitDecl> _genericTraits = new();

    /// <summary>
    /// The symbol of each trait template, so that every instantiation of it - and every
    /// <c>Iterator[int64]</c> written anywhere - points at the one declaration the author wrote.
    /// </summary>
    private readonly Dictionary<string, Symbol> _genericTraitSymbols = new();

    /// <summary>Type parameters currently in scope (set while instantiating).</summary>
    private Dictionary<string, TypeRef>? _typeSubstitution;

    /// <summary>
    /// Functions the program cannot name because another declaration already owns that name, but
    /// whose bodies are still checked. A duplicate is an error, not a reason for every line below
    /// it to lose its symbols: editors would otherwise go blank inside the repeated function.
    /// </summary>
    private readonly List<FuncInfo> _shadowFunctions = new();

    /// <summary>Globals a duplicate declaration lost the name to, still checked for the same reason.</summary>
    private readonly List<VarInfo> _shadowGlobals = new();

    /// <summary>
    /// Which class a <c>class</c> declaration belongs to. Two declarations of the same name share
    /// one class, so the members of the loser still land somewhere an expression can find them.
    /// </summary>
    private readonly Dictionary<ClassDecl, ClassInfo> _classOf =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Instance bodies still waiting to be checked.</summary>
    private readonly Queue<Action> _pendingInstances = new();

    /// <summary>Hard cap on the number of instantiations, so a program cannot explode.</summary>
    private const int MaxInstances = 200;
    private int _instanceCount;

    /// <summary>Runs comptime expansion on every monomorphized copy (Phase C).</summary>
    private readonly Knot.Comptime.ComptimeExpander? _expander;

    private Checker(List<ParsedFile> files, DiagnosticBag diags, Knot.Comptime.ComptimeExpander? expander,
        Knot.Modules.PackageGraph? graph) {
        _files = files;
        _diags = diags;
        _expander = expander;
        foreach (var file in files) _packageOf[file.Path] = file.Package;
        _entryPackage = graph?.Entry?.Name ?? files.FirstOrDefault()?.Package ?? "main";
        _result.EntryPackage = _entryPackage;
        foreach (var (path, package) in _packageOf) _result.PackageOfFile[path] = package;

        // where each package is declared, so an editor can jump to its 'package' clause
        foreach (var file in files) {
            if (!_packageFirstFile.ContainsKey(file.Package)) _packageFirstFile[file.Package] = file.Path;
            if (file.PackageNamePos.Line > 0 && !_packageClause.ContainsKey(file.Package)) {
                _packageClause[file.Package] = file.PackageNamePos;
            }
        }

        // import bindings are file-scoped: two files of one package may import differently
        if (graph == null) return;
        foreach (var package in graph.Order) {
            foreach (var import in package.Imports) {
                string file = graph.Display(import.File);
                if (!_importsOf.TryGetValue(file, out var bindings)) {
                    bindings = new Dictionary<string, Knot.Modules.ResolvedImport>(StringComparer.Ordinal);
                    _importsOf[file] = bindings;
                }
                bindings[import.Binding] = import;
                _allImports.Add(import);

                // the import line itself is a written package name: hover and F12 work on it
                if (import.Decl.PathPos.Line > 0) {
                    RecordPackageRef(import.Decl.PathPos, import.Decl.Path, import);
                }
                if (import.Decl.AliasPos.Line > 0) {
                    RecordPackageRef(import.Decl.AliasPos, import.Binding, import);
                }
            }
        }
    }

    /// <summary>Files of each package, keyed by package name (for the import-clause lookup).</summary>
    private readonly Dictionary<string, string> _packageFirstFile = new(StringComparer.Ordinal);

    private readonly Dictionary<string, SourcePos> _packageClause = new(StringComparer.Ordinal);

    /// <summary>Remembers a written package name so hover and go-to-definition can explain it.</summary>
    private void RecordPackageRef(SourcePos pos, string written, Knot.Modules.ResolvedImport import) {
        if (pos.Line <= 0) return;
        string packageName = import.Target.Name ?? import.Target.DefaultName;
        _result.PackageNameRefs.Add(new PackageReference {
            File = pos.File,
            Position = pos,
            Length = written.Length,
            Written = written,
            PackageName = packageName,
            ImportPath = import.Target.ImportPath,
            FileCount = import.Target.SourcePaths.Count,
            DeclaredAt = _packageClause.TryGetValue(packageName, out var clause) ? clause : SourcePos.None,
            FirstFile = _packageFirstFile.TryGetValue(packageName, out var first) ? first : "",
        });
    }

    /// <summary>
    /// Visibility rule: <c>public</c> is visible across packages, anything else only inside its
    /// own package. A package is a directory, so this is the "same directory" rule.
    /// </summary>
    private bool Visible(bool isPublic, string declaredIn) =>
        isPublic || PackageOf(declaredIn) == _currentPackage;

    private string PackageOf(string file) => _packageOf.TryGetValue(file, out var package) ? package : "";

    /// <summary>
    /// The name a declaration is stored under. The entry package keeps its names simple (nothing
    /// can import it, so they cannot clash); every other package is qualified as
    /// <c>package.Name</c>, which is also how the type system displays it.
    /// </summary>
    private string Qualified(string simpleName, string file) {
        string package = PackageOf(file);
        return package == _entryPackage || package.Length == 0 ? simpleName : package + "." + simpleName;
    }

    /// <summary>The stored name an unqualified reference in the file being checked means.</summary>
    private string LocalRef(string simpleName) =>
        _currentPackage == _entryPackage || _currentPackage.Length == 0 ? simpleName : _currentPackage + "." + simpleName;

    /// <summary>The import a file bound to <paramref name="name"/>, if any.</summary>
    private Knot.Modules.ResolvedImport? ImportBinding(string name) => ImportBindingIn(_currentFile, name);

    /// <summary>The same lookup, for a file that is not the one being checked right now.</summary>
    private Knot.Modules.ResolvedImport? ImportBindingIn(string file, string name) =>
        _importsOf.TryGetValue(file, out var bindings) && bindings.TryGetValue(name, out var import)
            ? import
            : null;

    /// <summary>
    /// Turns <c>shapes.Point</c> into the name it is stored under. The qualifier must be an import
    /// of the current file; returns null after reporting when it is not.
    /// </summary>
    private string? QualifiedFromImport(string qualifier, string member, SourcePos pos, SourcePos qualifierPos = default) {
        var import = ImportBinding(qualifier);
        if (import == null) {
            Error(pos, $"undefined: {qualifier} (no package named '{qualifier}' is imported in this file)");
            return null;
        }
        import.Used = true;
        if (qualifierPos.Line > 0) RecordPackageRef(qualifierPos, qualifier, import);
        return (import.Target.Name ?? import.Target.DefaultName) + "." + member;
    }

    public static CheckResult Check(List<ParsedFile> files, DiagnosticBag diags,
        Knot.Comptime.ComptimeExpander? expander = null, Knot.Modules.PackageGraph? graph = null) {
        var checker = new Checker(files, diags, expander, graph);
        checker.Run();
        return checker._result;
    }

    private void Run() {
        CollectTraitNames();   // names first: a class property can be typed with a trait
        CollectClasses();
        CollectTraits();       // ...then the signatures, which may mention classes
        CollectFunctions();
        RegisterImpls();
        RegisterGlobals();
        CheckGlobalInitializers();
        CheckFunctionBodies();
        DrainPendingInstances();
        ReportUnusedImports();
        SortOccurrences();
    }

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
        foreach (var cls in _result.ClassOrder) {
            foreach (var impl in cls.Impls) {
                foreach (var super in impl.Trait.Supertraits) {
                    if (cls.ImplOf(super.Name) != null) continue;
                    Error(impl.Pos,
                        $"class '{cls.Name}' implements '{impl.Trait.Name}', which builds on '{super.Name}': " +
                        $"write 'impl {super.Name} for {cls.Name}' as well");
                }
            }
        }
    }

    private void RegisterImpl(ImplDecl impl) {
        if (impl.Trait == null) {
            RegisterInherentImpl(impl);
            return;
        }
        TraitInfo? trait = ImplTrait(impl.Trait);
        if (trait == null) return;
        if (!Visible(trait.IsPublic, trait.File)) {
            Error(impl.Trait.Pos, $"trait '{trait.Name}' is private to package '{PackageOf(trait.File)}' (declared in {trait.File})");
        }

        string? className = ImplClassName(impl.Receiver, inherent: false);
        if (className == null) return;
        var cls = _result.Classes[className];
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

    /// <summary>An import nobody referenced is worth a warning, never an error (user request).</summary>
    private void ReportUnusedImports() {
        foreach (var import in _allImports) {
            if (import.Used) continue;
            _diags.Warning(import.Decl.Pos.Line > 0 ? import.Decl.Pos : SourcePos.None,
                $"imported package '{import.Binding}' is not used");
        }
    }

    /// <summary>Checks the bodies of every instantiation that was requested while checking.</summary>
    private void DrainPendingInstances() {
        while (_pendingInstances.Count > 0) {
            var work = _pendingInstances.Dequeue();
            work();
        }
    }

    // ------------------------------------------------------------------ scope

    private sealed class LocalInfo {
        public readonly KnType Type;
        public readonly bool IsConst;
        public readonly Symbol? Symbol;

        public LocalInfo(KnType type, bool isConst, Symbol? symbol) {
            Type = type;
            IsConst = isConst;
            Symbol = symbol;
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

        public bool Define(string name, KnType type, bool isConst, Symbol? symbol = null) {
            if (_vars.ContainsKey(name)) return false;
            _vars[name] = new LocalInfo(type, isConst, symbol);
            return true;
        }
    }

    // ------------------------------------------------------------- collection

    private void Error(SourcePos pos, string message) => _diags.Error(pos, message);

    private KnType ResolveType(TypeRef type) {
        type = Substitute(type);
        if (type.IsFunctionType) {
            var parameters = type.Args.Select(ResolveType).ToList();
            var returns = type.ReturnType == null ? null : ResolveType(type.ReturnType);
            if (parameters.Any(p => p.Kind == TypeKind.Error) || returns is { Kind: TypeKind.Error }) return KnType.Error;
            return KnType.FunctionOf(parameters, returns);
        }
        switch (type.Name) {
            case "int64": return Scalar(type, KnType.Int);
            case "int32": return Scalar(type, KnType.Int32);
            case "float64": return Scalar(type, KnType.Float);
            case "bool": return Scalar(type, KnType.Bool);
            case "string": return Scalar(type, KnType.String);

            case "List": {
                if (type.Args.Count != 1) {
                    Error(type.Pos, "'List' needs exactly one type argument, e.g. List[int64]");
                    return KnType.Error;
                }
                return KnType.ListOf(ResolveType(type.Args[0]));
            }

            case "Map": {
                if (type.Args.Count != 2) {
                    Error(type.Pos, "'Map' needs exactly two type arguments, e.g. Map[string, int64]");
                    return KnType.Error;
                }
                var key = ResolveType(type.Args[0]);
                var value = ResolveType(type.Args[1]);
                if (key.Kind != TypeKind.Error && key.Kind is not (TypeKind.Int or TypeKind.Int32 or TypeKind.String or TypeKind.Bool)) {
                    Error(type.Args[0].Pos, $"map keys must be int64, string or bool, got {key.Display}");
                    return KnType.Error;
                }
                return KnType.MapOf(key, value);
            }

            case "Nullable": {
                if (type.Args.Count != 1) {
                    Error(type.Pos, "'Nullable' needs exactly one type argument, e.g. Nullable[int64]");
                    return KnType.Error;
                }
                var inner = ResolveType(type.Args[0]);
                if (inner.Kind == TypeKind.Error) return KnType.Error;
                if (inner.IsReference || inner.IsNullableType) {
                    Error(type.Args[0].Pos,
                        $"'Nullable[T]' needs a value type (int64, float64, bool or string): {inner.Display} can already be nil");
                    return KnType.Error;
                }
                return KnType.NullableOf(inner);
            }

            case "Tuple": {
                if (type.Args.Count < 2) {
                    Error(type.Pos, "'Tuple' needs at least two element types, e.g. Tuple[int64, string]");
                    return KnType.Error;
                }
                var elements = type.Args.Select(ResolveType).ToList();
                if (elements.Any(e => e.Kind == TypeKind.Error)) return KnType.Error;
                List<string?>? names = null;
                if (type.ArgNames.Count > 0) {
                    names = new List<string?>();
                    var seen = new HashSet<string>();
                    for (int i = 0; i < elements.Count; i++) {
                        string? name = i < type.ArgNames.Count ? type.ArgNames[i] : null;
                        if (name != null) {
                            if (name.StartsWith("Item", StringComparison.Ordinal) && name.Length > 4 &&
                                int.TryParse(name.AsSpan(4), out _)) {
                                Error(type.Pos, $"'{name}' is reserved for tuple element access; pick another name");
                            } else if (!seen.Add(name)) {
                                Error(type.Pos, $"duplicate tuple element name '{name}'");
                            }
                        }
                        names.Add(name);
                    }
                }
                return KnType.TupleOf(elements, names);
            }
        }

        // 'shapes.Point': a type of an imported package, named through the package
        string storedName = type.Name;
        string simpleName = type.Name;
        int dot = type.Name.IndexOf('.');
        if (dot > 0) {
            string? qualified = QualifiedFromImport(type.Name.Substring(0, dot), type.Name.Substring(dot + 1), type.Pos, type.QualifierPos);
            if (qualified == null) return KnType.Error;
            storedName = qualified;
            simpleName = type.Name.Substring(dot + 1);
        } else {
            storedName = LocalRef(type.Name);
        }

        // A type that arrives through a substitution is already resolved: 'Point' is the entry
        // package's class, 'shapes.Point' is stored-qualified. It is being read here in the package
        // that declares the generic - where the caller's own spelling means something else
        // ('Point' in package 'list' would be list.Point, which does not exist) - so a name that is
        // already stored is taken as it stands. The import route above has precedence: when this
        // file does import a package of that name, that is what the name means.
        if (dot > 0 && ImportBinding(type.Name.Substring(0, dot)) != null) { /* resolved above */ }
        else if (!IsKnownTypeName(storedName) && IsKnownTypeName(type.Name)) {
            storedName = type.Name;
            int cut = type.Name.LastIndexOf('.');
            simpleName = cut >= 0 ? type.Name.Substring(cut + 1) : type.Name;
        }

        if (_genericClasses.TryGetValue(storedName, out var generic)) {
            if (!type.IsSubstituted) UseSymbol(simpleName, type.Pos, _genericClassSymbols.TryGetValue(storedName, out var gsym) ? gsym : null);
            if (!type.IsSubstituted && !Visible(generic.IsPublic, generic.File)) {
                Error(type.Pos, $"class '{simpleName}' is private to package '{PackageOf(generic.File)}' (declared in {generic.File})");
            }
            if (type.Args.Count != generic.TypeParams.Count) {
                Error(type.Pos, $"'{simpleName}' needs {generic.TypeParams.Count} type argument(s), got {type.Args.Count}");
                return KnType.Error;
            }
            var argTypes = type.Args.Select(ResolveType).ToList();
            if (argTypes.Any(t => t.Kind == TypeKind.Error)) return KnType.Error;
            string? instanceName = InstantiateClass(generic, argTypes, type.Args, type.Pos);
            NoteInstance(type.Pos, instanceName);      // 'Box[int64]', not the template it names
            return instanceName == null ? KnType.Error : KnType.Class(instanceName);
        }

        if (_result.Classes.TryGetValue(storedName, out var namedClass)) {
            if (!type.IsSubstituted) UseSymbol(simpleName, type.Pos, namedClass.Symbol);
            if (type.Args.Count > 0) {
                Error(type.Pos, $"'{simpleName}' takes no type arguments");
                return KnType.Error;
            }
            if (!type.IsSubstituted && !Visible(namedClass.IsPublic, namedClass.File)) {
                Error(type.Pos, $"class '{simpleName}' is private to package '{PackageOf(namedClass.File)}' (declared in {namedClass.File})");
            }
            return KnType.Class(storedName);
        }

        // a generic trait: 'Iterator[int64]' names one instantiation of the template, exactly the
        // way a generic class is named
        if (_genericTraits.TryGetValue(storedName, out var genericTrait)) {
            if (!type.IsSubstituted) UseSymbol(simpleName, type.Pos, _genericTraitSymbols.TryGetValue(storedName, out var traitSymbol) ? traitSymbol : null);
            if (!type.IsSubstituted && !Visible(genericTrait.IsPublic, genericTrait.File)) {
                Error(type.Pos, $"trait '{simpleName}' is private to package '{PackageOf(genericTrait.File)}' (declared in {genericTrait.File})");
            }
            if (type.Args.Count != genericTrait.TypeParams.Count) {
                Error(type.Pos, $"trait '{simpleName}' needs {genericTrait.TypeParams.Count} type argument(s), got {type.Args.Count}");
                return KnType.Error;
            }
            var traitArgs = type.Args.Select(ResolveType).ToList();
            if (traitArgs.Any(t => t.Kind == TypeKind.Error)) return KnType.Error;
            string? traitInstance = InstantiateTrait(genericTrait, traitArgs, type.Args, type.Pos);
            return traitInstance == null ? KnType.Error : KnType.Trait(traitInstance);
        }

        // a trait used as a type: 'var s Show = …' holds any class that implements it, and a call
        // through it is dispatched on the value's own class at run time (T3)
        if (_result.Traits.TryGetValue(storedName, out var namedTrait)) {
            if (!type.IsSubstituted) UseSymbol(simpleName, type.Pos, namedTrait.Symbol);
            if (type.Args.Count > 0) {
                Error(type.Pos, $"trait '{simpleName}' takes no type arguments");
                return KnType.Error;
            }
            if (!type.IsSubstituted && !Visible(namedTrait.IsPublic, namedTrait.File)) {
                Error(type.Pos, $"trait '{simpleName}' is private to package '{PackageOf(namedTrait.File)}' (declared in {namedTrait.File})");
            }
            return KnType.Trait(storedName);
        }

        Error(type.Pos, $"unknown type '{type}' (Knot has int64, float64, bool, string, List[T], Map[K, V], classes and traits)");
        return KnType.Error;
    }

    /// <summary>Replaces type parameters with their concrete arguments (identity when not instantiating).</summary>
    private TypeRef Substitute(TypeRef type) {
        if (_typeSubstitution == null) return type;
        // a function type substitutes through its parameters and its result, and keeps its shape
        if (type.IsFunctionType) {
            var parameters = type.Args.Select(Substitute).ToList();
            var returns = type.ReturnType == null ? null : Substitute(type.ReturnType);
            return TypeRef.Function(type.Pos, parameters, returns);
        }
        if (type.Args.Count == 0) {
            return _typeSubstitution.TryGetValue(type.Name, out var replacement) ? replacement : type;
        }
        return new TypeRef(type.Pos, type.Name, type.Args.Select(Substitute).ToList());
    }

    /// <summary>
    /// The map a monomorphized copy is made with: type parameter name → the type it stands for.
    ///
    /// The replacement is rebuilt from the resolved type, not from what was written at the call
    /// site: the copy is checked in the package that declares the generic, where the caller's
    /// spelling ('Point', 'shapes.Point', 's.Point') means nothing. A stored name
    /// ('shapes.Point', 'List[shapes.Point]') means the same thing in every package.
    /// </summary>
    private static Dictionary<string, TypeRef> BuildSubstitution(List<TypeParamDecl> typeParams, List<KnType> argTypes, SourcePos pos) {
        var map = new Dictionary<string, TypeRef>();
        for (int i = 0; i < typeParams.Count && i < argTypes.Count; i++) {
            map[typeParams[i].Name] = ToTypeRef(argTypes[i], pos);
        }
        return map;
    }

    /// <summary>The type reference a resolved type spells, in stored names.</summary>
    private static TypeRef ToTypeRef(KnType type, SourcePos pos) {
        var spelled = Spell(type, pos);
        spelled.IsSubstituted = true;
        return spelled;
    }

    private static TypeRef Spell(KnType type, SourcePos pos) {
        switch (type.Kind) {
            case TypeKind.Int: return new TypeRef(pos, "int64", new List<TypeRef>());
            case TypeKind.Int32: return new TypeRef(pos, "int32", new List<TypeRef>());
            case TypeKind.Float: return new TypeRef(pos, "float64", new List<TypeRef>());
            case TypeKind.Bool: return new TypeRef(pos, "bool", new List<TypeRef>());
            case TypeKind.String: return new TypeRef(pos, "string", new List<TypeRef>());
            case TypeKind.List:
                return new TypeRef(pos, "List", new List<TypeRef> { ToTypeRef(type.ElemType ?? KnType.Error, pos) });
            case TypeKind.Map:
                return new TypeRef(pos, "Map", new List<TypeRef> {
                    ToTypeRef(type.KeyType ?? KnType.Error, pos),
                    ToTypeRef(type.ElemType ?? KnType.Error, pos),
                });
            case TypeKind.Nullable:
                return new TypeRef(pos, "Nullable", new List<TypeRef> { ToTypeRef(type.Underlying ?? KnType.Error, pos) });
            case TypeKind.Tuple: {
                var args = (type.Elements ?? new List<KnType>()).Select(e => ToTypeRef(e, pos)).ToList();
                var tuple = new TypeRef(pos, "Tuple", args);
                tuple.ArgNames.AddRange(Enumerable.Repeat<string?>(null, args.Count));
                return tuple;
            }
            case TypeKind.Function:
                // a function type is a type like any other: it can be a type argument
                return TypeRef.Function(pos,
                    (type.FunctionParams ?? Array.Empty<KnType>()).Select(p => ToTypeRef(p, pos)).ToList(),
                    type.FunctionReturn is { Kind: not TypeKind.Void } r ? ToTypeRef(r, pos) : null);
            case TypeKind.Class: return new TypeRef(pos, type.ClassName ?? type.Display, new List<TypeRef>());
            case TypeKind.Trait: return new TypeRef(pos, type.TraitName ?? type.Display, new List<TypeRef>());
            default: return new TypeRef(pos, type.Display, new List<TypeRef>());
        }
    }

    /// <summary>
    /// The name a monomorphized copy is stored under: <c>First[int64]</c>, <c>Box[string]</c>,
    /// <c>Iterator[int64]</c>. This is the only place such a name is built. It is a display name as
    /// much as a key - the tables of functions, classes and traits are keyed by it, the backends
    /// spell it, error messages quote it - and nothing reads it back: the template, the type
    /// arguments and the symbol behind an instance are known where the instance is created, so no
    /// code has to take the name apart to recover them. (The template's stored name includes its
    /// package, and no two types of one program display alike, so two instances cannot collide.)
    /// </summary>
    public static string InstanceName(string name, IEnumerable<KnType> argTypes) =>
        $"{name}[{string.Join(", ", argTypes.Select(t => t.Display))}]";

    /// <summary>Binds each type parameter to its concrete type name for the lisp engine.</summary>
    private static Dictionary<string, string> TypeParamValues(List<TypeParamDecl> typeParams, List<KnType> argTypes) {
        var values = new Dictionary<string, string>();
        for (int i = 0; i < typeParams.Count && i < argTypes.Count; i++) {
            values[typeParams[i].Name] = argTypes[i].Display;
        }
        return values;
    }

    /// <summary>
    /// Works out the type arguments of a generic call from the types of its arguments: the
    /// parameter types are matched against what was passed, and a type parameter that appears in
    /// one of them takes the type it was matched against.
    ///
    ///     func Add[T: numeric?](a T, b T) T        Add(2, 3)          T = int64
    ///     func Sum[T](xs List[T]) T                Sum(xs)            T = int64, for xs List[int64]
    ///
    /// Only structure is matched - a type parameter, List[T], Map[K, V], Nullable[T], Tuple[...],
    /// func(...) and an instantiated generic class - and the arguments are what fix the answer.
    /// When a parameter is named in no parameter type, or one parameter is matched against two
    /// different types, the call has no single answer and the type arguments have to be written
    /// out; that is what returning null means.
    /// </summary>
    private List<KnType>? InferTypeArguments(FuncDecl generic, List<KnType> argTypes) =>
        InferTypeArguments(generic.TypeParams, generic.Params.Select(p => p.Type).ToList(), generic.Where,
                           argTypes, new Dictionary<string, KnType>(StringComparer.Ordinal), generic.Pos);

    /// <summary>
    /// The general form: the type parameters, the parameter types to match against, and whatever is
    /// already known. A generic method needs it because its receiver already fixed the class's
    /// parameters - they arrive pre-bound, and only the method's own are left to work out.
    /// </summary>
    private List<KnType>? InferTypeArguments(IReadOnlyList<TypeParamDecl> typeParamsList,
                                            IReadOnlyList<TypeRef> patterns,
                                            ComptimeExpr? where,
                                            List<KnType> argTypes,
                                            Dictionary<string, KnType> prebound,
                                            SourcePos pos) {
        if (patterns.Count != argTypes.Count) return null;   // arity is somebody else's error
        var typeParams = new HashSet<string>(typeParamsList.Select(p => p.Name), StringComparer.Ordinal);
        if (typeParams.Count == 0) return null;
        var bindings = new Dictionary<string, KnType>(prebound, StringComparer.Ordinal);
        for (int i = 0; i < patterns.Count; i++) {
            if (!MatchType(patterns[i], argTypes[i], typeParams, bindings)) return null;
        }
        // What the arguments did not pin down, the where clause may be able to say: a form that
        // answers '((("U" "int64")))' is telling the call what U is
        if (typeParamsList.Any(p => !bindings.ContainsKey(p.Name)) && where != null && _expander != null) {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var param in typeParamsList) {
                if (bindings.TryGetValue(param.Name, out var already)) known[param.Name] = already.Display;
            }
            var claimed = _expander.ProbeBindings(where, known);
            if (claimed != null) {
                foreach (var kv in claimed) {
                    if (!typeParams.Contains(kv.Key) || bindings.ContainsKey(kv.Key)) continue;
                    var spelled = ResolveType(SpellBack(kv.Value, pos));
                    if (spelled.Kind != TypeKind.Error) bindings[kv.Key] = spelled;
                }
            }
        }
        var result = new List<KnType>();
        foreach (var param in typeParamsList) {
            if (!bindings.TryGetValue(param.Name, out var bound)) return null;   // nothing pinned it down
            result.Add(bound);
        }
        return result;
    }

    /// <summary>A type name back as the TypeRef the checker resolves: 'List[int64]' is 'List[int64]'.</summary>
    private static TypeRef SpellBack(string name, SourcePos pos) =>
        SpellBack(Comptime.TypeSyntax.Parse(name), pos);

    private static TypeRef SpellBack(Comptime.TypeSyntax shape, SourcePos pos) {
        if (shape.Head == "func") {
            var parameters = shape.Args.Count > 0
                ? shape.Args.Take(shape.Args.Count - 1).Select(a => SpellBack(a, pos)).ToList()
                : new List<TypeRef>();
            var result = shape.Args.Count > 0 ? SpellBack(shape.Args[^1], pos) : null;
            return TypeRef.Function(pos, parameters, result);
        }
        return new TypeRef(pos, shape.Head, shape.Args.Select(a => SpellBack(a, pos)).ToList());
    }

    /// <summary>
    /// Matches one written parameter type against the type of the argument passed for it, binding
    /// the type parameters it mentions. False means the match says two different things about one
    /// parameter, or the shapes do not line up, so there is no inference to be had.
    /// </summary>
    private static bool MatchType(TypeRef pattern, KnType actual, HashSet<string> typeParams,
                                  Dictionary<string, KnType> bindings) {
        if (actual.Kind == TypeKind.Error) return true;     // already reported; do not cascade
        // nil is a value of every reference type, so it says nothing about which one this is:
        // 'Pick(nil, Node{v: 7})' is a Pick[Node], decided by the argument that does say
        if (actual.Kind == TypeKind.Nil) return true;
        // a literal has no type of its own yet: its default type is what a type parameter gets
        var given = actual.Kind == TypeKind.UntypedInt ? KnType.Int
                  : actual.Kind == TypeKind.UntypedFloat ? KnType.Float
                  : actual;

        if (pattern.Args.Count == 0 && !pattern.IsFunctionType && typeParams.Contains(pattern.Name)) {
            if (bindings.TryGetValue(pattern.Name, out var existing)) return existing.SameAs(given);
            bindings[pattern.Name] = given;
            return true;
        }

        if (pattern.IsFunctionType) {
            if (given.Kind != TypeKind.Function) return false;
            var parameters = given.FunctionParams ?? Array.Empty<KnType>();
            if (parameters.Count != pattern.Args.Count) return false;
            for (int i = 0; i < parameters.Count; i++) {
                if (!MatchType(pattern.Args[i], parameters[i], typeParams, bindings)) return false;
            }
            if (pattern.ReturnType != null) {
                return MatchType(pattern.ReturnType, given.FunctionReturn ?? KnType.Void, typeParams, bindings);
            }
            return true;
        }

        switch (pattern.Name) {
            case "List":
                return pattern.Args.Count == 1 && given.Kind == TypeKind.List
                    && MatchType(pattern.Args[0], given.ElemType!, typeParams, bindings);
            case "Map":
                return pattern.Args.Count == 2 && given.Kind == TypeKind.Map
                    && MatchType(pattern.Args[0], given.KeyType!, typeParams, bindings)
                    && MatchType(pattern.Args[1], given.ElemType!, typeParams, bindings);
            case "Nullable":
                if (pattern.Args.Count != 1) return false;
                // a T is usable where Nullable[T] is wanted, so 'Nullable[T]' matches a T too
                return MatchType(pattern.Args[0], given.Kind == TypeKind.Nullable ? given.Underlying! : given,
                                 typeParams, bindings);
            case "Tuple": {
                if (given.Kind != TypeKind.Tuple || given.Elements == null) return false;
                if (given.Elements.Count != pattern.Args.Count) return false;
                for (int i = 0; i < pattern.Args.Count; i++) {
                    if (!MatchType(pattern.Args[i], given.Elements[i], typeParams, bindings)) return false;
                }
                return true;
            }
        }

        // an instantiated generic class: 'Box[T]' against the type of a 'Box[int64]' value
        if (pattern.Args.Count > 0) {
            if (given.Kind != TypeKind.Class || given.ClassName == null) return false;
            var shape = Comptime.TypeSyntax.Parse(given.ClassName);
            if (shape.Head != pattern.Name || shape.Args.Count != pattern.Args.Count) return false;
            for (int i = 0; i < shape.Args.Count; i++) {
                if (!MatchType(pattern.Args[i], ResolveSpelled(shape.Args[i]), typeParams, bindings)) return false;
            }
        }
        return true;
    }

    /// <summary>A type written in an instance name ('int64', 'List[int64]') back as a KnType.</summary>
    private static KnType ResolveSpelled(Comptime.TypeSyntax shape) {
        switch (shape.Head) {
            case "int64": return KnType.Int;
            case "int32": return KnType.Int32;
            case "float64": return KnType.Float;
            case "bool": return KnType.Bool;
            case "string": return KnType.String;
            case "List": return shape.Args.Count == 1 ? KnType.ListOf(ResolveSpelled(shape.Args[0])) : KnType.Error;
            case "Map":
                return shape.Args.Count == 2
                    ? KnType.MapOf(ResolveSpelled(shape.Args[0]), ResolveSpelled(shape.Args[1]))
                    : KnType.Error;
            case "Nullable":
                return shape.Args.Count == 1 ? KnType.NullableOf(ResolveSpelled(shape.Args[0])) : KnType.Error;
            case "Tuple":
                return KnType.TupleOf(shape.Args.Select(ResolveSpelled).ToList());
        }
        return shape.Args.Count == 0 ? KnType.Class(shape.Head) : KnType.Error;
    }
    /// <summary>
    /// Evaluates the constraints of a generic declaration for one instantiation:
    /// the inline bounds <c>T: numeric?</c> (each a lisp procedure called with the concrete type
    /// argument) and the single <c>where (...)</c> form, which sees every type parameter bound to
    /// its concrete type name. All of them must hold.
    /// </summary>
    private bool ConstraintsSatisfied(List<TypeParamDecl> typeParams, List<KnType> argTypes,
        ComptimeExpr? where, string declaredName, SourcePos usePos, string declaredFile) {
        // inline bounds first: they are the cheap, most common case
        for (int i = 0; i < typeParams.Count && i < argTypes.Count; i++) {
            string? bound = typeParams[i].Bound;
            if (bound == null) continue;

            // 'T: Shape' names a trait when one is declared with that name; anything else stays a
            // lisp predicate (T: numeric?), exactly as before
            if (TraitBound(bound, declaredFile) is { } trait) {
                if (SatisfiesTrait(argTypes[i], trait)) continue;
                Error(usePos, $"type argument '{argTypes[i].Display}' for '{typeParams[i].Name}' does not implement trait '{trait.Name}'");
                return false;
            }
            if (GenericTraitBound(bound, declaredFile) is { } template) {
                // 'T: Iterator' promises a trait that only means something once it is instantiated,
                // and a bound is a bare name: there is nothing here that could say which one
                Error(usePos, $"'{bound}' is a generic trait: a constraint can only name a trait that takes no type arguments");
                return false;
            }
            if (_expander == null || _expander.EvalTypeParamBound(bound, argTypes[i].Display, usePos)) continue;
            Error(usePos,
                $"type argument '{argTypes[i].Display}' for '{typeParams[i].Name}' does not satisfy '{typeParams[i].Name}: {bound}' of '{declaredName}'");
            return false;
        }

        if (where == null) return true;
        if (_expander == null) return true;
        var values = TypeParamValues(typeParams, argTypes);
        string evaluated = string.Join(", ", values.Select(kv => $"{kv.Key} = \"{kv.Value}\""));
        if (!_expander.EvalConditionBindings(where, values, usePos, out var claimed)) {
            Error(usePos, $"the type arguments do not satisfy 'where{where.Source}' of '{declaredName}' (evaluated with {evaluated})");
            return false;
        }
        // a clause may also say what the type parameters are; the call has already chosen them, so
        // the two answers have to be the same one
        foreach (var kv in claimed) {
            int index = typeParams.FindIndex(p => p.Name == kv.Key);
            if (index < 0 || index >= argTypes.Count) {
                Error(usePos, $"'where{where.Source}' of '{declaredName}' binds '{kv.Key}', which is not a type parameter of it");
                return false;
            }
            if (!string.Equals(argTypes[index].Display, kv.Value, StringComparison.Ordinal)) {
                Error(usePos, $"'where{where.Source}' of '{declaredName}' says {kv.Key} = \"{kv.Value}\", but the call passes " +
                               $"{argTypes[index].Display}");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The trait an inline constraint names, or null when the name is not a trait. A bound is read
    /// like a type, but in the package that <em>wrote</em> it: 'T: Shape' is this package's trait and
    /// 'T: shapes.Shape' is one reached through an import - and the declaration may well be checked
    /// from another file, at an instantiation, where neither name means anything on its own.
    /// </summary>
    private TraitInfo? TraitBound(string bound, string declaredFile) {
        int dot = bound.IndexOf('.');
        if (dot > 0) {
            // 'shapes.Shape': the qualifier is an import of the file the bound was written in
            var import = ImportBindingIn(declaredFile, bound.Substring(0, dot));
            if (import == null) return null;
            string qualified = (import.Target.Name ?? import.Target.DefaultName) + "." + bound.Substring(dot + 1);
            if (!_result.Traits.TryGetValue(qualified, out var imported)) return null;
            import.Used = true;
            return imported;
        }
        return _result.Traits.TryGetValue(Qualified(bound, declaredFile), out var trait) ? trait : null;
    }

    /// <summary>
    /// The generic trait template a bound names, if that is what it is: <c>T: Iterator</c> promises
    /// the trait without saying which instantiation, which a bound cannot express.
    /// </summary>
    private string? GenericTraitBound(string bound, string declaredFile) {
        int dot = bound.IndexOf('.');
        if (dot > 0) {
            var import = ImportBindingIn(declaredFile, bound.Substring(0, dot));
            if (import == null) return null;
            string qualified = (import.Target.Name ?? import.Target.DefaultName) + "." + bound.Substring(dot + 1);
            return _genericTraits.ContainsKey(qualified) ? qualified : null;
        }
        string name = Qualified(bound, declaredFile);
        return _genericTraits.ContainsKey(name) ? name : null;
    }

    /// <summary>True when the type implements the trait (impls exist for classes only).</summary>
    private bool SatisfiesTrait(KnType type, TraitInfo trait) =>
        ImplementsTrait(type, trait.Name);

    /// <summary>
    /// True when <paramref name="type"/> may stand in for the trait: a class that implements it,
    /// or the trait itself (a <c>Show</c> value is already known to implement <c>Show</c>, so
    /// <c>f[Show](s)</c> is fine).
    /// </summary>
    private bool ImplementsTrait(KnType type, string traitName) {
        if (type.IsTrait) return type.TraitName == traitName;
        return ImplementsTrait(type.ClassName ?? "", traitName);
    }

    /// <summary>
    /// True when the named class has an impl of the named trait - or of a trait that builds on it:
    /// 'impl Both for C' with 'trait Both: Base' makes C a Base as well, which is what a bound
    /// <c>T: Base</c> asks about.
    /// </summary>
    private bool ImplementsTrait(string className, string traitName) {
        if (!_result.Classes.TryGetValue(className, out var cls)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TraitInfo>();
        foreach (var impl in cls.Impls) queue.Enqueue(impl.Trait);
        while (queue.Count > 0) {
            var trait = queue.Dequeue();
            if (trait.Name == traitName) return true;
            if (!seen.Add(trait.Name)) continue;
            foreach (var super in trait.Supertraits) queue.Enqueue(super);
        }
        return false;
    }

    // ------------------------------------------------------------ instantiation

    /// <summary>
    /// Creates (or returns) the monomorphized instance of a generic class. The instance is
    /// registered before its field types are resolved, so self-referential generics such as
    /// <c>class Node[T] { next Node[T] }</c> terminate.
    /// </summary>
    private string? InstantiateClass(ClassDecl generic, List<KnType> argTypes, List<TypeRef> argRefs, SourcePos usePos) {
        string instanceName = InstanceName(Qualified(generic.Name, generic.File), argTypes);
        if (_result.Classes.ContainsKey(instanceName)) return instanceName;

        // the constraint is a gate: if it fails, this instantiation does not exist at all
        if (!ConstraintsSatisfied(generic.TypeParams, argTypes, generic.Where, Qualified(generic.Name, generic.File), usePos, generic.File)) return null;

        if (_instanceCount >= MaxInstances) {
            Error(usePos, $"too many generic instantiations (limit is {MaxInstances}); the last request was '{instanceName}'");
            return null;
        }
        _instanceCount++;

        var substitution = BuildSubstitution(generic.TypeParams, argTypes, usePos);
        var info = new ClassInfo(instanceName, generic.IsPublic, generic.File, generic.Pos) { Template = generic };
        info.TypeArguments.AddRange(argTypes);
        _result.Classes[instanceName] = info;
        _result.ClassOrder.Add(info);

        var saved = _typeSubstitution;
        _typeSubstitution = substitution;
        // instantiation happens where the type is DECLARED, not where it is requested: the field
        // and method types must resolve against the declaring package
        string savedFile = _currentFile;
        string savedPackage = _currentPackage;
        _currentFile = generic.File;
        _currentPackage = PackageOf(generic.File);
        string templateName = Qualified(generic.Name, generic.File);
        try {
            int slot = 0;
            foreach (var property in generic.Properties) {
                var type = ResolveType(property.Type);
                if (info.PropertyByName.ContainsKey(property.Name)) {
                    Error(property.NamePos, $"class '{generic.Name}' already has a property named '{property.Name}'");
                    continue;
                }

                FieldInfo? backing = null;
                if (property.IsAuto) {
                    backing = new FieldInfo(property.Name, type, property.IsPublic, slot++, property.Pos);
                    info.Fields.Add(backing);
                    info.FieldByName[property.Name] = backing;
                }

                var pinfo = new PropertyInfo(property.Name, type, property.IsPublic,
                    backing?.Index ?? -1, property.HasGetter, property.HasSetter, property.Pos);
                // dedupes to the template's property symbol (same declaration position)
                pinfo.Symbol = DeclareSymbol(property.Name, SymbolKind.Property,
                    property.NamePos.Line > 0 ? property.NamePos : property.Pos, property.Pos,
                    type, property.IsPublic,
                    _genericClassSymbols.TryGetValue(templateName, out var classSymbol) ? classSymbol : null, property.End);
                if (backing != null) backing.Symbol = pinfo.Symbol;
                info.Properties.Add(pinfo);
                info.PropertyByName[property.Name] = pinfo;

                if (property.IsAuto) continue;
                // accessor bodies are specialized like any other method of the template
                foreach (var decl in AccessorDecls(generic, property, LocalClassRef(generic))) {
                    var specializedAccessor = new Specializer(substitution).Func(decl, decl.Name);
                    bool getter = decl.Name.EndsWith(GetterSuffix, StringComparison.Ordinal);
                    var accessor = new FuncInfo(decl.Name, property.IsPublic, decl.File, decl.Pos, specializedAccessor) {
                        Owner = info,
                        ReceiverType = KnType.Class(instanceName),
                        IsInstance = true,
                        IsSynthetic = true,
                        SyntheticLabel = $"property '{property.Name}' {(getter ? "getter" : "setter")}",
                    };
                    accessor.ParamNames = specializedAccessor.Params.Select(p => p.Name).ToArray();
                    accessor.ParamTypes = specializedAccessor.Params.Select(_ => type).ToArray();
                    accessor.ReturnType = getter ? type : KnType.Void;
                    if (getter) pinfo.Getter = accessor; else pinfo.Setter = accessor;
                    info.Methods[decl.Name] = accessor;
                    info.MethodOrder.Add(accessor);
                    _result.Methods.Add(accessor);
                    _pendingInstances.Enqueue(() => CheckFunctionBody(accessor));
                }
            }

            // the indexer of a generic class, specialized for this instance
            if (generic.Indexer != null) {
                var specializedDecls = IndexerDecls(generic, generic.Indexer, LocalClassRef(generic))
                    .Select(decl => new Specializer(substitution).Func(decl, decl.Name))
                    .ToList();
                DeclareIndexer(info, generic, generic.Indexer, specializedDecls);
                if (info.Indexer != null) {
                    foreach (var accessor in new[] { info.Indexer.Getter, info.Indexer.Setter }) {
                        if (accessor == null) continue;
                        accessor.IsInstance = true;
                        _pendingInstances.Enqueue(() => CheckFunctionBody(accessor));
                    }
                }
            }

            if (_genericMethods.TryGetValue(templateName, out var methods)) {
                var typeParamValues = TypeParamValues(generic.TypeParams, argTypes);
                foreach (var method in methods) {
                    var specialized = new Specializer(substitution).Func(method, method.Name);
                    // the receiver type of a generic method names the template class
                    if (method.Receiver != null) {
                        UseSymbol(generic.Name, method.Receiver.Type.Pos, _genericClassSymbols.TryGetValue(templateName, out var receiverSymbol) ? receiverSymbol : null);
                    }
                    // Phase C: expand comptime forms of this copy with the type parameters bound
                    _expander?.ExpandFunctionBody(specialized, typeParamValues);
                    var minfo = new FuncInfo(method.Name, method.IsPublic, method.File, method.Pos, specialized);
                    minfo.Owner = info;
                    minfo.ReceiverType = KnType.Class(instanceName);
                    minfo.ParamNames = specialized.Params.Select(p => p.Name).ToArray();
                    minfo.ParamTypes = specialized.Params.Select(p => ResolveType(p.Type)).ToArray();
                    minfo.ReturnType = specialized.ReturnType == null ? KnType.Void : ResolveType(specialized.ReturnType);
                    minfo.IsInstance = true;
                    // dedupes to the template method's symbol (same declaration position)
                    minfo.Symbol = DeclareSymbol(method.Name, SymbolKind.Method,
                        method.NamePos.Line > 0 ? method.NamePos : method.Pos, method.Pos,
                        minfo.ReturnType, method.IsPublic,
                        _genericClassSymbols.TryGetValue(templateName, out var templateSymbol) ? templateSymbol : null, method.End);
                    minfo.Symbol.Signature = SignatureOf("func",
                        generic.TypeParams.Select(p => p.Name), method.Params, method.ReturnType);
                    info.Methods[method.Name] = minfo;
                    info.MethodOrder.Add(minfo);
                    _pendingInstances.Enqueue(() => CheckFunctionBody(minfo));
                }
            }
        } finally {
            _typeSubstitution = saved;
            _currentFile = savedFile;
            _currentPackage = savedPackage;
        }
        return instanceName;
    }

    /// <summary>Creates (or returns) the monomorphized instance of a generic function.</summary>
    private FuncInfo? InstantiateFunction(FuncDecl generic, List<KnType> argTypes, List<TypeRef> argRefs, SourcePos usePos) {
        string instanceName = InstanceName(Qualified(generic.Name, generic.File), argTypes);
        if (_result.Functions.TryGetValue(instanceName, out var existing)) return existing;

        if (!ConstraintsSatisfied(generic.TypeParams, argTypes, generic.Where, Qualified(generic.Name, generic.File), usePos, generic.File)) return null;

        if (_instanceCount >= MaxInstances) {
            Error(usePos, $"too many generic instantiations (limit is {MaxInstances}); the last request was '{instanceName}'");
            return null;
        }
        _instanceCount++;

        var substitution = BuildSubstitution(generic.TypeParams, argTypes, usePos);
        var specialized = new Specializer(substitution).Func(generic, instanceName);
        _expander?.ExpandFunctionBody(specialized, TypeParamValues(generic.TypeParams, argTypes));
        var info = new FuncInfo(instanceName, generic.IsPublic, generic.File, generic.Pos, specialized);
        info.ParamNames = specialized.Params.Select(p => p.Name).ToArray();
        info.IsInstance = true;
        info.Symbol = DeclareSymbol(generic.Name, SymbolKind.Function,
            generic.NamePos.Line > 0 ? generic.NamePos : generic.Pos, generic.Pos,
            info.ReturnType, generic.IsPublic, null, generic.End);
        _result.Functions[instanceName] = info;

        var saved = _typeSubstitution;
        _typeSubstitution = substitution;
        // resolve in the declaring package, exactly like a class instantiation
        string savedFile = _currentFile;
        string savedPackage = _currentPackage;
        _currentFile = generic.File;
        _currentPackage = PackageOf(generic.File);
        try {
            info.ParamTypes = specialized.Params.Select(p => ResolveType(p.Type)).ToArray();
            info.ReturnType = specialized.ReturnType == null ? KnType.Void : ResolveType(specialized.ReturnType);
        } finally {
            _typeSubstitution = saved;
            _currentFile = savedFile;
            _currentPackage = savedPackage;
        }
        _pendingInstances.Enqueue(() => CheckFunctionBody(info));
        return info;
    }

    /// <summary>
    /// A template's signature as it was written: what an editor shows for a declaration that has no
    /// single type. <c>func[T](xs List[T], fallback T) T</c>, <c>func[U](f func(T) U) List[U]</c>.
    /// </summary>
    private static string SignatureOf(string keyword, IEnumerable<string> typeParams, IEnumerable<Param> parameters,
        TypeRef? returnType) {
        var parametersText = string.Join(", ", parameters.Select(p => $"{p.Name} {p.Type}"));
        string text = keyword + TypeParameterList(typeParams) + "(" + parametersText + ")";
        return returnType == null ? text : text + " " + returnType;
    }

    private static string TypeParameterList(IEnumerable<string> typeParams) {
        var names = typeParams.ToList();
        return names.Count == 0 ? "" : "[" + string.Join(", ", names) + "]";
    }

    private static string TypeParameterList(IEnumerable<TypeParamDecl> typeParams) =>
        TypeParameterList(typeParams.Select(p => p.Name));

    private KnType Scalar(TypeRef type, KnType scalar) {
        if (type.Args.Count > 0) Error(type.Pos, $"type '{type.Name}' does not take type arguments");
        return scalar;
    }

    private static bool IsTypeName(string name) =>
        name is "int64" or "int32" or "float64" or "bool" or "string";

    /// <summary>True when a stored name is a class or a trait of this program.</summary>
    private bool IsKnownTypeName(string name) =>
        _result.Classes.ContainsKey(name) || _genericClasses.ContainsKey(name) ||
        _result.Traits.ContainsKey(name) || _genericTraits.ContainsKey(name);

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

        switch (b.Op) {
            case "&&":
            case "||":
                Pin(b.Left, KnType.Bool, b.Left.Pos, $"the left operand of '{b.Op}'");
                Pin(b.Right, KnType.Bool, b.Right.Pos, $"the right operand of '{b.Op}'");
                return KnType.Bool;

            case "+":
                if (ltOp.Kind == TypeKind.String || rtOp.Kind == TypeKind.String) {
                    if (ltOp.Kind != TypeKind.String || rtOp.Kind != TypeKind.String) {
                        Error(b.Pos, $"invalid operation: {lt.Display} + {rt.Display}");
                        return KnType.Error;
                    }
                    // Nullable[string] + string stays Nullable[string]
                    return Set(b, lifted ? KnType.NullableOf(KnType.String) : KnType.String);
                }
                goto case "-";

            case "-":
            case "*":
            case "/":
            case "%": {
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

            case "<":
            case "<=":
            case ">":
            case ">=": {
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

            case "==":
            case "!=": {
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
        var bindings = new Dictionary<string, KnType>(StringComparer.Ordinal);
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
                if (bindings.TryGetValue(param.Name, out var already)) knownShapes[param.Name] = already.Display;
            }
            var claimed = _expander.ProbeBindings(generic.Where, knownShapes);
            if (claimed != null) {
                foreach (var kv in claimed) {
                    if (!typeParams.Contains(kv.Key) || bindings.ContainsKey(kv.Key)) continue;
                    var spelled = ResolveType(SpellBack(kv.Value, cl.Type.Pos));
                    if (spelled.Kind != TypeKind.Error) bindings[kv.Key] = spelled;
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
            args.Add(ToTypeRef(bound, cl.Type.Pos));
        }
        // the class name is written as it was - only the arguments are new - so the ordinary
        // path still sees it, resolves it and counts the use of whatever it names
        var spelledType = new TypeRef(cl.Type.Pos, cl.Type.Name, args) { QualifierPos = cl.Type.QualifierPos };
        return ResolveType(spelledType);
    }

    // ----------------------------------------------------------------- pinning

    /// <summary>
    /// Fixes the type of an expression so that it is usable where <paramref name="target"/> is
    /// required. Untyped constants are converted (and their operand subtrees pinned with them).
    /// </summary>
    private void Pin(Expr e, KnType target, SourcePos usePos, string context) {
        if (_result.TypeOf(e) is not { } t) return;
        if (t.Kind == TypeKind.Error || target.Kind == TypeKind.Error) return;
        if (t.SameAs(target)) return;
        if (t.Kind == TypeKind.Nil && (target.IsReference || target.IsNullableType)) return;

        // a class value is usable where a trait type is expected when the class implements it:
        // 'var s Show = Dog{…}'. Which class it really is only matters at run time, where a call
        // through the trait is dispatched on the value's own class (T3, dynamic dispatch).
        if (target.IsTrait && t.IsClass) {
            if (ImplementsTrait(t.ClassName!, target.TraitName!)) return;
            Error(usePos, $"cannot use {t.Display} as {target.Display} in {context}: " +
                          $"class '{t.Display}' does not implement trait '{target.TraitName}'");
            return;
        }

        // T is implicitly convertible to Nullable[T] (C# implicit lifting)
        if (target.IsNullableType && !t.IsUntyped && t.SameAs(target.Underlying!)) return;
        if (target.IsNullableType && t.IsUntyped) {
            var lifted = target.Underlying!;
            if (lifted.Kind is TypeKind.Int or TypeKind.Int32 or TypeKind.Float) {
                _result.For(e).Type = lifted;
                PinChildren(e, lifted, context);
                return;
            }
        }
        // Nullable[T] is not T: the value has to be unwrapped first
        if (t.IsNullableType) {
            Error(usePos,
                $"cannot use {t.Display} as {target.Display} in {context}: use '??' to give it a fallback value or '.Value' to unwrap it");
            _result.For(e).Type = KnType.Error;
            return;
        }

        if (t.IsUntyped) {
            if (target.Kind == TypeKind.UntypedFloat && t.Kind == TypeKind.UntypedInt) {
                _result.For(e).Type = KnType.UntypedFloat;
                PinChildren(e, KnType.UntypedFloat, context);
                return;
            }
            if (target.Kind is TypeKind.Int or TypeKind.Int32 && t.Kind == TypeKind.UntypedInt) {
                _result.For(e).Type = target;
                PinChildren(e, target, context);
                return;
            }
            if (target.Kind == TypeKind.Float) {
                _result.For(e).Type = KnType.Float;
                PinChildren(e, KnType.Float, context);
                return;
            }
            Error(usePos, $"cannot use {t.Display} constant as {target.Display} in {context}");
            return;
        }

        Error(usePos, $"cannot use value of type {t.Display} as {target.Display} in {context}");
    }

    private void PinChildren(Expr e, KnType target, string context) {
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
    private KnType Default(Expr e, KnType natural) {
        if (natural.Kind == TypeKind.UntypedInt) {
            Pin(e, KnType.Int, e.Pos, "this declaration");
            return KnType.Int;
        }
        if (natural.Kind == TypeKind.UntypedFloat) {
            Pin(e, KnType.Float, e.Pos, "this declaration");
            return KnType.Float;
        }
        return natural;
    }
}
