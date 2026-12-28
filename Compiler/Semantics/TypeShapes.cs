using Knot.Comptime;
using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

/// <summary>
/// Conversions between the three representations of a type: <see cref="KnType"/> (resolved),
/// <see cref="TypeSyntax"/> (a name as data, shared with comptime lisp) and <see cref="TypeRef"/>
/// (a written type in the AST). Keeping all three in one place means a type is parsed and spelled
/// through one path instead of a handful of look-alike helpers scattered over the checker.
/// </summary>
internal static class TypeShapes {
    /// <summary>A resolved type as a shape, without going through its printed name.</summary>
    public static TypeSyntax ToShape(KnType type) {
        switch (type.Kind) {
            case TypeKind.Int: return new TypeSyntax("int64", Array.Empty<TypeSyntax>());
            case TypeKind.Int32: return new TypeSyntax("int32", Array.Empty<TypeSyntax>());
            case TypeKind.Float: return new TypeSyntax("float64", Array.Empty<TypeSyntax>());
            case TypeKind.Bool: return new TypeSyntax("bool", Array.Empty<TypeSyntax>());
            case TypeKind.String: return new TypeSyntax("string", Array.Empty<TypeSyntax>());
            case TypeKind.Void: return new TypeSyntax("void", Array.Empty<TypeSyntax>());
            case TypeKind.Nil: return new TypeSyntax("nil", Array.Empty<TypeSyntax>());
            case TypeKind.Class:
            case TypeKind.Trait:
                // A class or trait name may itself carry type arguments ('Box[int64]'); that is
                // the one place where parsing a stored spelling is still necessary.
                return TypeSyntax.Parse(type.ClassName ?? "");
            case TypeKind.List:
                return new TypeSyntax("List", new[] { ToShape(type.ElemType!) });
            case TypeKind.Map:
                return new TypeSyntax("Map", new[] { ToShape(type.KeyType!), ToShape(type.ElemType!) });
            case TypeKind.Nullable:
                return new TypeSyntax("Nullable", new[] { ToShape(type.ElemType!) });
            case TypeKind.Tuple:
                return new TypeSyntax("Tuple", type.Elements!.Select(ToShape).ToList());
            case TypeKind.Function: {
                var args = (type.FunctionParams ?? Array.Empty<KnType>()).Select(ToShape).ToList();
                if (type.FunctionReturn != null && type.FunctionReturn.Kind != TypeKind.Void) {
                    args.Add(ToShape(type.FunctionReturn));
                }
                return new TypeSyntax("func", args);
            }
            default:
                return new TypeSyntax(type.Display, Array.Empty<TypeSyntax>());
        }
    }

    /// <summary>A shape as the TypeRef the checker resolves; the last 'func' argument is the result.</summary>
    public static TypeRef ToTypeRef(TypeSyntax shape, SourcePos pos) {
        if (shape.Head == "func") {
            var parameters = shape.Args.Count > 0
                ? shape.Args.Take(shape.Args.Count - 1).Select(a => ToTypeRef(a, pos)).ToList()
                : new List<TypeRef>();
            var result = shape.Args.Count > 0 ? ToTypeRef(shape.Args[^1], pos) : null;
            return TypeRef.Function(pos, parameters, result);
        }
        return new TypeRef(pos, shape.Head, shape.Args.Select(a => ToTypeRef(a, pos)).ToList());
    }
}
