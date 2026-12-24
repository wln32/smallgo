using SmallGo.Diagnostics;

namespace SmallGo.Syntax;

public abstract class Node {
    public SourcePos Pos { get; set; }

    protected Node(SourcePos pos) {
        Pos = pos;
    }
}

public sealed class ProgramNode : Node {
    public List<Decl> Decls { get; } = new();

    public ProgramNode(SourcePos pos) : base(pos) { }
}

public abstract class Decl : Node {
    protected Decl(SourcePos pos) : base(pos) { }
}

// ---------------------------------------------------------------- classes

public sealed class ClassDecl : Decl {
    public string Name { get; }
    public bool IsPublic { get; }
    public string File { get; }
    public List<FieldDecl> Fields { get; } = new();

    public ClassDecl(SourcePos pos, string name, bool isPublic, string file) : base(pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
    }
}

public sealed class FieldDecl : Node {
    public string Name { get; }
    public string TypeName { get; }
    public bool IsPublic { get; }

    public FieldDecl(SourcePos pos, string name, string typeName, bool isPublic) : base(pos) {
        Name = name;
        TypeName = typeName;
        IsPublic = isPublic;
    }
}

// ------------------------------------------------------------- functions

public sealed class Param : Node {
    public string Name { get; }
    public string TypeName { get; }

    public Param(SourcePos pos, string name, string typeName) : base(pos) {
        Name = name;
        TypeName = typeName;
    }
}

public sealed class FuncDecl : Decl {
    public string Name { get; }
    public bool IsPublic { get; }
    public string File { get; }

    /// <summary>Receiver of a method, or null for a plain function.</summary>
    public Param? Receiver { get; }

    public List<Param> Params { get; } = new();

    /// <summary>Declared return type name, or null for a void function.</summary>
    public string? ReturnType { get; }

    public BlockStmt Body { get; }

    public FuncDecl(SourcePos pos, string name, bool isPublic, string file, Param? receiver,
        List<Param> parameters, string? returnType, BlockStmt body) : base(pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Receiver = receiver;
        Params = parameters;
        ReturnType = returnType;
        Body = body;
    }
}

// ------------------------------------------------- top-level var / const

/// <summary>A top-level <c>comptime ( ... )</c> declaration: a compile-time side effect
/// (typically a <c>define</c> that extends the lisp environment for the whole program).</summary>
public sealed class TopLevelComptime : Decl {
    public ComptimeExpr Form { get; }

    public TopLevelComptime(ComptimeExpr form) : base(form.Pos) {
        Form = form;
    }
}

public sealed class ValueDecl : Decl {    public string Name { get; }
    public string? TypeName { get; }
    public Expr? Init { get; set; }
    public bool IsPublic { get; }
    public bool IsConst { get; }
    public string File { get; }

    public ValueDecl(SourcePos pos, string name, string? typeName, Expr? init, bool isPublic, bool isConst, string file)
        : base(pos) {
        Name = name;
        TypeName = typeName;
        Init = init;
        IsPublic = isPublic;
        IsConst = isConst;
        File = file;
    }
}

// ------------------------------------------------------------- statements

public abstract class Stmt : Node {
    protected Stmt(SourcePos pos) : base(pos) { }
}

public sealed class BlockStmt : Stmt {
    public List<Stmt> Stmts { get; set; } = new();

    public BlockStmt(SourcePos pos) : base(pos) { }

    public BlockStmt(SourcePos pos, List<Stmt> stmts) : base(pos) {
        Stmts = stmts;
    }
}

public sealed class LocalVarDecl : Stmt {
    public string Name { get; }
    public string? TypeName { get; }
    public Expr? Init { get; set; }
    public bool IsConst { get; }

    public LocalVarDecl(SourcePos pos, string name, string? typeName, Expr? init, bool isConst) : base(pos) {
        Name = name;
        TypeName = typeName;
        Init = init;
        IsConst = isConst;
    }
}

public sealed class ShortDeclStmt : Stmt {
    public string Name { get; }
    public Expr Init { get; set; }

    public ShortDeclStmt(SourcePos pos, string name, Expr init) : base(pos) {
        Name = name;
        Init = init;
    }
}

public sealed class AssignStmt : Stmt {
    /// <summary>One of "=", "+=", "-=", "*=", "/=".</summary>
    public string Op { get; }
    public Expr Target { get; set; }
    public Expr Value { get; set; }

    public AssignStmt(SourcePos pos, string op, Expr target, Expr value) : base(pos) {
        Op = op;
        Target = target;
        Value = value;
    }
}

public sealed class IncDecStmt : Stmt {
    public Expr Target { get; set; }
    public bool IsIncrement { get; }

    public IncDecStmt(SourcePos pos, Expr target, bool isIncrement) : base(pos) {
        Target = target;
        IsIncrement = isIncrement;
    }
}

