using Knot.Diagnostics;

namespace Knot.Syntax;

public abstract class Node {
    /// <summary>Start of the node.</summary>
    public SourcePos Pos { get; set; }

    /// <summary>
    /// End of the node (exclusive): the position of the token right after it. Editors need spans
    /// to answer "what is at the cursor" and to draw folding ranges; the parser fills this in for
    /// expressions, blocks, classes and functions. Nodes without one keep <c>Pos</c>.
    /// </summary>
    public SourcePos End { get; set; }

    protected Node(SourcePos pos) {
        Pos = pos;
        End = pos;
    }
}

public sealed class ProgramNode : Node {
    public List<Decl> Decls { get; } = new();

    public ProgramNode(SourcePos pos) : base(pos) { }
}

public abstract class Decl : Node {
    protected Decl(SourcePos pos) : base(pos) { }
}

/// <summary>A type reference as written in source: <c>int64</c>, <c>Point</c>, <c>List[int64]</c>,
/// <c>Map[string, List[int]]</c>. Resolved to an <c>KnType</c> by the checker.</summary>
public sealed class TypeRef : Node {
    public string Name { get; }
    public List<TypeRef> Args { get; }

    /// <summary>
    /// Element names of a tuple type: <c>Tuple[sum int64, rest int64]</c> / <c>(sum int64, rest int64)</c>.
    /// Parallel to <see cref="Args"/>; null entries mean "unnamed". Decoration only.
    /// </summary>
    public List<string?> ArgNames { get; } = new();

    /// <summary>
    /// For a qualified type (<c>shapes.Point</c>): where the package name was written. <c>Pos</c>
    /// points at the type name itself, so both places are known to the editor.
    /// </summary>
    public SourcePos QualifierPos { get; set; }

    /// <summary>
    /// The return type of a function type (<c>func(int64) string</c>): null for a void one and for
    /// every type that is not a function type. The parameters live in <see cref="Node"/>'s Args.
    /// </summary>
    public TypeRef? ReturnType { get; set; }

    /// <summary>
    /// True for a type reference the checker built itself when it monomorphized a generic: it
    /// names a type that was already resolved - and already checked for visibility - where the
    /// instantiation was requested. Reading it again in the package that declares the generic must
    /// not re-report it as a private name of that package.
    /// </summary>
    public bool IsSubstituted { get; set; }

    public TypeRef(SourcePos pos, string name, List<TypeRef> args, List<string?>? argNames = null) : base(pos) {
        Name = name;
        Args = args;
        if (argNames != null) ArgNames = argNames;
    }

    /// <summary>A function type: <c>func(int64) string</c> (the name is the keyword 'func').</summary>
    public static TypeRef Function(SourcePos pos, List<TypeRef> parameters, TypeRef? returnType) =>
        new TypeRef(pos, "func", parameters) { ReturnType = returnType };

    public bool IsFunctionType => Name == "func" && QualifierPos.File == null;

    public override string ToString() =>
        Name == "func" && QualifierPos.File == null
            ? $"func({string.Join(", ", Args)}){(ReturnType != null ? " " + ReturnType : "")}"
            : Args.Count == 0
                ? Name
                : $"{Name}[{string.Join(", ", Args.Select((a, i) =>
                    ArgNames.Count > i && ArgNames[i] != null ? $"{ArgNames[i]} {a}" : a.ToString()))}]";
}

// ---------------------------------------------------------------- classes

/// <summary>
/// A type parameter: <c>T</c> in <c>class Box[T]</c>. <see cref="Bound"/> is the optional inline
/// constraint <c>T: numeric?</c> — the name of a lisp procedure that is called with the concrete
/// type argument and must return <c>#t</c>.
/// </summary>
public sealed class TypeParamDecl : Node {
    public string Name { get; }
    public string? Bound { get; }

    public TypeParamDecl(SourcePos pos, string name, string? bound = null) : base(pos) {
        Name = name;
        Bound = bound;
    }
}

public sealed class ClassDecl : Decl {
    public string Name { get; set; }

