using Knot.Diagnostics;

namespace Knot.Syntax;

/// <summary>
/// Deep-copies a parse tree. The driver clones the parsed files before comptime expansion, so
/// the pristine tree (what an editor wants: every line still exists) and the expanded tree
/// (what the compiler checks: dead branches are gone) can both be kept.
/// </summary>
public static class AstCloner {
    public static ParsedFile File(ParsedFile file) {
        var copy = new ParsedFile(file.Path, file.Source, Program(file.Program)) {
            PackageName = file.PackageName,
            PackageNamePos = file.PackageNamePos,
            Package = file.Package,
        };
        copy.Imports.AddRange(file.Imports);   // import declarations are immutable
        return copy;
    }

    public static ProgramNode Program(ProgramNode program) {
        var copy = new ProgramNode(program.Pos);
        foreach (var decl in program.Decls) copy.Decls.Add(Decl(decl));
        return copy;
    }

    public static Decl Decl(Decl decl) {
        var copy = DeclBody(decl);
        // The span has to survive the copy: the checker's symbol table hands DeclaredEnd to the
        // editor, which draws outline ranges and decides what is "inside" a declaration from it.
        copy.End = decl.End;
        return copy;
    }

    private static Decl DeclBody(Decl decl) {
        switch (decl) {
            case ClassDecl cls: {
                var copy = new ClassDecl(cls.Pos, cls.Name, cls.IsPublic, cls.File) {
                    NamePos = cls.NamePos,
                    TypeParams = cls.TypeParams.Select(TypeParam).ToList(),
                    Where = cls.Where,
                };
                foreach (var property in cls.Properties) copy.Properties.Add(Property(property));
                copy.Indexer = cls.Indexer == null ? null : Indexer(cls.Indexer);
                return copy;
            }
            case ExternFuncDecl ext:
                return new ExternFuncDecl(ext.Pos, ext.Name, ext.Params.Select(Param).ToList(),
                    ext.ReturnType == null ? null : Type(ext.ReturnType), ext.CName, ext.IsPublic, ext.File) {
                    NamePos = ext.NamePos,
                };
            case FuncDecl fn: {
                var copy = new FuncDecl(fn.Pos, fn.Name, fn.IsPublic, fn.File,
                    fn.Receiver == null ? null : Param(fn.Receiver),
                    fn.Params.Select(Param).ToList(),
                    fn.ReturnType == null ? null : Type(fn.ReturnType),
                    Block(fn.Body)) {
                    NamePos = fn.NamePos,
                    TypeParams = fn.TypeParams.Select(TypeParam).ToList(),
                    Where = fn.Where,
                    IsStatic = fn.IsStatic,
                };
                return copy;
            }
            case ValueDecl vd:
                return new ValueDecl(vd.Pos, vd.Name, vd.Type == null ? null : Type(vd.Type),
                    vd.Init == null ? null : Expr(vd.Init), vd.IsPublic, vd.IsConst, vd.File) {
                    NamePos = vd.NamePos,
                };
            case TopLevelComptime tc:
                return new TopLevelComptime((ComptimeExpr)Expr(tc.Form));
            case TraitDecl trait: {
                var copy = new TraitDecl(trait.Pos, trait.Name, trait.IsPublic, trait.File) {
                    NamePos = trait.NamePos,
                    TypeParams = trait.TypeParams.Select(TypeParam).ToList(),
                };
                foreach (var super in trait.Supertraits) copy.Supertraits.Add(Type(super));
                foreach (var method in trait.Methods) {
                    copy.Methods.Add(new TraitMethodDecl(method.Pos, method.Name,
                        method.Params.Select(Param).ToList(),
                        method.ReturnType == null ? null : Type(method.ReturnType),
                        method.Body == null ? null : Block(method.Body)) {
                        NamePos = method.NamePos,
                    });
                }
                return copy;
            }
            case ImplDecl impl: {
                // an inherent impl ('impl Point { … }') has no trait to clone
                var copy = new ImplDecl(impl.Pos, impl.Trait == null ? null : Type(impl.Trait),
                    Type(impl.Receiver), impl.File);
                foreach (var param in impl.TypeParams) copy.TypeParams.Add(TypeParam(param));
                foreach (var method in impl.Methods) {
                    copy.Methods.Add((FuncDecl)Decl(method));
                }
                return copy;
            }
            default:
                throw new InvalidOperationException($"AstCloner: unhandled declaration {decl.GetType().Name}");
        }
    }