public sealed class ExprStmt : Stmt {
    public Expr Value { get; set; }

    public ExprStmt(SourcePos pos, Expr value) : base(pos) {
        Value = value;
    }
}

public sealed class IfStmt : Stmt {
    public Expr Cond { get; set; }
    public BlockStmt Then { get; }
    /// <summary>A BlockStmt, an IfStmt (else-if), or null.</summary>
    public Stmt? Else { get; set; }

    public IfStmt(SourcePos pos, Expr cond, BlockStmt then, Stmt? @else) : base(pos) {
        Cond = cond;
        Then = then;
        Else = @else;
    }
}

public sealed class ForStmt : Stmt {
    public Stmt? Init { get; set; }
    public Expr? Cond { get; set; }
    public Stmt? Post { get; set; }
    public BlockStmt Body { get; }

    public ForStmt(SourcePos pos, Stmt? init, Expr? cond, Stmt? post, BlockStmt body) : base(pos) {
        Init = init;
        Cond = cond;
        Post = post;
        Body = body;
    }
}

public sealed class ReturnStmt : Stmt {
    public Expr? Value { get; set; }

    public ReturnStmt(SourcePos pos, Expr? value) : base(pos) {
        Value = value;
    }
}

public sealed class BreakStmt : Stmt {
    public BreakStmt(SourcePos pos) : base(pos) { }
}

public sealed class ContinueStmt : Stmt {
    public ContinueStmt(SourcePos pos) : base(pos) { }
}

// ------------------------------------------------------------ expressions

public abstract class Expr : Node {
    protected Expr(SourcePos pos) : base(pos) { }
}

public sealed class IntLit : Expr {
    public long Value { get; }

    public IntLit(SourcePos pos, long value) : base(pos) {
        Value = value;
    }
}

public sealed class FloatLit : Expr {
    public double Value { get; }

    public FloatLit(SourcePos pos, double value) : base(pos) {
        Value = value;
    }
}

public sealed class StringLit : Expr {
    public string Value { get; }

    public StringLit(SourcePos pos, string value) : base(pos) {
        Value = value;
    }
}

public sealed class BoolLit : Expr {
    public bool Value { get; }

    public BoolLit(SourcePos pos, bool value) : base(pos) {
        Value = value;
    }
}

public sealed class NilLit : Expr {
    public NilLit(SourcePos pos) : base(pos) { }
}

public sealed class IdentExpr : Expr {
    public string Name { get; }

    public IdentExpr(SourcePos pos, string name) : base(pos) {
        Name = name;
    }
}

public sealed class UnaryExpr : Expr {
    /// <summary>"-" or "!".</summary>
    public string Op { get; }
    public Expr Operand { get; set; }

    public UnaryExpr(SourcePos pos, string op, Expr operand) : base(pos) {
        Op = op;
        Operand = operand;
    }
}

public sealed class BinaryExpr : Expr {
    public string Op { get; }
    public Expr Left { get; set; }
    public Expr Right { get; set; }

    public BinaryExpr(SourcePos pos, string op, Expr left, Expr right) : base(pos) {
        Op = op;
        Left = left;
        Right = right;
    }
}

public sealed class CallExpr : Expr {
    public Expr Callee { get; set; }
    public List<Expr> Args { get; } = new();

    public CallExpr(SourcePos pos, Expr callee, List<Expr> args) : base(pos) {
        Callee = callee;
        Args = args;
    }
}

public sealed class SelectorExpr : Expr {
    public Expr Target { get; set; }
    public string Name { get; }

    public SelectorExpr(SourcePos pos, Expr target, string name) : base(pos) {
        Target = target;
        Name = name;
    }
}

public sealed class FieldInit : Node {
    /// <summary>Field name, or null for a positional initializer.</summary>
    public string? Name { get; }
    public Expr Value { get; set; }

    public FieldInit(SourcePos pos, string? name, Expr value) : base(pos) {
        Name = name;
        Value = value;
    }
}

public sealed class ClassLitExpr : Expr {
    public string ClassName { get; }
    public List<FieldInit> Inits { get; } = new();

    public ClassLitExpr(SourcePos pos, string className, List<FieldInit> inits) : base(pos) {
        ClassName = className;
        Inits = inits;
    }
}

/// <summary>A <c>comptime ( ... )</c> expression; <see cref="Source"/> holds the raw Lisp text.</summary>
public sealed class ComptimeExpr : Expr {
    public string Source { get; }

    public ComptimeExpr(SourcePos pos, string source) : base(pos) {
        Source = source;
    }
}

public sealed class ParsedFile {
    public string Path { get; }
    public string Source { get; }
    public ProgramNode Program { get; }

    public ParsedFile(string path, string source, ProgramNode program) {
        Path = path;
        Source = source;
        Program = program;
    }
}
