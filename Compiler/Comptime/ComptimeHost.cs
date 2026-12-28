using Knot.Lisp;
using Knot.Syntax;

namespace Knot.Comptime;

/// <summary>
/// Declaration-level snapshot of the program, handed to lisp code through the reflection
/// builtins. Built after parsing and before comptime expansion, so it never depends on types.
/// </summary>
public sealed class ComptimeHost : IComptimeHost {
    public const string CompilerVersion = "knot 0.1.0";

    private readonly Dictionary<string, ClassDecl> _classes = new();
    private readonly Dictionary<string, FuncDecl> _functions = new();
    private readonly Dictionary<string, List<FuncDecl>> _methods = new();
    private readonly List<string> _classNames = new();
    private readonly List<string> _functionNames = new();
    private readonly List<string> _globalNames = new();
    private readonly List<string> _constNames = new();
    private readonly List<string> _sourceFiles = new();

    // packages: reflection sees the whole program, so it also has to say where a name lives
    private readonly List<string> _packageNames = new();
    private readonly Dictionary<string, string> _packageOfClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _packageOfFunction = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _classesOfPackage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _functionsOfPackage = new(StringComparer.Ordinal);

    public ComptimeHost(List<ParsedFile> files) {
        foreach (var file in files) {
            _sourceFiles.Add(file.Path);
            NotePackage(file.Package);
            foreach (var decl in file.Program.Decls) {
                switch (decl) {
                    case ClassDecl cls:
                        if (_classes.TryAdd(cls.Name, cls)) {
                            _classNames.Add(cls.Name);
                            _packageOfClass[cls.Name] = file.Package;
                            Of(_classesOfPackage, file.Package).Add(cls.Name);
                        }
                        break;
                    case FuncDecl fn when fn.Receiver == null:
                        if (_functions.TryAdd(fn.Name, fn)) {
                            _functionNames.Add(fn.Name);
                            _packageOfFunction[fn.Name] = file.Package;
                            Of(_functionsOfPackage, file.Package).Add(fn.Name);
                        }
                        break;
                    case FuncDecl method when method.Receiver != null: {
                        string owner = method.Receiver.Type.ToString();
                        if (!_methods.TryGetValue(owner, out var list)) {
                            list = new List<FuncDecl>();
                            _methods[owner] = list;
                        }
                        list.Add(method);
                        break;
                    }
                    case ValueDecl vd:
                        if (vd.IsConst) {
                            if (!_constNames.Contains(vd.Name)) _constNames.Add(vd.Name);
                        } else {
                            if (!_globalNames.Contains(vd.Name)) _globalNames.Add(vd.Name);
                        }
                        break;
                    case TraitDecl trait: {
                        if (!_traitNames.Contains(trait.Name)) _traitNames.Add(trait.Name);
                        var list = new List<string>();
                        foreach (var method in trait.Methods) list.Add(method.Name);
                        _traitMethods[trait.Name] = list;
                        break;
                    }
                    case ImplDecl impl: {
                        string class2 = impl.Receiver.Name;
                        if (!_traitsOfClass.TryGetValue(class2, out var traits)) {
                            traits = new List<string>();
                            _traitsOfClass[class2] = traits;
                        }
                        // an inherent impl ('impl Point { … }') promises no trait, but its methods
                        // and static functions are members of the class all the same
                        if (impl.Trait != null && !traits.Contains(impl.Trait.Name)) traits.Add(impl.Trait.Name);
                        foreach (var member in impl.Methods) {
                            if (!_methods.TryGetValue(class2, out var list)) {
                                list = new List<FuncDecl>();
                                _methods[class2] = list;
                            }
                            list.Add(member);
                        }
                        break;
                    }
                }
            }
        }
    }

    // ---- traits: what a class promised, and what a trait asks for

    private readonly List<string> _traitNames = new();
    private readonly Dictionary<string, List<string>> _traitMethods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _traitsOfClass = new(StringComparer.Ordinal);

    public IReadOnlyList<string> TraitNames => _traitNames;

    public IReadOnlyList<string> TraitsOfClass(string className) =>
        _traitsOfClass.TryGetValue(className, out var traits) ? traits : Array.Empty<string>();

    /// <summary>
    /// Asked before the snapshot when it is installed. The snapshot only knows what was declared
    /// ('impl Iterator[T] for WrapIter[T]' says WrapIter implements Iterator, not what an
    /// instantiation of it does); the checker - which owns the impl table and the trait
    /// instantiations - answers those questions while it is checking, and answers null for
    /// anything it does not know, which is when the snapshot has the last word.
    /// </summary>
    public Func<string, string, bool?>? ImplementsOracle { get; set; }

    public bool Implements(string className, string traitName) =>
        ImplementsOracle?.Invoke(className, traitName) ??
        (_traitsOfClass.TryGetValue(className, out var traits) && traits.Contains(traitName));

