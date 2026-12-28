using Knot.Syntax;

namespace Knot.Semantics;

/// <summary>
/// Deep-copies a generic function/method body with its type parameters replaced by concrete
/// type references. Monomorphization needs real copies: every instance gets its own AST nodes
/// and therefore its own entry in <see cref="CheckResult.Types"/>, which is what lets the
/// interpreter coerce values using statically resolved types.
/// </summary>
internal sealed class Specializer {
    private readonly Dictionary<string, TypeRef> _map;

    public Specializer(Dictionary<string, TypeRef> map) {
        _map = map;
    }

    /// <summary>Replaces type parameters in a type reference (recursively).</summary>
    public TypeRef Sub(TypeRef type) {
        // A function type is not a type parameter itself, and 'func() T' has no parameters to
        // trigger the copy below - so it never takes the shortcut.
        if (type.Args.Count == 0 && !type.IsFunctionType) {
            return _map.TryGetValue(type.Name, out var replacement) ? replacement : type;
        }
        var copy = new TypeRef(type.Pos, type.Name, type.Args.Select(Sub).ToList()) {
            QualifierPos = type.QualifierPos,
            IsSubstituted = type.IsSubstituted,
        };
        copy.ArgNames.AddRange(type.ArgNames); // tuple element names are decoration, keep them
        // the result of a function type is part of the type: 'func(T) T' has to become
        // 'func(int64) int64', and forgetting it left the instance with a void result
        copy.ReturnType = type.ReturnType == null ? null : Sub(type.ReturnType);
        return copy;
    }

    public FuncDecl Func(FuncDecl decl, string newName) {
        var receiver = decl.Receiver == null
            ? null
            : new Param(decl.Receiver.Pos, decl.Receiver.Name, Sub(decl.Receiver.Type)) { NamePos = decl.Receiver.NamePos };
        var parameters = decl.Params
            .Select(p => new Param(p.Pos, p.Name, Sub(p.Type)) { NamePos = p.NamePos })
            .ToList();
        var returnType = decl.ReturnType == null ? null : Sub(decl.ReturnType);
        var copy = new FuncDecl(decl.Pos, newName, decl.IsPublic, decl.File, receiver, parameters, returnType, Block(decl.Body))
        {
            NamePos = decl.NamePos,
        };
        return copy;
    }

    public ClassDecl Class(ClassDecl decl, string newName) {
        var copy = new ClassDecl(decl.Pos, newName, decl.IsPublic, decl.File) { NamePos = decl.NamePos };
        foreach (var property in decl.Properties) {
            copy.Properties.Add(new PropertyDecl(property.Pos, property.Name, Sub(property.Type), property.IsPublic) {
                NamePos = property.NamePos,
                HasGetter = property.HasGetter,
                HasSetter = property.HasSetter,
                Getter = property.Getter == null ? null : Block(property.Getter),
                Setter = property.Setter == null ? null : Block(property.Setter),
            });
        }
        // the indexer (if any) is specialized like everything else
        if (decl.Indexer != null) {
            var indexer = decl.Indexer;
            var copy2 = new IndexerDecl(indexer.Pos, Sub(indexer.Type), indexer.IsPublic) {
                NamePos = indexer.NamePos,
                HasGetter = indexer.HasGetter,
                HasSetter = indexer.HasSetter,
                Getter = indexer.Getter == null ? null : Block(indexer.Getter),
                Setter = indexer.Setter == null ? null : Block(indexer.Setter),
            };
            foreach (var p in indexer.Params) {
                copy2.Params.Add(new Param(p.Pos, p.Name, Sub(p.Type)) { NamePos = p.NamePos });
            }
            copy.Indexer = copy2;
        }
        return copy;
    }

