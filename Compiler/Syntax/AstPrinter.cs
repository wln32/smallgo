using System.Globalization;
using System.Text;
using Knot.Semantics;

namespace Knot.Syntax;

/// <summary>Renders an AST (and optionally the resolved type of every expression) as text.</summary>
public static class AstPrinter {
    public static string PrintFile(ParsedFile file, Dictionary<Node, SgType>? types = null) {
        var sb = new StringBuilder();
        foreach (var decl in file.Program.Decls) PrintDecl(sb, decl, types, 0);
        return sb.ToString();
    }

    private static string Indent(int depth) => new string(' ', depth * 2);

    private static string TypeParamText(List<TypeParamDecl> typeParams) =>
        typeParams.Count == 0
            ? ""
            : $"[{string.Join(", ", typeParams.Select(p => p.Bound == null ? p.Name : $"{p.Name}: {p.Bound}"))}]";

    private static string WhereText(ComptimeExpr? where) =>
        where == null ? "" : $" where{where.Source}";

    private static string TypeOf(Node node, Dictionary<Node, SgType>? types) =>
        types != null && types.TryGetValue(node, out var t) ? $" : {t.Display}" : "";

    private static void PrintDecl(StringBuilder sb, Decl decl, Dictionary<Node, SgType>? types, int depth) {
        string pad = Indent(depth);
        switch (decl) {
            case TopLevelComptime tc:
                sb.AppendLine($"{pad}comptime{tc.Form.Source}");
                break;

            case ClassDecl cls:
                sb.AppendLine($"{pad}{(cls.IsPublic ? "public " : "")}class {cls.Name}{TypeParamText(cls.TypeParams)}{WhereText(cls.Where)}");
                foreach (var property in cls.Properties) {
                    sb.AppendLine($"{Indent(depth + 1)}{(property.IsPublic ? "public " : "")}{property.Name} {property.Type}");
                    if (property.Getter != null) {
                        sb.AppendLine($"{Indent(depth + 2)}get");
                        PrintBlock(sb, property.Getter, types, depth + 3);
                    }
                    if (property.Setter != null) {
                        sb.AppendLine($"{Indent(depth + 2)}set");
                        PrintBlock(sb, property.Setter, types, depth + 3);
                    }
                }
                if (cls.Indexer != null) {
                    var indexer = cls.Indexer;
                    string parameters = string.Join(", ", indexer.Params.Select(p => $"{p.Name} {p.Type}"));
                    sb.AppendLine($"{Indent(depth + 1)}{(indexer.IsPublic ? "public " : "")}index({parameters}) {indexer.Type}");
                    if (indexer.Getter != null) {
                        sb.AppendLine($"{Indent(depth + 2)}get");
                        PrintBlock(sb, indexer.Getter, types, depth + 3);
                    }
                    if (indexer.Setter != null) {
                        sb.AppendLine($"{Indent(depth + 2)}set");
                        PrintBlock(sb, indexer.Setter, types, depth + 3);
                    }
                }
                break;

            case ExternFuncDecl ext: {
                string parameters = string.Join(", ", ext.Params.Select(p => $"{p.Name} {p.Type}"));
                string ret = ext.ReturnType == null ? "" : " " + ext.ReturnType;
                string alias = ext.CName == ext.Name ? "" : " as \"" + ext.CName + "\"";
                sb.AppendLine($"{pad}{(ext.IsPublic ? "public " : "")}extern func {ext.Name}({parameters}){ret}{alias}");
                break;
            }
            case FuncDecl fn: {
                string recv = fn.Receiver == null ? "" : $"({fn.Receiver.Name} {fn.Receiver.Type}) ";
                string parameters = string.Join(", ", fn.Params.Select(p => $"{p.Name} {p.Type}"));
                string ret = fn.ReturnType == null ? "" : " " + fn.ReturnType;
                sb.AppendLine($"{pad}{(fn.IsPublic ? "public " : "")}func {recv}{fn.Name}{TypeParamText(fn.TypeParams)}({parameters}){ret}{WhereText(fn.Where)}");
                PrintBlock(sb, fn.Body, types, depth + 1);
                break;
            }

            case TraitDecl trait: {
                string typeParams = trait.TypeParams.Count == 0
                    ? ""
                    : "[" + string.Join(", ", trait.TypeParams.Select(t => t.Name)) + "]";
                sb.AppendLine($"{pad}{(trait.IsPublic ? "public " : "")}trait {trait.Name}{typeParams}");
                foreach (var method in trait.Methods) {
                    string parameters = string.Join(", ", method.Params.Select(p => $"{p.Name} {p.Type}"));
                    string ret = method.ReturnType == null ? "" : " " + method.ReturnType;
                    sb.AppendLine($"{Indent(depth + 1)}func {method.Name}({parameters}){ret}");
                    if (method.Body != null) PrintBlock(sb, method.Body, types, depth + 2);
                }
                break;
            }

            case ImplDecl impl: {
                sb.AppendLine($"{pad}impl {impl.Trait} for {impl.Receiver}");
                foreach (var method in impl.Methods) {
                    PrintDecl(sb, method, types, depth + 1);
                }
                break;
            }

            case ValueDecl vd: {
                string kind = vd.IsConst ? "const" : "var";
                string type = vd.Type == null ? "" : " " + vd.Type;
                sb.AppendLine($"{pad}{(vd.IsPublic ? "public " : "")}{kind} {vd.Name}{type}");
                if (vd.Init != null) PrintExprLine(sb, "=", vd.Init, types, depth + 1);
                break;
            }
        }
    }