    public IReadOnlyList<string> TraitMethodNames(string traitName) =>
        _traitMethods.TryGetValue(traitName, out var methods) ? methods : Array.Empty<string>();

    public bool IsTrait(string name) => _traitNames.Contains(name);

    public string Version => CompilerVersion;
    public IReadOnlyList<string> SourceFiles => _sourceFiles;
    public IReadOnlyList<string> ClassNames => _classNames;
    public IReadOnlyList<string> FunctionNames => _functionNames;
    public IReadOnlyList<string> GlobalNames => _globalNames;
    public IReadOnlyList<string> ConstNames => _constNames;
    public IReadOnlyList<string> PackageNames => _packageNames;

    public IReadOnlyList<string> ClassNamesOf(string package) =>
        _classesOfPackage.TryGetValue(package, out var names) ? names : Array.Empty<string>();

    public IReadOnlyList<string> FunctionNamesOf(string package) =>
        _functionsOfPackage.TryGetValue(package, out var names) ? names : Array.Empty<string>();

    public string? PackageOfClass(string className) =>
        _packageOfClass.TryGetValue(className, out var package) ? package : null;

    public string? PackageOfFunction(string function) =>
        _packageOfFunction.TryGetValue(function, out var package) ? package : null;

    private void NotePackage(string package) {
        if (!_packageNames.Contains(package)) _packageNames.Add(package);
    }

    private static List<string> Of(Dictionary<string, List<string>> map, string key) {
        if (!map.TryGetValue(key, out var list)) {
            list = new List<string>();
            map[key] = list;
        }
        return list;
    }

    public bool HasClass(string className) => _classes.ContainsKey(className);

    /// <summary>
    /// Type parameter names of a generic class declaration. Reflection stays at the declaration
    /// level: instantiations such as <c>Box[int64]</c> do not exist when comptime runs.
    /// </summary>
    public IReadOnlyList<string>? TypeParams(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.TypeParams.Select(p => p.Name).ToList()
            : null;

    /// <summary>
    /// A class's storage: the auto-properties, i.e. everything a value of that class holds.
    /// Knot has no fields, so this stays the "what does it store" question of the reflection API.
    /// </summary>
    public IReadOnlyList<string>? FieldNames(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Properties.Where(p => p.IsAuto).Select(p => p.Name).ToList()
            : null;

    public IReadOnlyList<string>? MethodNames(string className) =>
        _classes.TryGetValue(className, out _)
            ? (_methods.TryGetValue(className, out var list) ? list.Select(m => m.Name).ToList() : new List<string>())
            : null;

    public IReadOnlyList<string>? FieldTypes(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Properties.Where(p => p.IsAuto).Select(p => p.Type.ToString()).ToList()
            : null;

    public IReadOnlyList<string>? MethodParamTypes(string className, string method) =>
        _methods.TryGetValue(className, out var list)
            ? list.FirstOrDefault(m => m.Name == method)?.Params.Select(p => p.Type.ToString()).ToList()
            : null;

    public string? ClassFile(string className) =>
        _classes.TryGetValue(className, out var cls) ? cls.File : null;

    public bool HasField(string className, string field) =>
        _classes.TryGetValue(className, out var cls) && cls.Properties.Any(p => p.IsAuto && p.Name == field);

    public bool HasMethod(string className, string method) =>
        _methods.TryGetValue(className, out var list) && list.Any(m => m.Name == method);

    public string? FieldType(string className, string field) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Properties.FirstOrDefault(p => p.IsAuto && p.Name == field)?.Type.ToString()
            : null;

    public int? MethodParamCount(string className, string method) =>
        _methods.TryGetValue(className, out var list)
            ? list.FirstOrDefault(m => m.Name == method)?.Params.Count
            : null;

    public string? MethodReturnType(string className, string method) =>
        _methods.TryGetValue(className, out var list)
            ? (list.FirstOrDefault(m => m.Name == method)?.ReturnType?.ToString() ?? "void")
            : null;

    public int? FunctionParamCount(string function) =>
        _functions.TryGetValue(function, out var fn) ? fn.Params.Count : null;

    public string? TypeKind(string typeName) {
        switch (typeName) {
            case "int64":
            case "float64":
            case "bool":
            case "string":
                return typeName;
        }
        int bracket = typeName.IndexOf('[');
        string head = bracket < 0 ? typeName : typeName.Substring(0, bracket);
        if (head is "List" or "Map") return head;
        return _classes.ContainsKey(typeName) ? "class" : null;
    }

    public void RemoveClass(string className) {
        _classes.Remove(className);
        _methods.Remove(className);
        _classNames.Remove(className);
    }

    public void RemoveFunction(string functionName) {
        _functions.Remove(functionName);
        _functionNames.Remove(functionName);
    }

    public void RemoveGlobal(string name) => _globalNames.Remove(name);

    public void RemoveConst(string name) => _constNames.Remove(name);
}