    /// <summary>Position of the class name itself (set by the parser; used by the symbol table).</summary>
    public SourcePos NamePos { get; set; }

    public bool IsPublic { get; }
    public string File { get; }
    public List<PropertyDecl> Properties { get; } = new();

    /// <summary>The class's indexer (<c>g[i]</c>), at most one.</summary>
    public IndexerDecl? Indexer { get; set; }

    public List<TypeParamDecl> TypeParams { get; set; } = new();

    /// <summary>Optional <c>where (...)</c> condition: one lisp form, ANDed with the inline bounds.</summary>
    public ComptimeExpr? Where { get; set; }

    public ClassDecl(SourcePos pos, string name, bool isPublic, string file) : base(pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
    }

    public bool IsGeneric => TypeParams.Count > 0;
}

/// <summary>
/// A member that holds or computes a value — Knot has no fields: every member with storage is a
/// property with a compiler-owned backing value.
///
/// <code>
/// public x int64                      // auto: { get; set; }
/// public x int64 { get; }             // auto, read-only
/// public x int64 { get { … } }        // computed, read-only
/// public x int64 { get { … } set { … } }   // computed
/// </code>
/// </summary>
public sealed class PropertyDecl : Node {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public TypeRef Type { get; }
    public bool IsPublic { get; }

    /// <summary>True when a <c>get</c> accessor was written (bare declarations get both).</summary>
    public bool HasGetter { get; set; }

    /// <summary>True when a <c>set</c> accessor was written.</summary>
    public bool HasSetter { get; set; }

    /// <summary>Body of <c>get</c>; null for <c>get;</c> (compiler-generated access).</summary>
    public BlockStmt? Getter { get; set; }

    /// <summary>Body of <c>set</c>; null for <c>set;</c>.</summary>
    public BlockStmt? Setter { get; set; }

    public PropertyDecl(SourcePos pos, string name, TypeRef type, bool isPublic) : base(pos) {
        Name = name;
        Type = type;
        IsPublic = isPublic;
    }

    /// <summary>An auto-property keeps its value in a backing slot; a computed one has no storage.</summary>
    public bool IsAuto => (HasGetter && Getter == null) || (HasSetter && Setter == null);
}

/// <summary>
/// An indexer: what <c>g[i]</c> means for one class. Declared inside the class body as
/// <c>public index(i int64) int64 { get { … } set { … } }</c>; a class has at most one (Knot has no
/// overloading, so <c>x[i]</c> would not know which one to call).
/// </summary>
public sealed class IndexerDecl : Node {
    /// <summary>Type of the value that is read and written (<c>g[i]</c>).</summary>
    public TypeRef Type { get; }

    /// <summary>The index parameters: one for <c>g[i]</c>, several for <c>g[row, col]</c>.</summary>
    public List<Param> Params { get; } = new();

    public bool IsPublic { get; }
    public SourcePos NamePos { get; set; }

    public bool HasGetter { get; set; }
    public bool HasSetter { get; set; }
    public BlockStmt? Getter { get; set; }
    public BlockStmt? Setter { get; set; }

    public IndexerDecl(SourcePos pos, TypeRef type, bool isPublic) : base(pos) {
        Type = type;
        IsPublic = isPublic;
    }
}

// ------------------------------------------------------------- functions

public sealed class Param : Node {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public TypeRef Type { get; }

    /// <summary>
    /// Which slot of the frame this parameter is. Filled by the checker, while it binds the
    /// parameters of the function this belongs to - the parser leaves it at -1, and the
    /// interpreter reads it afterwards. One slot per variable, so reading a local is an array
    /// index instead of a name lookup.
    /// </summary>
    public int Slot { get; set; } = -1;

    public Param(SourcePos pos, string name, TypeRef type) : base(pos) {
        Name = name;
        Type = type;
    }
}

public sealed class FuncDecl : Decl {
    public string Name { get; set; }
    public SourcePos NamePos { get; set; }
    public bool IsPublic { get; }
    public string File { get; }

