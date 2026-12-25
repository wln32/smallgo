namespace Knot.Lisp;

/// <summary>
/// Compile-time reflection surface exposed to lisp code. Implemented by the comptime host,
/// which snapshots the declarations of the program being compiled.
/// </summary>
public interface IComptimeHost {
    string Version { get; }
    IReadOnlyList<string> SourceFiles { get; }
    IReadOnlyList<string> ClassNames { get; }
    IReadOnlyList<string> FunctionNames { get; }
    IReadOnlyList<string> GlobalNames { get; }
    IReadOnlyList<string> ConstNames { get; }

    bool HasClass(string className);
    IReadOnlyList<string>? TypeParams(string className);
    IReadOnlyList<string>? FieldNames(string className);
    IReadOnlyList<string>? FieldTypes(string className);
    IReadOnlyList<string>? MethodNames(string className);
    IReadOnlyList<string>? MethodParamTypes(string className, string method);
    string? ClassFile(string className);
    bool HasField(string className, string field);
    bool HasMethod(string className, string method);
    string? FieldType(string className, string field);
    int? MethodParamCount(string className, string method);
    string? MethodReturnType(string className, string method);
    int? FunctionParamCount(string function);

    /// <summary>
    /// Classifies a type name: "int64" | "float64" | "bool" | "string" | "class" | "List" | "Map",
    /// or null when the name is not a type. Used by constraint predicates.
    /// </summary>
    string? TypeKind(string typeName);

    // ---- packages: reflection looks at the whole program, but a name only means something
    // inside its package, so the package of a declaration is queryable and filterable

    /// <summary>Package names of the program, in the order they were loaded.</summary>
    IReadOnlyList<string> PackageNames { get; }

    /// <summary>Classes declared in one package (empty when the package is unknown).</summary>
    IReadOnlyList<string> ClassNamesOf(string package);

    /// <summary>Functions (not methods) declared in one package.</summary>
    IReadOnlyList<string> FunctionNamesOf(string package);

    /// <summary>The package a class is declared in, or null.</summary>
    string? PackageOfClass(string className);

    /// <summary>The package a function is declared in, or null.</summary>
    string? PackageOfFunction(string function);

    // ---- traits

    /// <summary>Every trait of the program.</summary>
    IReadOnlyList<string> TraitNames { get; }

    /// <summary>The traits a class implements.</summary>
    IReadOnlyList<string> TraitsOfClass(string className);

    /// <summary>True when the class implements the trait.</summary>
    bool Implements(string className, string traitName);

    /// <summary>The methods a trait asks for.</summary>
    IReadOnlyList<string> TraitMethodNames(string traitName);

    /// <summary>True when a trait of that name is declared (a constraint may name a trait).</summary>
    bool IsTrait(string name);

    /// <summary>
    /// Removes a declaration from the reflection view. Used when a <c>where</c> clause drops a
    /// declaration at compile time, so that later comptime forms no longer see it.
    /// </summary>
    void RemoveClass(string className);
    void RemoveFunction(string functionName);
    void RemoveGlobal(string name);
    void RemoveConst(string name);
}