    private static TypeParamDecl TypeParam(TypeParamDecl param) =>
        new TypeParamDecl(param.Pos, param.Name, param.Bound);

    private static PropertyDecl Property(PropertyDecl property) =>
        new PropertyDecl(property.Pos, property.Name, Type(property.Type), property.IsPublic) {
            NamePos = property.NamePos,
            HasGetter = property.HasGetter,
            HasSetter = property.HasSetter,
            Getter = property.Getter == null ? null : Block(property.Getter),
            Setter = property.Setter == null ? null : Block(property.Setter),
        };

    private static IndexerDecl Indexer(IndexerDecl indexer) {
        var copy = new IndexerDecl(indexer.Pos, Type(indexer.Type), indexer.IsPublic) {
            NamePos = indexer.NamePos,
            HasGetter = indexer.HasGetter,
            HasSetter = indexer.HasSetter,
            Getter = indexer.Getter == null ? null : Block(indexer.Getter),
            Setter = indexer.Setter == null ? null : Block(indexer.Setter),
        };
        foreach (var p in indexer.Params) copy.Params.Add(Param(p));
        return copy;
    }

    private static Param Param(Param param) =>
        new Param(param.Pos, param.Name, Type(param.Type)) { NamePos = param.NamePos };

    public static TypeRef Type(TypeRef type) {
        var copy = new TypeRef(type.Pos, type.Name, type.Args.Select(Type).ToList()) {
            QualifierPos = type.QualifierPos,
            // a function type's result is part of the type: dropping it here would turn
            // 'func(int64) int64' into 'func(int64)' for every declaration
            ReturnType = type.ReturnType == null ? null : Type(type.ReturnType),
        };
        copy.ArgNames.AddRange(type.ArgNames);
        copy.ArgNames.AddRange(type.ArgNames);
        return copy;
    }

    private static BlockStmt Block(BlockStmt block) =>
        new BlockStmt(block.Pos, block.Stmts.Select(Stmt).ToList());

    public static Stmt Stmt(Stmt stmt) {
        switch (stmt) {
            case BlockStmt b:
                return Block(b);
            case LocalVarDecl v:
                return new LocalVarDecl(v.Pos, v.Name, v.Type == null ? null : Type(v.Type),
                    v.Init == null ? null : Expr(v.Init), v.IsConst) { NamePos = v.NamePos };
            case MultiAssignStmt m: {
                var copy = new MultiAssignStmt(m.Pos, m.Names, m.IsDefine, Expr(m.Value));
                copy.NamePositions.AddRange(m.NamePositions);
                return copy;
            }
            case ShortDeclStmt sd:
                return new ShortDeclStmt(sd.Pos, sd.Name, Expr(sd.Init)) { NamePos = sd.NamePos };
            case AssignStmt a:
                return new AssignStmt(a.Pos, a.Op, Expr(a.Target), Expr(a.Value));
            case IncDecStmt id:
                return new IncDecStmt(id.Pos, Expr(id.Target), id.IsIncrement);
            case ExprStmt es:
                return new ExprStmt(es.Pos, Expr(es.Value));
            case IfStmt i:
                return new IfStmt(i.Pos, Expr(i.Cond), Block(i.Then), i.Else == null ? null : Stmt(i.Else));
            case ForStmt f:
                return new ForStmt(f.Pos,
                    f.Init == null ? null : Stmt(f.Init),
                    f.Cond == null ? null : Expr(f.Cond),
                    f.Post == null ? null : Stmt(f.Post),
                    Block(f.Body));
            case ForRangeStmt fr:
                return new ForRangeStmt(fr.Pos, fr.KeyName, fr.ValueName, Expr(fr.Subject), Block(fr.Body)) {
                    KeyPos = fr.KeyPos,
                    ValuePos = fr.ValuePos,
                };
            case DeferStmt d:
                return new DeferStmt(d.Pos, (CallExpr)Expr(d.Call));
            case ReturnStmt r:
                return new ReturnStmt(r.Pos, r.Values.Select(Expr).ToList());
            case BreakStmt br:
                return new BreakStmt(br.Pos);
            case ErrorStmt err:
                return new ErrorStmt(err.Pos);
            case ContinueStmt c:
                return new ContinueStmt(c.Pos);
            default:
                throw new InvalidOperationException($"AstCloner: unhandled statement {stmt.GetType().Name}");
        }
    }