    /// <summary>Receiver of a method, or null for a plain function.</summary>
    public Param? Receiver { get; }

    public List<Param> Params { get; } = new();

    /// <summary>Declared return type, or null for a void function.</summary>
    public TypeRef? ReturnType { get; }

    public BlockStmt Body { get; }

    public List<TypeParamDecl> TypeParams { get; set; } = new();

    /// <summary>Optional <c>where (...)</c> condition: one lisp form, ANDed with the inline bounds.</summary>
    public ComptimeExpr? Where { get; set; }

    /// <summary>
    /// <c>static func new(...) Point</c> in an <c>impl Point</c> block: an associated function. It has
    /// no receiver and is called through the class name (<c>Point.new(...)</c>) - a constructor is
    /// simply a static function that happens to be called <c>new</c>.
    /// </summary>
    public bool IsStatic { get; set; }

    public FuncDecl(SourcePos pos, string name, bool isPublic, string file, Param? receiver,
        List<Param> parameters, TypeRef? returnType, BlockStmt body) : base(pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
        Receiver = receiver;
        Params = parameters;
        ReturnType = returnType;
        Body = body;
    }

    public bool IsGeneric => TypeParams.Count > 0;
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

/// <summary>
/// <c>extern func sqrt(x float64) float64</c>: a function C provides. The declaration names the C
/// symbol to call (<see cref="CName"/> - the Knot name, or what <c>as "..."</c> says) and how to
/// call it. int64, float64, bool, string and void are the types that cross the boundary.
/// </summary>
public sealed class ExternFuncDecl : Decl {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public List<Param> Params { get; }
    public TypeRef? ReturnType { get; }
    public string CName { get; }
    public bool IsPublic { get; }
    public string File { get; }

    public ExternFuncDecl(SourcePos pos, string name, List<Param> parameters, TypeRef? returnType,
        string cName, bool isPublic, string file) : base(pos) {
        Name = name;
        Params = parameters;
        ReturnType = returnType;
        CName = cName;
        IsPublic = isPublic;
        File = file;
    }
}

public sealed class ValueDecl : Decl {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public TypeRef? Type { get; }
    public Expr? Init { get; set; }
    public bool IsPublic { get; }
    public bool IsConst { get; }
    public string File { get; }

    public ValueDecl(SourcePos pos, string name, TypeRef? type, Expr? init, bool isPublic, bool isConst, string file)
        : base(pos) {
        Name = name;
        Type = type;
        Init = init;
        IsPublic = isPublic;
        IsConst = isConst;
        File = file;
    }
}

// ------------------------------------------------------------------ traits

/// <summary>
/// A trait: a set of method signatures a class can promise to provide. A method with a body is a
/// default: it is used by every implementing class that does not override it.
/// </summary>
public sealed class TraitDecl : Decl {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public bool IsPublic { get; }
    public string File { get; }
    public List<TraitMethodDecl> Methods { get; } = new();

    /// <summary>
    /// Type parameters: <c>trait Iterator[T]</c>. A trait with any is a *template* - it is not a
    /// type anybody can name, only an instantiation of it (<c>Iterator[int64]</c>) is, which is
    /// exactly how a generic class works.
    /// </summary>
    public List<TypeParamDecl> TypeParams { get; set; } = new();

    public TraitDecl(SourcePos pos, string name, bool isPublic, string file) : base(pos) {
        Name = name;
        IsPublic = isPublic;
        File = file;
    }

    public bool IsGeneric => TypeParams.Count > 0;
}

/// <summary>One method of a trait: <c>func area() float64</c> (required) or with a body (default).</summary>
public sealed class TraitMethodDecl : Node {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public List<Param> Params { get; }
    public TypeRef? ReturnType { get; }
    public BlockStmt? Body { get; }