    /// <summary>
    /// A trait template with its type parameters replaced: <c>trait Iterator[T]</c> becomes the
    /// declarations of <c>Iterator[int64]</c>. The methods are copied too - a default body may
    /// mention a type parameter, and it has to be a real node of its own for the checker to give
    /// it types.
    /// </summary>
    public TraitDecl Trait(TraitDecl decl, string newName) {
        var copy = new TraitDecl(decl.Pos, newName, decl.IsPublic, decl.File) { NamePos = decl.NamePos };
        foreach (var method in decl.Methods) {
            var parameters = method.Params
                .Select(p => new Param(p.Pos, p.Name, Sub(p.Type)) { NamePos = p.NamePos })
                .ToList();
            var returnType = method.ReturnType == null ? null : Sub(method.ReturnType);
            copy.Methods.Add(new TraitMethodDecl(method.Pos, method.Name, parameters, returnType,
                method.Body == null ? null : Block(method.Body)) { NamePos = method.NamePos });
        }
        return copy;
    }

    private BlockStmt Block(BlockStmt block) =>
        new BlockStmt(block.Pos, block.Stmts.Select(StmtCopy).ToList());

    private Stmt StmtCopy(Stmt stmt) {
        switch (stmt) {
            case BlockStmt b: return Block(b);
            case LocalVarDecl v:
                return new LocalVarDecl(v.Pos, v.Name, v.Type == null ? null : Sub(v.Type),
                    v.Init == null ? null : ExprCopy(v.Init), v.IsConst) { NamePos = v.NamePos };
            case ShortDeclStmt sd:
                return new ShortDeclStmt(sd.Pos, sd.Name, ExprCopy(sd.Init)) { NamePos = sd.NamePos };
            case AssignStmt a:
                return new AssignStmt(a.Pos, a.Op, ExprCopy(a.Target), ExprCopy(a.Value));
            case IncDecStmt id:
                return new IncDecStmt(id.Pos, ExprCopy(id.Target), id.IsIncrement);
            case ExprStmt es:
                return new ExprStmt(es.Pos, ExprCopy(es.Value));
            case IfStmt i:
                return new IfStmt(i.Pos, ExprCopy(i.Cond), Block(i.Then), i.Else == null ? null : StmtCopy(i.Else));
            case ForStmt f:
                return new ForStmt(f.Pos,
                    f.Init == null ? null : StmtCopy(f.Init),
                    f.Cond == null ? null : ExprCopy(f.Cond),
                    f.Post == null ? null : StmtCopy(f.Post),
                    Block(f.Body));
            case DeferStmt d:
                return new DeferStmt(d.Pos, (CallExpr)ExprCopy(d.Call));
            case ReturnStmt r:
                return new ReturnStmt(r.Pos, r.Values.Select(ExprCopy).ToList());
            case MultiAssignStmt m: {
                var copy = new MultiAssignStmt(m.Pos, m.Names, m.IsDefine, ExprCopy(m.Value));
                copy.NamePositions.AddRange(m.NamePositions);
                return copy;
            }
            // The positions of the loop's own names have to survive the copy: the symbol table
            // keys a declaration by its position, so a copy that lost them would declare 'k' and
            // 'v' at the same place - and the second one would silently become the first.
            case ForRangeStmt fr:
                return new ForRangeStmt(fr.Pos, fr.KeyName, fr.ValueName, ExprCopy(fr.Subject), Block(fr.Body)) {
                    KeyPos = fr.KeyPos,
                    ValuePos = fr.ValuePos,
                };
            case BreakStmt br:
                return new BreakStmt(br.Pos);
            case ErrorStmt err:
                return new ErrorStmt(err.Pos);
            case ContinueStmt c:
                return new ContinueStmt(c.Pos);
            default:
                return stmt;
        }
    }

    /// <summary>
    /// A copy of an expression, span and all: the checker hangs its answers on the copy, and an
    /// editor asks those copies what ends at a dot (see <see cref="AstCloner.Expr"/>).
    /// </summary>
    private Expr ExprCopy(Expr expr) {
        var copy = ExprCopyCore(expr);
        copy.End = expr.End;
        return copy;
    }

