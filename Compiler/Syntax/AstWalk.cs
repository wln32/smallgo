namespace Knot.Syntax;

/// <summary>
/// Traversal that does not care what a node means, only what is below it. Some questions are
/// purely syntactic - "can this loop body create a closure?" decides whether the loop needs a
/// fresh variable per iteration - and both the interpreter and the C backend ask them.
/// </summary>
public static class AstWalk {
    /// <summary>
    /// True when a function literal appears anywhere below <paramref name="stmt"/>. A loop whose
    /// body has no literal cannot hand its loop variable to anybody, so it can keep sharing one
    /// variable across iterations - which is what makes the fast path free.
    /// </summary>
    public static bool ContainsFuncLiteral(Stmt? stmt) {
        switch (stmt) {
            case null:
                return false;
            case BlockStmt block:
                foreach (var inner in block.Stmts) {
                    if (ContainsFuncLiteral(inner)) return true;
                }
                return false;
            case LocalVarDecl decl:
                return ContainsFuncLiteral(decl.Init);
            case MultiAssignStmt multi:
                return ContainsFuncLiteral(multi.Value);
            case ShortDeclStmt shortDecl:
                return ContainsFuncLiteral(shortDecl.Init);
            case AssignStmt assign:
                return ContainsFuncLiteral(assign.Target) || ContainsFuncLiteral(assign.Value);
            case IncDecStmt incDec:
                return ContainsFuncLiteral(incDec.Target);
            case ExprStmt exprStmt:
                return ContainsFuncLiteral(exprStmt.Value);
            case IfStmt ifStmt:
                return ContainsFuncLiteral(ifStmt.Cond) || ContainsFuncLiteral(ifStmt.Then) ||
                       ContainsFuncLiteral(ifStmt.Else);
            case ForStmt forStmt:
                return ContainsFuncLiteral(forStmt.Init) || ContainsFuncLiteral(forStmt.Cond) ||
                       ContainsFuncLiteral(forStmt.Post) || ContainsFuncLiteral(forStmt.Body);
            case ForRangeStmt range:
                return ContainsFuncLiteral(range.Subject) || ContainsFuncLiteral(range.Body);
            case DeferStmt defer:
                return ContainsFuncLiteral(defer.Call);
            case ReturnStmt ret:
                foreach (var value in ret.Values) {
                    if (ContainsFuncLiteral(value)) return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// True when a <c>defer</c> appears anywhere in this body. A function literal starts a function
    /// of its own, so a defer written inside one belongs to that literal and not to the body around
    /// it - which is why this never looks inside an expression.
    /// </summary>
    public static bool ContainsDefer(Stmt? stmt) {
        switch (stmt) {
            case null:
                return false;
            case BlockStmt block:
                foreach (var inner in block.Stmts) {
                    if (ContainsDefer(inner)) return true;
                }
                return false;
            case DeferStmt:
                return true;
            case IfStmt ifStmt:
                return ContainsDefer(ifStmt.Then) || ContainsDefer(ifStmt.Else);
            case ForStmt forStmt:
                return ContainsDefer(forStmt.Init) || ContainsDefer(forStmt.Post) || ContainsDefer(forStmt.Body);
            case ForRangeStmt range:
                return ContainsDefer(range.Body);
            default:
                return false;                        // no other statement holds a statement
        }
    }

    /// <summary>True when a function literal appears anywhere inside <paramref name="expr"/>.</summary>
    public static bool ContainsFuncLiteral(Expr? expr) {
        switch (expr) {
            case null:
                return false;
            case FuncLitExpr:
                return true;
            case UnaryExpr unary:
                return ContainsFuncLiteral(unary.Operand);
            case BinaryExpr binary:
                return ContainsFuncLiteral(binary.Left) || ContainsFuncLiteral(binary.Right);
            case CallExpr call:
                if (ContainsFuncLiteral(call.Callee)) return true;
                foreach (var arg in call.Args) {
                    if (ContainsFuncLiteral(arg)) return true;
                }
                return false;
            case SelectorExpr selector:
                return ContainsFuncLiteral(selector.Target);
            case IsExpr isExpr:
                return ContainsFuncLiteral(isExpr.Target);
            case ClassLitExpr classLit:
                foreach (var init in classLit.Inits) {
                    if (ContainsFuncLiteral(init.Value)) return true;
                }
                return false;
            case IndexExpr index:
                if (ContainsFuncLiteral(index.Target)) return true;
                foreach (var part in index.Indices) {
                    if (ContainsFuncLiteral(part)) return true;
                }
                return false;
            case SliceExpr slice:
                return ContainsFuncLiteral(slice.Target) ||
                       (slice.From != null && ContainsFuncLiteral(slice.From)) ||
                       (slice.To != null && ContainsFuncLiteral(slice.To));
            case ListLitExpr listLit:
                foreach (var item in listLit.Items) {
                    if (ContainsFuncLiteral(item)) return true;
                }
                return false;
            case MapLitExpr mapLit:
                foreach (var entry in mapLit.Entries) {
                    if (ContainsFuncLiteral(entry.Key) || ContainsFuncLiteral(entry.Value)) return true;
                }
                return false;
            case TupleLitExpr tupleLit:
                foreach (var item in tupleLit.Items) {
                    if (ContainsFuncLiteral(item.Value)) return true;
                }
                return false;
            default:
                return false;
        }
    }
}