    public TraitMethodDecl(SourcePos pos, string name, List<Param> parameters, TypeRef? returnType, BlockStmt? body) : base(pos) {
        Name = name;
        Params = parameters;
        ReturnType = returnType;
        Body = body;
    }
}

/// <summary>
/// <c>impl Shape for Circle { func area() float64 { … } }</c>: the methods a class provides for a
/// trait. Only classes can implement traits, and a class implements a trait once.
///
/// <c>impl Circle { … }</c> (<see cref="Trait"/> is null) is the inherent form: it adds methods and
/// static functions (constructors, factories) to the class without promising a trait.
/// </summary>
public sealed class ImplDecl : Decl {
    public TypeRef? Trait { get; }
    public TypeRef Receiver { get; }
    public string File { get; }
    public List<FuncDecl> Methods { get; } = new();

    public ImplDecl(SourcePos pos, TypeRef? trait, TypeRef receiver, string file) : base(pos) {
        Trait = trait;
        Receiver = receiver;
        File = file;
    }

    public bool IsInherent => Trait == null;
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
    public SourcePos NamePos { get; set; }
    public TypeRef? Type { get; }
    public Expr? Init { get; set; }
    public bool IsConst { get; }

    /// <summary>
    /// The frame slot this declaration owns. Filled by the checker when it declares the variable,
    /// which is the only place that knows; the interpreter writes the value there. -1 until then.
    /// </summary>
    public int Slot { get; set; } = -1;

    public LocalVarDecl(SourcePos pos, string name, TypeRef? type, Expr? init, bool isConst) : base(pos) {
        Name = name;
        Type = type;
        Init = init;
        IsConst = isConst;
    }
}

/// <summary>
/// Tuple deconstruction: <c>q, r := f()</c> (<see cref="IsDefine"/>) or <c>q, r = f()</c>.
/// A name of <c>_</c> discards that element.
/// </summary>
public sealed class MultiAssignStmt : Stmt {
    public List<string> Names { get; }
    public List<SourcePos> NamePositions { get; } = new();
    public bool IsDefine { get; }
    public Expr Value { get; set; }

    /// <summary>
    /// One frame slot per name, in order; -1 where the name is not a frame slot. Filled by the
    /// checker when the statement declares its names ('q, r := f()'), and read by the interpreter.
    /// </summary>
    public List<int> Slots { get; } = new();

    /// <summary>How many frames out each slot is, parallel to <see cref="Slots"/>.</summary>
    public List<int> SlotHops { get; } = new();

    public MultiAssignStmt(SourcePos pos, List<string> names, bool isDefine, Expr value) : base(pos) {
        Names = names;
        IsDefine = isDefine;
        Value = value;
    }
}

public sealed class ShortDeclStmt : Stmt {
    public string Name { get; }
    public SourcePos NamePos { get; set; }
    public Expr Init { get; set; }

    /// <summary>
    /// The frame slot this declaration owns. Filled by the checker when it declares the variable;
    /// -1 until then.
    /// </summary>
    public int Slot { get; set; } = -1;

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

/// <summary>
/// <c>for i, v := range xs { }</c> over a <c>List[T]</c> (index, element) or a <c>Map[K, V]</c>
/// (key, value, in sorted key order). <see cref="KeyName"/> is null for <c>for range xs { }</c>;
/// <see cref="ValueName"/> is null for the one-variable form. A name of <c>_</c> discards it.
/// </summary>
public sealed class ForRangeStmt : Stmt {
    public string? KeyName { get; }
    public string? ValueName { get; }
    public SourcePos KeyPos { get; set; }
    public SourcePos ValuePos { get; set; }
    public Expr Subject { get; set; }
    public BlockStmt Body { get; }

    /// <summary>
    /// Frame slots of the two loop variables, or -1 where there is no such name. Filled by the
    /// checker when it binds the loop's names, read by the interpreter on every iteration.
    /// </summary>
    public int KeySlot { get; set; } = -1;
    public int ValueSlot { get; set; } = -1;