    /// <summary>
    /// A copy of an expression. The span comes along with it: the checker records its answers
    /// against the copy, and an editor asks those copies "what ends at this dot" - a copy with no
    /// end would answer nothing ('"knot".ToUpper()' had no member completion for that reason).
    /// </summary>
    public static Expr Expr(Expr expr) {
        var copy = ExprCopy(expr);
        copy.End = expr.End;
        return copy;
    }

    private static Expr ExprCopy(Expr expr) {
        switch (expr) {
            case IntLit x: return new IntLit(x.Pos, x.Value);
            case FloatLit x: return new FloatLit(x.Pos, x.Value);
            case StringLit x: return new StringLit(x.Pos, x.Value);
            case RuneLit x: return new RuneLit(x.Pos, x.Value);
            case BoolLit x: return new BoolLit(x.Pos, x.Value);
            case NilLit x: return new NilLit(x.Pos);
            case IdentExpr x: return new IdentExpr(x.Pos, x.Name);
            case UnaryExpr u: return new UnaryExpr(u.Pos, u.Op, Expr(u.Operand));
            case BinaryExpr b: return new BinaryExpr(b.Pos, b.Op, Expr(b.Left), Expr(b.Right));
            case CallExpr c: {
                var copy = new CallExpr(c.Pos, Expr(c.Callee), c.Args.Select(Expr).ToList());
                copy.TypeArgs = c.TypeArgs.Select(Type).ToList();
                copy.IsConversion = c.IsConversion;
                return copy;
            }
            case SelectorExpr s:
                return new SelectorExpr(s.Pos, Expr(s.Target), s.Name, s.IsNullSafe) { NamePos = s.NamePos };
            case IsExpr isExpr:
                return new IsExpr(isExpr.Pos, Expr(isExpr.Target), Type(isExpr.Type)) { End = isExpr.End };
            case FuncLitExpr lit:
                return new FuncLitExpr(lit.Pos, lit.Params.Select(Param).ToList(),
                    lit.ReturnType == null ? null : Type(lit.ReturnType), Block(lit.Body)) { End = lit.End };
            case IndexExpr ix: {
                var copy = new IndexExpr(ix.Pos, Expr(ix.Target), Expr(ix.Indices[0]));
                for (int i = 1; i < ix.Indices.Count; i++) copy.Indices.Add(Expr(ix.Indices[i]));
                return copy;
            }
            case SliceExpr slice:
                return new SliceExpr(slice.Pos, Expr(slice.Target),
                    slice.From == null ? null : Expr(slice.From),
                    slice.To == null ? null : Expr(slice.To)) { End = slice.End };
            case ClassLitExpr cl:
                return new ClassLitExpr(cl.Pos, Type(cl.Type),
                    cl.Inits.Select(fi => new FieldInit(fi.Pos, fi.Name, Expr(fi.Value))).ToList());
            case ListLitExpr ll:
                return new ListLitExpr(ll.Pos, Type(ll.Type), ll.Items.Select(Expr).ToList());
            case MapLitExpr ml:
                return new MapLitExpr(ml.Pos, Type(ml.Type),
                    ml.Entries.Select(e => new MapEntry(e.Pos, Expr(e.Key), Expr(e.Value))).ToList());
            case TupleLitExpr tl:
                return new TupleLitExpr(tl.Pos, Type(tl.Type),
                    tl.Items.Select(fi => new FieldInit(fi.Pos, fi.Name, Expr(fi.Value))).ToList());
            case ComptimeExpr ce:
                return new ComptimeExpr(ce.Pos, ce.Source);
            case ErrorExpr err:
                return new ErrorExpr(err.Pos);
            default:
                throw new InvalidOperationException($"AstCloner: unhandled expression {expr.GetType().Name}");
        }
    }
}