    private static void PrintBlock(StringBuilder sb, BlockStmt block, Dictionary<Node, SgType>? types, int depth) {
        sb.AppendLine($"{Indent(depth)}{{");
        foreach (var s in block.Stmts) PrintStmt(sb, s, types, depth + 1);
        sb.AppendLine($"{Indent(depth)}}}");
    }

    private static void PrintStmt(StringBuilder sb, Stmt stmt, Dictionary<Node, SgType>? types, int depth) {
        string pad = Indent(depth);
        switch (stmt) {
            case BlockStmt b:
                PrintBlock(sb, b, types, depth);
                break;
            case LocalVarDecl v:
                sb.AppendLine($"{pad}{(v.IsConst ? "const" : "var")} {v.Name}{(v.Type == null ? "" : " " + v.Type)}{TypeOf(v, types)}");
                if (v.Init != null) PrintExprLine(sb, "=", v.Init, types, depth + 1);
                break;
            case ShortDeclStmt sd:
                sb.AppendLine($"{pad}{sd.Name} := {ExprText(sd.Init, types)}");
                break;
            case AssignStmt a:
                sb.AppendLine($"{pad}{ExprText(a.Target, types)} {a.Op} {ExprText(a.Value, types)}{TypeOf(a, types)}");
                break;
            case IncDecStmt id:
                sb.AppendLine($"{pad}{ExprText(id.Target, types)}{(id.IsIncrement ? "++" : "--")}");
                break;
            case ExprStmt es:
                sb.AppendLine($"{pad}{ExprText(es.Value, types)}");
                break;
            case IfStmt i:
                sb.AppendLine($"{pad}if {ExprText(i.Cond, types)}");
                PrintBlock(sb, i.Then, types, depth + 1);
                if (i.Else != null) {
                    sb.AppendLine($"{pad}else");
                    if (i.Else is BlockStmt eb) PrintBlock(sb, eb, types, depth + 1);
                    else PrintStmt(sb, i.Else, types, depth + 1);
                }
                break;
            case ForStmt f:
                sb.AppendLine($"{pad}for{(f.Cond == null ? "" : " " + ExprText(f.Cond, types))}");
                PrintBlock(sb, f.Body, types, depth + 1);
                break;
            case ForRangeStmt fr: {
                string head = fr.KeyName == null
                    ? "for range "
                    : fr.ValueName == null
                        ? $"for {fr.KeyName} := range "
                        : $"for {fr.KeyName}, {fr.ValueName} := range ";
                sb.AppendLine($"{pad}{head}{ExprText(fr.Subject, types)}");
                PrintBlock(sb, fr.Body, types, depth + 1);
                break;
            }
            case DeferStmt d:
                sb.AppendLine($"{pad}defer {ExprText(d.Call, types)}");
                break;
            case ReturnStmt r:
                sb.AppendLine($"{pad}return{(r.Values.Count == 0 ? "" : " " + string.Join(", ", r.Values.Select(v => ExprText(v, types))))}");
                break;
            case BreakStmt:
                sb.AppendLine($"{pad}break");
                break;
            case ContinueStmt:
                sb.AppendLine($"{pad}continue");
                break;
            case ErrorStmt:
                sb.AppendLine($"{pad}<error>");
                break;
        }
    }

