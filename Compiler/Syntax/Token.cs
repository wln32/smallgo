using Knot.Diagnostics;

namespace Knot.Syntax;

public enum TokenKind {
    EOF = 0,

    Identifier,
    Int,
    Float,
    String,
    /// <summary>'a' - a Unicode code point; its text is that code point in decimal.</summary>
    Rune,

    /// <summary>Raw source text of the Lisp form that follows the <c>comptime</c> keyword.</summary>
    LispForm,

    // keywords
    Class,
    Func,
    If,
    Else,
    For,
    Return,
    Var,
    Const,
    Break,
    Continue,
    Nil,
    True,
    False,
    Comptime,
    Public,
    Private,
    Where,
    Range,
    Package,
    Import,
    Trait,
    Impl,
    /// <summary><c>x is T</c>: the run-time type test.</summary>
    Is,
    /// <summary><c>static func</c> in an <c>impl</c> block: an associated function with no receiver.</summary>
    Static,
    /// <summary><c>defer call()</c>: runs the call when the enclosing function returns.</summary>
    Defer,
    /// <summary><c>extern func</c>: a function that C provides (FFI).</summary>
    Extern,

    // punctuation
    LParen,
    RParen,
    LBrace,
    RBrace,
    LBracket,
    RBracket,
    Comma,
    Dot,
    Semi,
    Colon,
    QuestionDot,        // ?.
    QuestionQuestion,   // ??

    // assignment
    Assign,       // =
    Define,       // :=
    PlusAssign,   // +=
    MinusAssign,  // -=
    StarAssign,   // *=
    SlashAssign,  // /=
    PlusPlus,     // ++
    MinusMinus,   // --

    // operators
    Plus,
    Minus,
    Star,
    Slash,
    Percent,
    EqEq,
    NotEq,
    Lt,
    Le,
    Gt,
    Ge,
    AndAnd,
    OrOr,
    Bang,
}

public readonly struct Token {
    public readonly TokenKind Kind;
    public readonly string Text;
    public readonly SourcePos Pos;

    public Token(TokenKind kind, string text, SourcePos pos) {
        Kind = kind;
        Text = text;
        Pos = pos;
    }

    public override string ToString() => $"{Kind}({Text})";
}
