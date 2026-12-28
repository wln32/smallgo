namespace Knot.Lisp;
using Knot.Comptime;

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
        // ---- the same facts as maps: one question, one answer to look things up in
        Define(g, "fields-of", 1, 1, (e, a) => {
            string cls = Str(a[0], "fields-of");
            var names = host.FieldNames(cls) ?? throw new LispException($"unknown class '{cls}'");
            var types = host.FieldTypes(cls) ?? Array.Empty<string>();
            var pairs = new List<(LVal Key, LVal Value)>();
            for (int i = 0; i < names.Count; i++) {
                pairs.Add((new LString(names[i]), new LString(i < types.Count ? types[i] : "")));
            }
            return new LMap(pairs);
        });
        Define(g, "methods-of", 1, 1, (e, a) => {
            string cls = Str(a[0], "methods-of");
            var names = host.MethodNames(cls) ?? throw new LispException($"unknown class '{cls}'");
            var pairs = new List<(LVal Key, LVal Value)>();
            foreach (string name in names) {
                var parameters = host.MethodParamTypes(cls, name) ?? Array.Empty<string>();
                string result = host.MethodReturnType(cls, name) ?? "";
                pairs.Add((new LString(name), new LString($"({string.Join(", ", parameters)}) : {result}")));
            }
            return new LMap(pairs);
        });
        // every trait the class implements - supertraits included, and asked through the impl
        // table while the checker is running, so generic impls answer too
        Define(g, "impls-of", 1, 1, (e, a) => {
            string cls = Str(a[0], "impls-of");
            var found = new List<LVal>();
            foreach (string trait in host.TraitNames) {
                if (host.Implements(cls, trait)) found.Add(new LString(trait));
            }
            return new LList(found.ToArray());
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

        // ---- type shapes: a type parameter arrives as a name ("List[int64]"), and a constraint
        // that wants to look inside it needs the name as data: ("List" ("int64"))
        Define(g, "type-of", 1, 1, (e, a) => {
            if (a[0] is LString name) return Knot.Comptime.TypeSyntax.Parse(name.Value).ToLisp();
            // already a shape: hand it back, so (type-of (type-of t)) is just (type-of t)
            return a[0];
        });
        Define(g, "type-head", 1, 1, (e, a) => {
            var shape = Shape(a[0], "type-head");
            return new LString(shape.Head);
        });
        Define(g, "type-args", 1, 1, (e, a) => {
            var shape = Shape(a[0], "type-args");
            return LValOps.List(shape.Args.Select(x => x.ToLisp()));
        });
        Define(g, "type-string", 1, 1, (e, a) => {
            if (a[0] is LString name) return new LString(name.Value);
            return new LString(Shape(a[0], "type-string").ToString());
        });

        // ---- the same shapes, read-only: what types exist, and whether two names mean one type.
        // The table stays the compiler's; this is a window onto it, not a copy of it.
        Define(g, "types", 0, 0, (e, a) => LValOps.ListFrom(
            new[] { "int64", "int32", "float64", "bool", "string" }
                .Concat(host.ClassNames)
                .Concat(host.TraitNames)
                .ToArray()));
        Define(g, "type-exists?", 1, 1, (e, a) =>
            LBool.Of(TypeKnown(host, Shape(a[0], "type-exists?"))));
        Define(g, "same-type?", 2, 2, (e, a) =>
            LBool.Of(Shape(a[0], "same-type?").SameAs(Shape(a[1], "same-type?"))));
    }

    /// <summary>
    /// Is this a type the compiler knows? Scalars, the four containers with arguments that are
    /// themselves types, a class with the right number of type arguments, or a trait. It answers
    /// "would that name resolve", which is what a constraint wants before it starts looking inside.
    /// </summary>
    private static bool TypeKnown(IComptimeHost host, TypeSyntax shape) {
        switch (shape.Head) {
            case "int64": case "int32": case "float64": case "bool": case "string":
                return shape.Args.Count == 0;
            case "List": case "Nullable":
                return shape.Args.Count == 1 && TypeKnown(host, shape.Args[0]);
            case "Map":
                return shape.Args.Count == 2 && TypeKnown(host, shape.Args[0]) && TypeKnown(host, shape.Args[1]);
            case "Tuple":
                return shape.Args.Count > 0 && shape.Args.All(x => TypeKnown(host, x));
            case "func":
                return shape.Args.All(x => TypeKnown(host, x));
        }
        if (host.IsTrait(shape.Head)) return shape.Args.Count == 0;
        if (!host.HasClass(shape.Head)) return false;
        var typeParams = host.TypeParams(shape.Head) ?? Array.Empty<string>();
        return shape.Args.Count == typeParams.Count && shape.Args.All(x => TypeKnown(host, x));
    }

    /// <summary>
    /// A type as a shape, from either way of writing one: the name ("List[int64]") or the shape
    /// ("List" ("int64")). Both mean the same thing, so every procedure that takes a type accepts
    /// either - a constraint may have a name in hand (a type parameter) or a shape (from type-of).
    /// </summary>
    private static TypeSyntax Shape(LVal value, string who) {
        if (value is LString name) return TypeSyntax.Parse(name.Value);
        return TypeSyntax.FromLisp(value) ?? throw new LispException(
            $"{who} expects a type: a name or a shape like (\"List\" (\"int64\")), got {value.Print(true)}");
    }

    private static void Define(LispEnv g, string name, int min, int max, LispBuiltinFn fn) =>
        g.Define(name, new LBuiltin(name, min, max, fn));

    private static string Str(LVal v, string who) =>
        v is LString s ? s.Value : throw new LispException($"{who} expects a string, got {v.Print(true)}");
}