    public ForRangeStmt(SourcePos pos, string? keyName, string? valueName, Expr subject, BlockStmt body) : base(pos) {
        KeyName = keyName;
        ValueName = valueName;
        Subject = subject;
        Body = body;
    }
}

/// <summary>
/// <c>defer close(f)</c>: the callee and its arguments are evaluated now, the call happens when the
/// enclosing function returns - on every return path and while a panic unwinds, last in first out
/// (Go's defer). It is scoped to the function, not to the block it is written in.
/// </summary>
public sealed class DeferStmt : Stmt {
    public CallExpr Call { get; }

    public DeferStmt(SourcePos pos, CallExpr call) : base(pos) {
        Call = call;
    }
}

public sealed class ReturnStmt : Stmt {
    /// <summary>One expression, or several for <c>return a, b</c> (a tuple returned piecewise).</summary>
    public List<Expr> Values { get; set; }

    public ReturnStmt(SourcePos pos, List<Expr> values) : base(pos) {
        Values = values;
    }
}

public sealed class BreakStmt : Stmt {
    public BreakStmt(SourcePos pos) : base(pos) { }
}

/// <summary>Placeholder for a statement the parser could not read (error recovery).</summary>
public sealed class ErrorStmt : Stmt {
    public ErrorStmt(SourcePos pos) : base(pos) { }
}

public sealed class ContinueStmt : Stmt {
    public ContinueStmt(SourcePos pos) : base(pos) { }
}

// ------------------------------------------------------------ expressions

public abstract class Expr : Node {
    protected Expr(SourcePos pos) : base(pos) { }

    /// <summary>
    /// How the interpreter has to turn this expression's value into its static type. Filled once
    /// from the type the checker recorded, so evaluating the node reads a field instead of probing
    /// the type dictionary again - and again for every iteration of every loop.
    /// </summary>
    public CoerceKind Coercion { get; set; }
}

/// <summary>The conversions a runtime value can need on its way to its static type.</summary>
public enum CoerceKind {
    /// <summary>The value already is what its type says.</summary>
    None,

    /// <summary>A 32-bit integer: the low 32 bits, sign-extended.</summary>
    Int32,

    /// <summary>An int64, which a float has to be cut down to.</summary>
    Int,

    /// <summary>A float64, which an int has to be widened to.</summary>
    Float,
}

/// <summary>Placeholder for an expression the parser could not read (error recovery).</summary>
public sealed class ErrorExpr : Expr {
    public ErrorExpr(SourcePos pos) : base(pos) { }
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

/// <summary>
/// <c>'a'</c>: one Unicode code point, of type <c>int32</c> (Go's rune). It is a literal of
/// its own rather than an untyped number, so <c>var c = 'a'</c> gives <c>c</c> the type int32.
/// </summary>
public sealed class RuneLit : Expr {
    public int Value { get; }

    public RuneLit(SourcePos pos, int value) : base(pos) {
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

    /// <summary>
    /// The name this identifier is looked up under: 'x' in the entry package, 'pkg.x' in any other.
    /// Worked out once, so that reading a variable does not build a string every time.
    /// </summary>
    public string? ResolvedName { get; set; }

    /// <summary>
    /// The frame slot this name resolves to, or -1 when it is not a local of the running frame (a
    /// global, a function, a builtin). Filled by the checker when it resolves the name - this is
    /// per *use*, not per variable: the same variable read from inside a closure is a different
    /// pair. Together with <see cref="Hops"/> it is what makes reading a local an array index.
    /// </summary>
    public int Slot { get; set; } = -1;

    /// <summary>
    /// How many frames out the slot lives: 0 for a local of the function being executed, 1 for one
    /// the closure captured from the function that made it, and so on. Filled by the checker
    /// together with <see cref="Slot"/>.
    /// </summary>
    public int Hops { get; set; }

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

    /// <summary>Explicit type arguments of a generic function call: <c>First[int64](xs, 0)</c>.</summary>
    public List<TypeRef> TypeArgs { get; set; } = new();

    /// <summary>
    /// Where the function this call names lives in the interpreter's table, or -1 when the callee
    /// is not a function it can name ahead of time (a value, a closure, a method of a class). The
    /// checker knows which function a call means; without this the interpreter worked it out again
    /// on every execution, by name, by dictionary lookup, and - for a generic - by building the
    /// instantiation name string.
    /// </summary>
    public int CalleeIndex { get; set; } = -1;

    public CallExpr(SourcePos pos, Expr callee, List<Expr> args) : base(pos) {
        Callee = callee;
        Args = args;
    }
}

/// <summary>
/// <c>x is T</c>: true when the value is a T at run time. It is only interesting where the
/// static type does not already decide it - a trait-typed value tested against a class or
/// another trait - but the same syntax works for every type, and the checker folds the cases
/// it can answer by itself.
/// </summary>
/// <summary>
/// <c>func(x int64) int64 { return x * 2 }</c>: a function literal. It is a value of the function
/// type its signature gives, and it captures the enclosing locals it uses <em>by reference</em>,
/// so a closure that mutates a captured variable changes the variable itself.
/// </summary>
public sealed class FuncLitExpr : Expr {
    public List<Param> Params { get; }

