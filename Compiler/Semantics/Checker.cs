using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

/// <summary>
/// Name resolution and type checking for Knot v1. Every expression node gets a resolved
/// type in <see cref="CheckResult.Types"/>; untyped constants are "pinned" to a concrete type
/// by the context that consumes them, which is what the interpreter later uses to coerce.
/// </summary>
public sealed partial class Checker {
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
    /// Trait impl templates such as <c>impl Iterator[U] for WhereIter[U]</c>, keyed by the
    /// generic class's declared name. Applied when that class is instantiated.
    /// </summary>
    private readonly Dictionary<string, List<ImplDecl>> _traitImplTemplates = new(StringComparer.Ordinal);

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
        // the lisp side can ask about the impl table while the checker is running - '(implements?
        // T "Shape")' in a where clause is the same question 'T: Shape' asks, so it gets the same
        // answer, from the same table, and falls back to the declaration snapshot for the rest
        if (expander?.Host is Knot.Comptime.ComptimeHost host) host.ImplementsOracle = ImplementsByName;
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
}
