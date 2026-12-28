using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

public sealed partial class Checker {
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
        if (dot > 0 && !type.IsSubstituted) {
            string? qualified = QualifiedFromImport(type.Name.Substring(0, dot), type.Name.Substring(dot + 1), type.Pos, type.QualifierPos);
            if (qualified == null) return KnType.Error;
            storedName = qualified;
            simpleName = type.Name.Substring(dot + 1);
        } else if (dot > 0) {
            // a name rebuilt from a resolved type is already stored-qualified: it must not require
            // an import in the instantiating package (which may be the declaring package itself)
            storedName = type.Name;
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
        return new TypeRef(type.Pos, type.Name, type.Args.Select(Substitute).ToList()) {
            IsSubstituted = type.IsSubstituted,
        };
    }

    /// <summary>
    /// The map a monomorphized copy is made with: type parameter name → the type it stands for.
    ///
    /// The replacement is rebuilt from the resolved type, not from what was written at the call
    /// site: the copy is checked in the package that declares the generic, where the caller's
    /// spelling ('Point', 'shapes.Point', 's.Point') means nothing. A stored name
    /// ('shapes.Point', 'List[shapes.Point]') means the same thing in every package.
    /// </summary>
    private Dictionary<string, TypeRef> BuildSubstitution(List<TypeParamDecl> typeParams, List<KnType> argTypes, SourcePos pos) {
        var map = new Dictionary<string, TypeRef>();
        for (int i = 0; i < typeParams.Count && i < argTypes.Count; i++) {
            map[typeParams[i].Name] = ToTypeRef(argTypes[i], pos);
        }
        return map;
    }

    /// <summary>The type reference a resolved type spells, in stored names.</summary>
    private TypeRef ToTypeRef(KnType type, SourcePos pos) {
        var spelled = Spell(type, pos);
        spelled.IsSubstituted = true;
        return spelled;
    }