    private Expr ExprCopyCore(Expr expr) {
        switch (expr) {
            case IntLit x: return new IntLit(x.Pos, x.Value);
            case FloatLit x: return new FloatLit(x.Pos, x.Value);
            case StringLit x: return new StringLit(x.Pos, x.Value);
            case RuneLit x: return new RuneLit(x.Pos, x.Value);
            case BoolLit x: return new BoolLit(x.Pos, x.Value);
            case NilLit x: return new NilLit(x.Pos);
            case IdentExpr x: return new IdentExpr(x.Pos, x.Name);
            case UnaryExpr u: return new UnaryExpr(u.Pos, u.Op, ExprCopy(u.Operand));
            case BinaryExpr b: return new BinaryExpr(b.Pos, b.Op, ExprCopy(b.Left), ExprCopy(b.Right));
            case CallExpr c: {
                // 'First[T](xs, 0)' inside a generic body: the parser leaves a bare name in
                // brackets as an index expression, because it cannot tell a type argument from a
                // variable. The substitution has to reach the type argument, so a bracket naming
                // one of this body's type parameters becomes a real type argument here - before
                // the name it holds is specialized away. (Without this, the second instantiation
                // reported "unknown type 'T'".)
                if (c.TypeArgs.Count == 0 && c.Callee is IndexExpr ix && ix.Indices.Count == 1 &&
                    ix.Target is IdentExpr or SelectorExpr &&
                    ix.Indices[0] is IdentExpr argName && _map.ContainsKey(argName.Name)) {
                    var generic = new CallExpr(c.Pos, ExprCopy(ix.Target), c.Args.Select(ExprCopy).ToList());
                    generic.TypeArgs.Add(Sub(new TypeRef(argName.Pos, argName.Name, new List<TypeRef>())));
                    return generic;
                }
                var copy = new CallExpr(c.Pos, ExprCopy(c.Callee), c.Args.Select(ExprCopy).ToList());
                copy.TypeArgs = c.TypeArgs.Select(Sub).ToList();
                copy.IsConversion = c.IsConversion;
                return copy;
            }
            case SelectorExpr s: return new SelectorExpr(s.Pos, ExprCopy(s.Target), s.Name, s.IsNullSafe);
            case IndexExpr ix: {
                var copy = new IndexExpr(ix.Pos, ExprCopy(ix.Target), ExprCopy(ix.Indices[0]));
                for (int i = 1; i < ix.Indices.Count; i++) copy.Indices.Add(ExprCopy(ix.Indices[i]));
                return copy;
            }
            case SliceExpr slice:
                return new SliceExpr(slice.Pos, ExprCopy(slice.Target),
                    slice.From == null ? null : ExprCopy(slice.From),
                    slice.To == null ? null : ExprCopy(slice.To));
            case ClassLitExpr cl:
                return new ClassLitExpr(cl.Pos, Sub(cl.Type),
                    cl.Inits.Select(fi => new FieldInit(fi.Pos, fi.Name, ExprCopy(fi.Value))).ToList());
            case ListLitExpr ll:
                return new ListLitExpr(ll.Pos, Sub(ll.Type), ll.Items.Select(ExprCopy).ToList());
            case MapLitExpr ml:
                return new MapLitExpr(ml.Pos, Sub(ml.Type),
                    ml.Entries.Select(e => new MapEntry(e.Pos, ExprCopy(e.Key), ExprCopy(e.Value))).ToList());
            case TupleLitExpr tl:
                return new TupleLitExpr(tl.Pos, Sub(tl.Type),
                    tl.Items.Select(fi => new FieldInit(fi.Pos, fi.Name, ExprCopy(fi.Value))).ToList());
            // A closure inside a generic body has to be a node of its own for every instance:
            // its parameters and result may name a type parameter, and two instances sharing one
            // node would make the second one read the first one's types. (Returning the original,
            // as the default case does, showed up as 'unknown type T' in the second instance.)
            case FuncLitExpr fl:
                return new FuncLitExpr(fl.Pos,
                    fl.Params.Select(p => new Param(p.Pos, p.Name, Sub(p.Type)) { NamePos = p.NamePos }).ToList(),
                    fl.ReturnType == null ? null : Sub(fl.ReturnType),
                    Block(fl.Body));
            case ComptimeExpr ce:
                return new ComptimeExpr(ce.Pos, ce.Source);
            case ErrorExpr err:
                return new ErrorExpr(err.Pos);
            default:
                return expr;
        }
    }
}