    /// <summary>The declared result, or null for the void <c>func(x int64) { }</c>.</summary>
    public TypeRef? ReturnType { get; }

    public BlockStmt Body { get; }

    public FuncLitExpr(SourcePos pos, List<Param> parameters, TypeRef? returnType, BlockStmt body) : base(pos) {
        Params = parameters;
        ReturnType = returnType;
        Body = body;
    }
}
public sealed class IsExpr : Expr {
    public Expr Target { get; set; }

    /// <summary>The type tested for, resolved by the checker.</summary>
    public TypeRef Type { get; }

    public IsExpr(SourcePos pos, Expr target, TypeRef type) : base(pos) {
        Target = target;
        Type = type;
    }
}
public sealed class SelectorExpr : Expr {
    public Expr Target { get; set; }
    public string Name { get; }

    /// <summary>Position of the member name (right after the '.' / '?.').</summary>
    public SourcePos NamePos { get; set; }

    /// <summary>True for <c>a?.b</c>: if the target is nil the whole chain evaluates to nil.</summary>
    public bool IsNullSafe { get; }

    public SelectorExpr(SourcePos pos, Expr target, string name, bool isNullSafe = false) : base(pos) {
        Target = target;
        Name = name;
        IsNullSafe = isNullSafe;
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
    /// <summary>The class type as written, e.g. <c>Point</c> or <c>Box[int64]</c>.</summary>
    public TypeRef Type { get; }

    public List<FieldInit> Inits { get; } = new();

    public ClassLitExpr(SourcePos pos, TypeRef type, List<FieldInit> inits) : base(pos) {
        Type = type;
        Inits = inits;
    }

    /// <summary>Class name; for an instantiated generic this is <c>Box[int64]</c>.</summary>
    public string ClassName => Type.ToString();
}

/// <summary>
/// <c>xs[i]</c> for a list, <c>m[k]</c> for a map, <c>g[row, col]</c> for a class indexer.
/// </summary>
public sealed class IndexExpr : Expr {
    public Expr Target { get; set; }

    /// <summary>The index expressions between the brackets: one for lists and maps, one per indexer parameter.</summary>
    public List<Expr> Indices { get; } = new();

    public IndexExpr(SourcePos pos, Expr target, Expr index) : base(pos) {
        Target = target;
        Indices.Add(index);
    }

    /// <summary>The only index of <c>xs[i]</c>; null when the brackets hold several.</summary>
    public Expr? Index => Indices.Count == 1 ? Indices[0] : null;
}

/// <summary>
/// <c>s[from:to]</c>: a substring of a string, in byte offsets. Either side may be left out
/// (<c>s[:3]</c>, <c>s[2:]</c>, <c>s[:]</c>), which means 0 and <c>len(s)</c>.
///
/// The offsets are bytes, like <c>len</c> and like the index a range loop over a string hands out,
/// and both ends have to sit between two characters - a substring cannot cut one in half.
/// </summary>
public sealed class SliceExpr : Expr {
    public Expr Target { get; set; }

    /// <summary>The start offset, or null for 0.</summary>
    public Expr? From { get; set; }