    private TypeRef Spell(KnType type, SourcePos pos) {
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
            case TypeKind.Trait:
                if (type.TraitName != null && _result.Traits.TryGetValue(type.TraitName, out var trait)
                    && trait.Template != null && trait.TypeArguments.Count > 0) {
                    string templateName = Qualified(trait.Template.Name, trait.Template.File);
                    return new TypeRef(pos, templateName, trait.TypeArguments.Select(a => ToTypeRef(a, pos)).ToList());
                }
                return new TypeRef(pos, type.TraitName ?? type.Display, new List<TypeRef>());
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
        var bindings = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
        foreach (var kv in prebound) bindings[kv.Key] = new TypeBinding(kv.Value, false);
        for (int i = 0; i < patterns.Count; i++) {
            if (!MatchType(patterns[i], argTypes[i], typeParams, bindings)) return null;
        }
        // What the arguments did not pin down, the where clause may be able to say: a form that
        // answers '((("U" "int64")))' is telling the call what U is
        if (typeParamsList.Any(p => !bindings.ContainsKey(p.Name)) && where != null && _expander != null) {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var param in typeParamsList) {
                // A literal-bound parameter is still soft, but the Lisp clause speaks in
                // concrete type names - hand it the default the literal will settle to.
                if (bindings.TryGetValue(param.Name, out var already)) known[param.Name] = DefaultOf(already.Type).Display;
            }
            var claimed = _expander.ProbeBindings(where, known);
            if (claimed != null) {
                foreach (var kv in claimed) {
                    if (!typeParams.Contains(kv.Key) || bindings.ContainsKey(kv.Key)) continue;
                    var spelled = ResolveType(TypeShapes.ToTypeRef(Comptime.TypeSyntax.Parse(kv.Value), pos));
                    if (spelled.Kind != TypeKind.Error) bindings[kv.Key] = new TypeBinding(spelled, false);
                }
            }
        }
        var result = new List<KnType>();
        foreach (var param in typeParamsList) {
            if (!bindings.TryGetValue(param.Name, out var bound)) return null;   // nothing pinned it down
            result.Add(bound.Soft ? DefaultOf(bound.Type) : bound.Type);
        }
        return result;
    }

    /// <summary>
    /// One inferred type parameter. A literal binds <em>softly</em>: it prefers to adapt to a
    /// concrete type seen at another argument, and only falls back to its default (int64 /
    /// float64) if nothing concrete constrains it. That is what lets Add(1, 2.5) infer float64.
    /// </summary>
    private readonly record struct TypeBinding(KnType Type, bool Soft);

    private static bool BindType(string name, KnType candidate, bool soft,
                                 Dictionary<string, TypeBinding> bindings) {
        if (!bindings.TryGetValue(name, out var old)) {
            bindings[name] = new TypeBinding(candidate, soft);
            return true;
        }
        if (soft == old.Soft) {
            if (old.Type.SameAs(candidate)) return true;
            if (soft && old.Type.IsUntyped && candidate.IsUntyped) {
                var wider = old.Type.Kind == TypeKind.UntypedFloat || candidate.Kind == TypeKind.UntypedFloat
                    ? KnType.UntypedFloat : KnType.UntypedInt;
                bindings[name] = new TypeBinding(wider, true);
                return true;
            }
            return false;
        }
        // A concrete observation and a literal: the literal has to be convertible to the
        // concrete type, and the concrete type wins.
        var hard = soft ? old.Type : candidate;
        var literal = soft ? candidate : old.Type;
        if (!CanPinLiteral(literal, hard)) return false;
        bindings[name] = new TypeBinding(hard, false);
        return true;
    }

    private static bool CanPinLiteral(KnType literal, KnType target) => literal.Kind switch {
        TypeKind.UntypedInt => target.Kind is TypeKind.Int or TypeKind.Int32 or TypeKind.Float,
        TypeKind.UntypedFloat => target.Kind == TypeKind.Float,
        _ => literal.SameAs(target),
    };

    private static KnType DefaultOf(KnType type) => type.Kind switch {
        TypeKind.UntypedInt => KnType.Int,
        TypeKind.UntypedFloat => KnType.Float,
        _ => type,
    };

    /// <summary>
    /// Matches one written parameter type against the type of the argument passed for it, binding
    /// the type parameters it mentions. False means the match says two different things about one
    /// parameter, or the shapes do not line up, so there is no inference to be had.
    /// </summary>
    private bool MatchType(TypeRef pattern, KnType actual, HashSet<string> typeParams,
                           Dictionary<string, TypeBinding> bindings) {
        if (actual.Kind == TypeKind.Error) return true;     // already reported; do not cascade
        // nil is a value of every reference type, so it says nothing about which one this is:
        // 'Pick(nil, Node{v: 7})' is a Pick[Node], decided by the argument that does say
        if (actual.Kind == TypeKind.Nil) return true;
        // A literal stays untyped here: it binds softly so that another argument carrying a
        // concrete type can still decide the type parameter (Add(1, 2.5) -> float64).
        bool soft = actual.IsUntyped;
        var given = actual;

        if (pattern.Args.Count == 0 && !pattern.IsFunctionType && typeParams.Contains(pattern.Name)) {
            return BindType(pattern.Name, given, soft, bindings);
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
            var shape = TypeShapes.ToShape(given);
            if (shape.Head != pattern.Name || shape.Args.Count != pattern.Args.Count) return false;
            if (!_result.Classes.TryGetValue(given.ClassName, out var info) ||
                info.TypeArguments.Count != pattern.Args.Count) return false;
            for (int i = 0; i < pattern.Args.Count; i++) {
                if (!MatchType(pattern.Args[i], info.TypeArguments[i], typeParams, bindings)) return false;
            }
        }
        return true;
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

            // 'T: Shape' and 'T: Iterator[int64]' name a trait when one is declared with that
            // name; anything else stays a lisp predicate (T: numeric?), exactly as before
            if (bound.Contains('[')) {
                var instantiated = TraitBound(bound, declaredFile, usePos);
                if (instantiated == null) {
                    Error(usePos, $"unknown trait '{bound}'");
                    return false;
                }
                if (SatisfiesTrait(argTypes[i], instantiated)) continue;
                Error(usePos, $"type argument '{argTypes[i].Display}' for '{typeParams[i].Name}' does not implement trait '{instantiated.Name}'");
                return false;
            }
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
    private TraitInfo? TraitBound(string bound, string declaredFile, SourcePos usePos = default) {
        int bracket = bound.IndexOf('[');
        if (bracket > 0) {
            // 'T: Iterator[int64]' is a trait instance, the same one 'Iterator[int64]' names in a
            // type position. Resolve it in the package where the bound was written so cross-package
            // trait arguments work too.
            string savedFile = _currentFile;
            string savedPackage = _currentPackage;
            _currentFile = declaredFile;
            _currentPackage = PackageOf(declaredFile);
            try {
                var shape = Comptime.TypeSyntax.Parse(bound);
                var resolved = ResolveType(TypeShapes.ToTypeRef(shape, usePos));
                return resolved.Kind == TypeKind.Trait && resolved.TraitName != null
                    ? _result.Traits.GetValueOrDefault(resolved.TraitName) : null;
            } finally {
                _currentFile = savedFile;
                _currentPackage = savedPackage;
            }
        }
        int dot = bound.IndexOf('.');
        if (dot > 0) {
            // 'shapes.Shape': the qualifier is an import of the file the bound was written in
            var import = ImportBindingIn(declaredFile, bound.Substring(0, dot));
            if (import == null) return null;
            // the qualifier was written and it names this import: whether the name turns out to
            // be a trait or a lisp predicate ('T: ctype.numeric?'), the package was used
            import.Used = true;
            string qualified = (import.Target.Name ?? import.Target.DefaultName) + "." + bound.Substring(dot + 1);
            if (!_result.Traits.TryGetValue(qualified, out var imported)) return null;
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
    /// <c>(implements? T "Shape")</c> from a <c>where</c> clause: the question <c>T: Shape</c>
    /// asks, answered from the same impl table. Null when either name is not something the tables
    /// can place - an unqualified name in another package's file, a class that was never
    /// instantiated - so the declaration snapshot, which knows every name that was written, still
    /// gets its turn. No diagnostics: a question is not a complaint.
    /// </summary>
    private bool? ImplementsByName(string typeName, string traitName) {
        if (TraitNamed(traitName) is not { } trait) return null;
        if (TypeNamed(typeName) is not { } type) return null;
        return SatisfiesTrait(type, trait);
    }

    /// <summary>The stored name a name written in this file means: 'Iterator[int64]' is
    /// 'iter.Iterator[int64]' where the trait is declared, and a name that is already qualified
    /// ('pkg.Trait') is taken as it stands.</summary>
    private string? StoredNameFor(string name) {
        int bracket = name.IndexOf('[');
        string head = bracket < 0 ? name : name.Substring(0, bracket);
        string rest = bracket < 0 ? "" : name.Substring(bracket);
        if (head.IndexOf('.') > 0 || head.Length == 0) return null;
        return LocalRef(head) + rest;
    }

    private TraitInfo? TraitNamed(string name) {
        if (_result.Traits.TryGetValue(name, out var direct)) return direct;
        if (StoredNameFor(name) is { } stored && _result.Traits.TryGetValue(stored, out var qualified)) return qualified;
        return null;
    }

    private KnType? TypeNamed(string name) {
        if (name.Length == 0) return null;
        // only classes and traits can implement anything: 'int64', 'List[int64]' and the rest are
        // no better a question than the snapshot answers, which says false
        if (_result.Classes.ContainsKey(name)) return KnType.Class(name);
        if (StoredNameFor(name) is { } stored && _result.Classes.ContainsKey(stored)) return KnType.Class(stored);
        // a trait is a type too, and a value of it is known to implement it
        if (TraitNamed(name) is { } trait) return KnType.Trait(trait.Name);
        return null;
    }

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

            ApplyTraitImplTemplates(info, generic, argTypes, substitution, Qualified(generic.Name, generic.File));
        } finally {
            _typeSubstitution = saved;
            _currentFile = savedFile;
            _currentPackage = savedPackage;
        }
        return instanceName;
    }

    /// <summary>
    /// Applies trait impl templates such as <c>impl Iterator[U] for WhereIter[U]</c> to one
    /// monomorphized class. The impl's own type parameters line up positionally with the class's
    /// type arguments, so the class's substitution specializes the trait and every impl method.
    /// </summary>
    private void ApplyTraitImplTemplates(ClassInfo info, ClassDecl generic, List<KnType> argTypes,
                                         Dictionary<string, TypeRef> substitution, string declaredName) {
        if (!_traitImplTemplates.TryGetValue(declaredName, out var templates)) return;
        foreach (var impl in templates) {
            var map = new Dictionary<string, TypeRef>(substitution, StringComparer.Ordinal);
            for (int i = 0; i < impl.TypeParams.Count && i < generic.TypeParams.Count; i++) {
                map[impl.TypeParams[i].Name] = substitution[generic.TypeParams[i].Name];
            }
            var sp = new Specializer(map);
            var specialized = new ImplDecl(impl.Pos,
                impl.Trait == null ? null : sp.Sub(impl.Trait),
                impl.Receiver, impl.File);
            foreach (var method in impl.Methods) specialized.Methods.Add(sp.Func(method, method.Name));

            var trait = ImplTrait(specialized.Trait!);
            if (trait == null) continue;
            var before = new HashSet<FuncInfo>(info.Methods.Values);
            RegisterConcreteImpl(specialized, trait, info);
            foreach (var m in info.Methods.Values) {
                if (!before.Contains(m)) _pendingInstances.Enqueue(() => CheckFunctionBody(m));
            }
            CheckSupertraits(info);
        }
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

}
