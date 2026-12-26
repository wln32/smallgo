using Knot.Diagnostics;

namespace Knot.Syntax;

/// <summary>
/// The source span of every node, indexed by where it starts. An editor wants to underline the
/// construct a diagnostic talks about — the whole <c>comptime (…)</c>, the whole <c>p.hidden</c> —
/// and a diagnostic only carries a position. Walking the pristine parse tree turns one into the
/// other: for a position, the tightest node that starts there is the thing to mark.
/// </summary>
public static class NodeSpans {
    /// <summary>One span: where the node starts and where it ends (exclusive).</summary>
    public readonly struct Span {
        public readonly SourcePos Start;
        public readonly SourcePos End;

        public Span(SourcePos start, SourcePos end) {
            Start = start;
            End = end;
        }

        public bool IsValid => End.Offset > Start.Offset;
    }

    /// <summary>Every file's spans: start offset → the tightest span starting there.</summary>
    public static Dictionary<string, Dictionary<int, Span>> Build(IEnumerable<ParsedFile> files) {
        var result = new Dictionary<string, Dictionary<int, Span>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) {
            var spans = new Dictionary<int, Span>();
            var walker = new Walker(spans, file.Source);
            walker.Program(file.Program);
            result[file.Path] = spans;
        }
        return result;
    }

    private sealed class Walker {
        private readonly Dictionary<int, Span> _spans;
        private readonly string _source;

        public Walker(Dictionary<int, Span> spans, string source) {
            _spans = spans;
            _source = source;
        }

        /// <summary>
        /// A declaration's body is not part of "the declaration" as far as an error message is
        /// concerned: a duplicate name or a missing return is about the header, so the span stops at
        /// the end of the line the declaration starts on.
        /// </summary>
        private void NoteDeclaration(Node node) {
            var end = node.End;
            if (end.Line > node.Pos.Line) {
                int offset = node.Pos.Offset;
                while (offset > 0 && offset <= _source.Length && _source[offset - 1] != '\n') offset--;
                int lineEnd = offset;
                while (lineEnd < _source.Length && _source[lineEnd] != '\n') lineEnd++;
                // the header line, minus the trailing whitespace
                while (lineEnd > node.Pos.Offset && char.IsWhiteSpace(_source[lineEnd - 1])) lineEnd--;
                if (lineEnd > node.Pos.Offset) {
                    Note(node.Pos, new SourcePos(node.Pos.File, node.Pos.Line, 1, lineEnd));
                    return;
                }
            }
            Note(node);
        }

        private void Note(Node? node, SourcePos? start = null) {
            if (node == null) return;
            Note(start ?? node.Pos, node.End);
        }

        private void Note(SourcePos start, SourcePos end) {
            if (end.Offset <= start.Offset) return;
            // the tightest node wins: an expression and the statement around it often share a
            // start, and the expression is what a message is about
            if (!_spans.TryGetValue(start.Offset, out var existing) || end.Offset < existing.End.Offset) {
                _spans[start.Offset] = new Span(start, end);
            }
        }

        /// <summary>
        /// A selector or an index is written as one thing ('b.secret', 'xs[0]') while its own
        /// position is the dot or the bracket — and that dot is where a diagnostic about the member
        /// is reported. So the span is recorded under the dot, reaching back to the receiver.
        /// </summary>
        private void NoteFromReceiver(Node node, Expr? receiver) {
            if (node.End.Offset <= node.Pos.Offset) return;
            var start = receiver != null && receiver.Pos.Offset < node.Pos.Offset ? receiver.Pos : node.Pos;
            _spans[node.Pos.Offset] = new Span(start, node.End);
        }

        public void Program(ProgramNode program) {
            Note(program);
            foreach (var decl in program.Decls) Decl(decl);
        }

        private void Decl(Decl decl) {
            NoteDeclaration(decl);
            switch (decl) {
                case ClassDecl cls:
                    foreach (var property in cls.Properties) {
                        NoteDeclaration(property);
                        Block(property.Getter);
                        Block(property.Setter);
                    }
                    if (cls.Indexer != null) {
                        NoteDeclaration(cls.Indexer);
                        Block(cls.Indexer.Getter);
                        Block(cls.Indexer.Setter);
                    }
                    break;
                case TraitDecl trait:
                    foreach (var method in trait.Methods) {
                        NoteDeclaration(method);
                        Block(method.Body);
                    }
                    break;
                case ImplDecl impl:
                    foreach (var method in impl.Methods) Decl(method);
                    break;
                case ExternFuncDecl:
                    break;                      // a declaration with no body: nothing below it
                case FuncDecl fn:
                    Block(fn.Body);
                    break;
                case ValueDecl vd:
                    Expr(vd.Init);
                    break;
                case TopLevelComptime tc:
                    Expr(tc.Form);
                    break;
            }
        }

        private void Block(BlockStmt? block) {
            if (block == null) return;
            Note(block);
            foreach (var stmt in block.Stmts) Stmt(stmt);
        }

        private void Stmt(Stmt? stmt) {
            if (stmt == null) return;
            Note(stmt);
            switch (stmt) {
                case BlockStmt b:
                    Block(b);
                    break;
                case LocalVarDecl v:
                    Expr(v.Init);
                    break;
                case MultiAssignStmt m:
                    Expr(m.Value);
                    break;
                case ShortDeclStmt sd:
                    Expr(sd.Init);
                    break;
                case AssignStmt a:
                    Expr(a.Target);
                    Expr(a.Value);
                    break;
                case IncDecStmt id:
                    Expr(id.Target);
                    break;
                case ExprStmt es:
                    Expr(es.Value);
                    break;
                case IfStmt i:
                    Expr(i.Cond);
                    Block(i.Then);
                    Stmt(i.Else);
                    break;
                case ForStmt f:
                    Stmt(f.Init);
                    Expr(f.Cond);
                    Stmt(f.Post);
                    Block(f.Body);
                    break;
                case ForRangeStmt fr:
                    Expr(fr.Subject);
                    Block(fr.Body);
                    break;
                case DeferStmt d:
                    Expr(d.Call);
                    break;
                case ReturnStmt r:
                    foreach (var value in r.Values) Expr(value);
                    break;
            }
        }

        private void Expr(Expr? expr) {
            if (expr == null) return;
            switch (expr) {
                case SelectorExpr s:
                    NoteFromReceiver(s, s.Target);
                    break;
                case IndexExpr ix:
                    NoteFromReceiver(ix, ix.Target);
                    break;
                case SliceExpr slice:
                    NoteFromReceiver(slice, slice.Target);
                    break;
                case IsExpr isExpr:
                    NoteFromReceiver(isExpr, isExpr.Target);
                    break;
                default:
                    Note(expr);
                    break;
            }
            switch (expr) {
                case UnaryExpr u:
                    Expr(u.Operand);
                    break;
                case BinaryExpr b:
                    Expr(b.Left);
                    Expr(b.Right);
                    break;
                case CallExpr c:
                    Expr(c.Callee);
                    foreach (var arg in c.Args) Expr(arg);
                    break;
                case SelectorExpr s:
                    Expr(s.Target);
                    break;
                case ClassLitExpr cl:
                    foreach (var init in cl.Inits) {
                        // an initializer has no end position of its own: 'secret: 2' runs to the
                        // end of its value
                        Note(init.Pos, init.Value.End.Offset > init.Pos.Offset ? init.Value.End : init.Pos);
                        Expr(init.Value);
                    }
                    break;
                case IndexExpr ix:
                    Expr(ix.Target);
                    foreach (var index in ix.Indices) Expr(index);
                    break;
                case SliceExpr slice:
                    Expr(slice.Target);
                    Expr(slice.From);
                    Expr(slice.To);
                    break;
                case IsExpr isExpr:
                    Expr(isExpr.Target);
                    break;
                case FuncLitExpr lit:
                    Block(lit.Body);
                    break;
                case ListLitExpr ll:
                    foreach (var item in ll.Items) Expr(item);
                    break;
                case MapLitExpr ml:
                    foreach (var entry in ml.Entries) {
                        Note(entry);
                        Expr(entry.Key);
                        Expr(entry.Value);
                    }
                    break;
                case TupleLitExpr tl:
                    foreach (var item in tl.Items) {
                        Note(item.Pos, item.Value.End.Offset > item.Pos.Offset ? item.Value.End : item.Pos);
                        Expr(item.Value);
                    }
                    break;
            }
        }
    }
}