    /// <summary>The end offset, or null for <c>len(s)</c>.</summary>
    public Expr? To { get; set; }

    public SliceExpr(SourcePos pos, Expr target, Expr? from, Expr? to) : base(pos) {
        Target = target;
        From = from;
        To = to;
    }
}

/// <summary><c>List[T]{a, b, c}</c></summary>
public sealed class ListLitExpr : Expr {
    public TypeRef Type { get; }
    public List<Expr> Items { get; }

    public ListLitExpr(SourcePos pos, TypeRef type, List<Expr> items) : base(pos) {
        Type = type;
        Items = items;
    }
}

public sealed class MapEntry : Node {
    public Expr Key { get; set; }
    public Expr Value { get; set; }

    public MapEntry(SourcePos pos, Expr key, Expr value) : base(pos) {
        Key = key;
        Value = value;
    }
}

/// <summary><c>Map[K, V]{k1: v1, k2: v2}</c></summary>
public sealed class MapLitExpr : Expr {
    public TypeRef Type { get; }
    public List<MapEntry> Entries { get; }

    public MapLitExpr(SourcePos pos, TypeRef type, List<MapEntry> entries) : base(pos) {
        Type = type;
        Entries = entries;
    }
}

/// <summary><c>Tuple[int64, string]{1, "a"}</c> / named <c>Tuple[n int64, s string]{n: 1, s: "a"}</c></summary>
public sealed class TupleLitExpr : Expr {
    public TypeRef Type { get; }

    /// <summary>Element initializers: <c>Name</c> is null for a positional one.</summary>
    public List<FieldInit> Items { get; }

    public TupleLitExpr(SourcePos pos, TypeRef type, List<FieldInit> items) : base(pos) {
        Type = type;
        Items = items;
    }
}

/// <summary>A <c>comptime ( ... )</c> expression; <see cref="Source"/> holds the raw Lisp text.</summary>
public sealed class ComptimeExpr : Expr {
    public string Source { get; }

    public ComptimeExpr(SourcePos pos, string source) : base(pos) {
        Source = source;
    }
}

/// <summary>
/// One <c>import "app/shapes"</c> line (or one entry of an <c>import ( ... )</c> group). The path
/// is a module-relative import path resolved by the loader; <see cref="Alias"/> renames the
/// package for qualified access (<c>import s "app/shapes"</c>).
/// </summary>
public sealed class ImportDecl : Node {
    public string Path { get; }
    public string? Alias { get; }

    /// <summary>Position of the quoted path: what the editor hovers and jumps from.</summary>
    public SourcePos PathPos { get; set; }

    /// <summary>Position of the alias, when there is one.</summary>
    public SourcePos AliasPos { get; set; }

    public ImportDecl(SourcePos pos, string path, string? alias = null) : base(pos) {
        Path = path;
        Alias = alias;
    }

    /// <summary>The name qualified access uses: the alias, else the last element of the path.</summary>
    public string LocalName {
        get {
            if (Alias != null) return Alias;
            int slash = Path.LastIndexOf('/');
            return slash >= 0 ? Path.Substring(slash + 1) : Path;
        }
    }
}

public sealed class ParsedFile {
    public string Path { get; }
    public string Source { get; }
    public ProgramNode Program { get; }

    /// <summary>Declared package name, or null when the file has no <c>package</c> clause.</summary>
    public string? PackageName { get; set; }

    /// <summary>
    /// Package this file ended up in: the declared name, or what the rest of its directory
    /// declares, or <c>main</c>. Filled in by the driver before anything is checked.
    /// </summary>
    public string Package { get; set; } = "main";

    /// <summary>Position of the package name (for diagnostics); Line 0 when there is no clause.</summary>
    public SourcePos PackageNamePos { get; set; }

    /// <summary>Import declarations in source order.</summary>
    public List<ImportDecl> Imports { get; } = new();

    public ParsedFile(string path, string source, ProgramNode program) {
        Path = path;
        Source = source;
        Program = program;
    }
}