    private static void PrintExprLine(StringBuilder sb, string label, Expr expr, Dictionary<Node, SgType>? types, int depth) {
        sb.AppendLine($"{Indent(depth)}{label} {ExprText(expr, types)}");
    }

    public static string ExprText(Expr expr, Dictionary<Node, SgType>? types = null) {
        string text = Raw(expr, types);
        return types != null && types.TryGetValue(expr, out var t) ? $"{text} : {t.Display}" : text;
    }

    private static string Raw(Expr expr, Dictionary<Node, SgType>? types) {
        switch (expr) {
            case IntLit i: return i.Value.ToString(CultureInfo.InvariantCulture);
            case FloatLit f: return f.Value.ToString("R", CultureInfo.InvariantCulture);
            case StringLit s: return "\"" + s.Value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
            case BoolLit b: return b.Value ? "true" : "false";
            case NilLit: return "nil";
            case IdentExpr id: return id.Name;
            case UnaryExpr u: return $"({u.Op}{Raw(u.Operand, types)})";
            case BinaryExpr b: return $"({Raw(b.Left, types)} {b.Op} {Raw(b.Right, types)})";
            case CallExpr c: return $"{Raw(c.Callee, types)}({string.Join(", ", c.Args.Select(a => Raw(a, types)))})";
            case SelectorExpr s: return $"{Raw(s.Target, types)}{(s.IsNullSafe ? "?." : ".")}{s.Name}";
            case IsExpr isExpr: return $"{Raw(isExpr.Target, types)} is {isExpr.Type}";
            case FuncLitExpr lit:
                return $"func({string.Join(", ", lit.Params.Select(p => $"{p.Name} {p.Type}"))})" +
                       (lit.ReturnType != null ? $" {lit.ReturnType}" : "") + $" {{ {lit.Body.Stmts.Count} stmt(s) }}";
            case ClassLitExpr cl: {
                var parts = cl.Inits.Select(init => init.Name == null ? Raw(init.Value, types) : $"{init.Name}: {Raw(init.Value, types)}");
                return $"{cl.ClassName}{{{string.Join(", ", parts)}}}";
            }
            case IndexExpr idx:
                return $"{Raw(idx.Target, types)}[{string.Join(", ", idx.Indices.Select(index => Raw(index, types)))}]";
            case SliceExpr slice:
                return $"{Raw(slice.Target, types)}[{(slice.From == null ? "" : Raw(slice.From, types))}:" +
                       $"{(slice.To == null ? "" : Raw(slice.To, types))}]";
            case ListLitExpr listLit: return $"{listLit.Type}{{{string.Join(", ", listLit.Items.Select(i => Raw(i, types)))}}}";
            case MapLitExpr mapLit:
                return $"{mapLit.Type}{{{string.Join(", ", mapLit.Entries.Select(e => $"{Raw(e.Key, types)}: {Raw(e.Value, types)}"))}}}";
            case ComptimeExpr ce: return $"comptime{ce.Source}";
            case ErrorExpr: return "<error>";
            default: return "<?>";
        }
    }
}
