using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Semantics;

public sealed partial class Checker {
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
