using SmallGo.Lisp;
using SmallGo.Syntax;

namespace SmallGo.Comptime;

/// <summary>
/// Declaration-level snapshot of the program, handed to lisp code through the reflection
/// builtins. Built after parsing and before comptime expansion, so it never depends on types.
/// </summary>
public sealed class ComptimeHost : IComptimeHost {
    public const string CompilerVersion = "smallgo 0.1.0";

    private readonly Dictionary<string, ClassDecl> _classes = new();
    private readonly Dictionary<string, FuncDecl> _functions = new();
    private readonly Dictionary<string, List<FuncDecl>> _methods = new();
    private readonly List<string> _classNames = new();
    private readonly List<string> _functionNames = new();
    private readonly List<string> _globalNames = new();
    private readonly List<string> _constNames = new();
    private readonly List<string> _sourceFiles = new();

    public ComptimeHost(List<ParsedFile> files) {
        foreach (var file in files) {
            _sourceFiles.Add(file.Path);
            foreach (var decl in file.Program.Decls) {
                switch (decl) {
                    case ClassDecl cls:
                        if (_classes.TryAdd(cls.Name, cls)) _classNames.Add(cls.Name);
                        break;
                    case FuncDecl fn when fn.Receiver == null:
                        if (_functions.TryAdd(fn.Name, fn)) _functionNames.Add(fn.Name);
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
                }
            }
        }
    }

    public string Version => CompilerVersion;
    public IReadOnlyList<string> SourceFiles => _sourceFiles;
    public IReadOnlyList<string> ClassNames => _classNames;
    public IReadOnlyList<string> FunctionNames => _functionNames;
    public IReadOnlyList<string> GlobalNames => _globalNames;
    public IReadOnlyList<string> ConstNames => _constNames;

    public bool HasClass(string className) => _classes.ContainsKey(className);

    /// <summary>
    /// Type parameter names of a generic class declaration. Reflection stays at the declaration
    /// level: instantiations such as <c>Box[int64]</c> do not exist when comptime runs.
    /// </summary>
    public IReadOnlyList<string>? TypeParams(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.TypeParams.Select(p => p.Name).ToList()
            : null;

    public IReadOnlyList<string>? FieldNames(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Fields.Select(f => f.Name).ToList()
            : null;

    public IReadOnlyList<string>? MethodNames(string className) =>
        _classes.TryGetValue(className, out _)
            ? (_methods.TryGetValue(className, out var list) ? list.Select(m => m.Name).ToList() : new List<string>())
            : null;

    public IReadOnlyList<string>? FieldTypes(string className) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Fields.Select(f => f.Type.ToString()).ToList()
            : null;

    public IReadOnlyList<string>? MethodParamTypes(string className, string method) =>
        _methods.TryGetValue(className, out var list)
            ? list.FirstOrDefault(m => m.Name == method)?.Params.Select(p => p.Type.ToString()).ToList()
            : null;

    public string? ClassFile(string className) =>
        _classes.TryGetValue(className, out var cls) ? cls.File : null;

    public bool HasField(string className, string field) =>
        _classes.TryGetValue(className, out var cls) && cls.Fields.Any(f => f.Name == field);

    public bool HasMethod(string className, string method) =>
        _methods.TryGetValue(className, out var list) && list.Any(m => m.Name == method);

    public string? FieldType(string className, string field) =>
        _classes.TryGetValue(className, out var cls)
            ? cls.Fields.FirstOrDefault(f => f.Name == field)?.Type.ToString()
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