/// <summary>Installs the compile-time reflection procedures into the lisp environment.</summary>
public static class HostBuiltins {
    public static void Install(LispEvaluator ev, IComptimeHost host) {
        var g = ev.Global;

        Define(g, "type-kind", 1, 1, (e, a) => {
            var kind = host.TypeKind(Str(a[0], "type-kind"));
            return kind == null ? LBool.False : new LString(kind);
        });
        Define(g, "classes", 0, 0, (e, a) => LValOps.ListFrom(host.ClassNames.ToArray()));
        Define(g, "class?", 1, 1, (e, a) => LBool.Of(host.HasClass(Str(a[0], "class?"))));
        Define(g, "type-params", 1, 1, (e, a) => {
            string cls = Str(a[0], "type-params");
            var names = host.TypeParams(cls) ?? throw new LispException($"unknown class '{cls}'");
            return LValOps.ListFrom(names.ToArray());
        });
        Define(g, "fields", 1, 1, (e, a) => {
            string cls = Str(a[0], "fields");
            var names = host.FieldNames(cls) ?? throw new LispException($"unknown class '{cls}'");
            return LValOps.ListFrom(names.ToArray());
        });
        Define(g, "methods", 1, 1, (e, a) => {
            string cls = Str(a[0], "methods");
            var names = host.MethodNames(cls) ?? throw new LispException($"unknown class '{cls}'");
            return LValOps.ListFrom(names.ToArray());
        });
        Define(g, "has-field", 2, 2, (e, a) => LBool.Of(host.HasField(Str(a[0], "has-field"), Str(a[1], "has-field"))));
        Define(g, "field-types", 1, 1, (e, a) => {
            string cls = Str(a[0], "field-types");
            var names = host.FieldTypes(cls) ?? throw new LispException($"unknown class '{cls}'");
            return LValOps.ListFrom(names.ToArray());
        });
        Define(g, "method-params", 2, 2, (e, a) => {
            var types = host.MethodParamTypes(Str(a[0], "method-params"), Str(a[1], "method-params"));
            return types == null ? LBool.False : LValOps.ListFrom(types.ToArray());
        });
        Define(g, "class-file", 1, 1, (e, a) => {
            var file = host.ClassFile(Str(a[0], "class-file"));
            return file == null ? LBool.False : new LString(file);
        });
        Define(g, "has-method", 2, 2, (e, a) => LBool.Of(host.HasMethod(Str(a[0], "has-method"), Str(a[1], "has-method"))));
        Define(g, "field-type", 2, 2, (e, a) => {
            var t = host.FieldType(Str(a[0], "field-type"), Str(a[1], "field-type"));
            return t == null ? LBool.False : new LString(t);
        });
        Define(g, "method-arity", 2, 2, (e, a) => {
            var n = host.MethodParamCount(Str(a[0], "method-arity"), Str(a[1], "method-arity"));
            return n == null ? LBool.False : new LInt(n.Value);
        });
        Define(g, "method-returns", 2, 2, (e, a) => {
            var t = host.MethodReturnType(Str(a[0], "method-returns"), Str(a[1], "method-returns"));
            return t == null ? LBool.False : new LString(t);
        });
        Define(g, "functions", 0, 0, (e, a) => LValOps.ListFrom(host.FunctionNames.ToArray()));
        Define(g, "function-arity", 1, 1, (e, a) => {
            var n = host.FunctionParamCount(Str(a[0], "function-arity"));
            return n == null ? LBool.False : new LInt(n.Value);
        });
        Define(g, "globals", 0, 0, (e, a) => LValOps.ListFrom(host.GlobalNames.ToArray()));
        Define(g, "consts", 0, 0, (e, a) => LValOps.ListFrom(host.ConstNames.ToArray()));
        Define(g, "source-files", 0, 0, (e, a) => LValOps.ListFrom(host.SourceFiles.ToArray()));
        Define(g, "compiler-version", 0, 0, (e, a) => new LString(host.Version));

        // ---- packages
        Define(g, "packages", 0, 0, (e, a) => LValOps.ListFrom(host.PackageNames.ToArray()));
        Define(g, "classes-of", 1, 1, (e, a) => LValOps.ListFrom(host.ClassNamesOf(Str(a[0], "classes-of")).ToArray()));
        Define(g, "functions-of", 1, 1, (e, a) => LValOps.ListFrom(host.FunctionNamesOf(Str(a[0], "functions-of")).ToArray()));
        Define(g, "package-of", 1, 1, (e, a) => {
            string name = Str(a[0], "package-of");
            string? package = host.PackageOfClass(name) ?? host.PackageOfFunction(name);
            return package == null ? LBool.False : new LString(package);
        });

        // ---- traits: (traits) every trait, (traits "Circle") what a class implements
        Define(g, "traits", 0, 1, (e, a) => a.Length == 0
            ? LValOps.ListFrom(host.TraitNames.ToArray())
            : LValOps.ListFrom(host.TraitsOfClass(Str(a[0], "traits")).ToArray()));
        Define(g, "trait-methods", 1, 1, (e, a) => LValOps.ListFrom(host.TraitMethodNames(Str(a[0], "trait-methods")).ToArray()));
        Define(g, "implements?", 2, 2, (e, a) =>
            host.Implements(Str(a[0], "implements?"), Str(a[1], "implements?")) ? LBool.True : LBool.False);
    }

    private static void Define(LispEnv g, string name, int min, int max, LispBuiltinFn fn) =>
        g.Define(name, new LBuiltin(name, min, max, fn));

    private static string Str(LVal v, string who) =>
        v is LString s ? s.Value : throw new LispException($"{who} expects a string, got {v.Print(true)}");
}
