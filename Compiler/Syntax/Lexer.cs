using System.Globalization;
using System.Text;
using Knot.Diagnostics;

namespace Knot.Syntax;

/// <summary>
/// Knot lexer. Handles UTF-8 source, Go-style automatic semicolon insertion, and
/// captures the raw source text of the Lisp form following the <c>comptime</c> keyword.
/// </summary>
public sealed class Lexer {
    private readonly string _src;
    private readonly string _file;
    private readonly DiagnosticBag _diags;
    private int _pos;
    private int _line = 1;
    private int _col = 1;
    private TokenKind _prevKind = TokenKind.EOF;
    private bool _pendingSemi;
    private SourcePos _semiPos;
    private bool _pendingLispForm;

    public Lexer(string file, string source, DiagnosticBag diags) {
        _file = file;
        _diags = diags;
        _src = source.Length > 0 && source[0] == '\uFEFF' ? source.Substring(1) : source;
    }

    public List<Token> Tokenize() {
        var tokens = new List<Token>();
        for (int guard = 0; guard < 8_000_000; guard++) {
            var t = NextToken();
            tokens.Add(t);
            if (t.Kind == TokenKind.EOF) return tokens;
        }
        _diags.Error(Pos(), "source file is too large or the lexer stalled");
        tokens.Add(new Token(TokenKind.EOF, "", Pos()));
        return tokens;
    }

    // ---------------------------------------------------------------- helpers

    private SourcePos Pos() => new SourcePos(_file, _line, _col, _pos);

    private void Advance() {
        char c = _src[_pos++];
        if (c == '\n') {
            _line++;
            _col = 1;
        } else {
            _col++;
        }
    }

    private static bool IsIdentStart(char c) => c == '_' || char.IsLetter(c);

    /// <summary>
    /// Identifier characters. '?' is allowed so that lisp predicate names (<c>numeric?</c>,
    /// <c>hashable?</c>) can be written as Knot constraint names; Knot has no operator
    /// that uses '?'.
    /// </summary>
    private static bool IsIdentPart(char c) => c == '_' || c == '?' || char.IsLetterOrDigit(c);

    private static bool EndsStatement(TokenKind kind) {
        switch (kind) {
            case TokenKind.Identifier:
            case TokenKind.Int:
            case TokenKind.Float:
            case TokenKind.String:
            case TokenKind.Rune:
            case TokenKind.LispForm:
            case TokenKind.Nil:
            case TokenKind.True:
            case TokenKind.False:
            case TokenKind.Break:
            case TokenKind.Continue:
            case TokenKind.Return:
            case TokenKind.RParen:
            case TokenKind.RBrace:
            case TokenKind.RBracket:
            case TokenKind.PlusPlus:
            case TokenKind.MinusMinus:
                return true;
            default:
                return false;
        }
    }

    // ----------------------------------------------------------------- tokens

    private Token NextToken() {
        while (true) {
            if (_pendingLispForm) {
                _pendingLispForm = false;
                string? form = TryScanLispForm(out var formPos);
                if (form != null) {
                    _prevKind = TokenKind.LispForm;
                    return new Token(TokenKind.LispForm, form, formPos);
                }
                // no lisp form after 'comptime': fall through to normal scanning
            }

            bool sawNewline = false;
            while (_pos < _src.Length) {
                char c = _src[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\v' || c == '\f') {
                    Advance();
                    continue;
                }
                if (c == '\n') {
                    Advance();
                    sawNewline = true;
                    continue;
                }
                if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '/') {
                    while (_pos < _src.Length && _src[_pos] != '\n') Advance();
                    continue;
                }
                if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '*') {
                    Advance();
                    Advance();
                    while (_pos < _src.Length) {
                        if (_src[_pos] == '*' && _pos + 1 < _src.Length && _src[_pos + 1] == '/') {
                            Advance();
                            Advance();
                            break;
                        }
                        if (_src[_pos] == '\n') sawNewline = true;
                        Advance();
                    }
                    continue;
                }
                break;
            }

            if ((sawNewline || _pos >= _src.Length) && EndsStatement(_prevKind)) {
                _pendingSemi = true;
                _semiPos = Pos();
            }
            if (_pendingSemi) {
                _pendingSemi = false;
                _prevKind = TokenKind.Semi;
                return new Token(TokenKind.Semi, ";", _semiPos);
            }
            if (_pos >= _src.Length) {
                _prevKind = TokenKind.EOF;
                return new Token(TokenKind.EOF, "", Pos());
            }

            char ch = _src[_pos];
            var start = Pos();

            if (IsIdentStart(ch)) return ScanIdent(start);
            if (ch >= '0' && ch <= '9') return ScanNumber(start);
            if (ch == '"') return ScanString(start);
            if (ch == '\'') return ScanRune(start);
            if (ch == '`') return ScanRawString(start);

            switch (ch) {
                case '(': Advance(); return Emit(TokenKind.LParen, "(", start);
                case ')': Advance(); return Emit(TokenKind.RParen, ")", start);
                case '{': Advance(); return Emit(TokenKind.LBrace, "{", start);
                case '}': Advance(); return Emit(TokenKind.RBrace, "}", start);
                case '[': Advance(); return Emit(TokenKind.LBracket, "[", start);
                case ']': Advance(); return Emit(TokenKind.RBracket, "]", start);
                case ',': Advance(); return Emit(TokenKind.Comma, ",", start);
                case '.': Advance(); return Emit(TokenKind.Dot, ".", start);
                case ';': Advance(); return Emit(TokenKind.Semi, ";", start);
                case '%': Advance(); return Emit(TokenKind.Percent, "%", start);

                case ':':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.Define, ":=", start);
                    }
                    return Emit(TokenKind.Colon, ":", start);

                case '=':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.EqEq, "==", start);
                    }
                    return Emit(TokenKind.Assign, "=", start);

                case '+':
                    Advance();
                    if (PeekChar() == '+') {
                        Advance();
                        return Emit(TokenKind.PlusPlus, "++", start);
                    }
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.PlusAssign, "+=", start);
                    }
                    return Emit(TokenKind.Plus, "+", start);

                case '-':
                    Advance();
                    if (PeekChar() == '-') {
                        Advance();
                        return Emit(TokenKind.MinusMinus, "--", start);
                    }
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.MinusAssign, "-=", start);
                    }
                    return Emit(TokenKind.Minus, "-", start);

                case '*':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.StarAssign, "*=", start);
                    }
                    return Emit(TokenKind.Star, "*", start);

                case '/':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.SlashAssign, "/=", start);
                    }
                    return Emit(TokenKind.Slash, "/", start);

                case '<':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.Le, "<=", start);
                    }
                    return Emit(TokenKind.Lt, "<", start);

                case '>':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.Ge, ">=", start);
                    }
                    return Emit(TokenKind.Gt, ">", start);

                case '!':
                    Advance();
                    if (PeekChar() == '=') {
                        Advance();
                        return Emit(TokenKind.NotEq, "!=", start);
                    }
                    return Emit(TokenKind.Bang, "!", start);

                case '?':
                    Advance();
                    if (PeekChar() == '.') {
                        Advance();
                        return Emit(TokenKind.QuestionDot, "?.", start);
                    }
                    if (PeekChar() == '?') {
                        Advance();
                        return Emit(TokenKind.QuestionQuestion, "??", start);
                    }
                    _diags.Error(start, "unexpected character '?' (only '?.' and '??' are operators; '?' may end an identifier)");
                    _prevKind = TokenKind.EOF;
                    continue;

                case '&':
                    Advance();
                    if (PeekChar() == '&') {
                        Advance();
                        return Emit(TokenKind.AndAnd, "&&", start);
                    }
                    _diags.Error(start, "bitwise operators are not supported in Knot v1 (use '&&' for logical and)");
                    _prevKind = TokenKind.EOF;
                    continue;

                case '|':
                    Advance();
                    if (PeekChar() == '|') {
                        Advance();
                        return Emit(TokenKind.OrOr, "||", start);
                    }
                    _diags.Error(start, "bitwise operators are not supported in Knot v1 (use '||' for logical or)");
                    _prevKind = TokenKind.EOF;
                    continue;

                default:
                    Advance();
                    _diags.Error(start, $"unexpected character '{ch}' in source");
                    _prevKind = TokenKind.EOF;
                    continue;
            }
        }
    }

    private Token Emit(TokenKind kind, string text, SourcePos start) {
        _prevKind = kind;
        return new Token(kind, text, start);
    }

    private char PeekChar() => _pos < _src.Length ? _src[_pos] : '\0';

    // ------------------------------------------------------------- identifiers

    private Token ScanIdent(SourcePos start) {
        int s = _pos;
        while (_pos < _src.Length && IsIdentPart(_src[_pos])) {
            // a '?' belongs to the name (numeric?) unless it starts '?.' or '??'
            if (_src[_pos] == '?' && _pos + 1 < _src.Length && (_src[_pos + 1] == '.' || _src[_pos + 1] == '?')) break;
            Advance();
        }
        string name = _src.Substring(s, _pos - s);
        var kind = KeywordKind(name);
        // both 'comptime' and 'where' are followed by a balanced lisp form
        if (kind == TokenKind.Comptime || kind == TokenKind.Where) _pendingLispForm = true;
        _prevKind = kind;
        return new Token(kind, name, start);
    }

    private static TokenKind KeywordKind(string name) {
        switch (name) {
            case "class": return TokenKind.Class;
            case "func": return TokenKind.Func;
            case "if": return TokenKind.If;
            case "else": return TokenKind.Else;
            case "for": return TokenKind.For;
            case "return": return TokenKind.Return;
            case "var": return TokenKind.Var;
            case "const": return TokenKind.Const;
            case "break": return TokenKind.Break;
            case "continue": return TokenKind.Continue;
            case "nil": return TokenKind.Nil;
            case "true": return TokenKind.True;
            case "false": return TokenKind.False;
            case "comptime":
                return TokenKind.Comptime;
            case "public": return TokenKind.Public;
            case "private": return TokenKind.Private;
            case "where": return TokenKind.Where;
            case "range": return TokenKind.Range;
            case "package": return TokenKind.Package;
            case "import": return TokenKind.Import;
            case "trait": return TokenKind.Trait;
            case "impl": return TokenKind.Impl;
            case "is": return TokenKind.Is;
            case "static": return TokenKind.Static;
            case "defer": return TokenKind.Defer;
            case "extern": return TokenKind.Extern;
            default: return TokenKind.Identifier;
        }
    }

    // ----------------------------------------------------------------- numbers

    private Token ScanNumber(SourcePos start) {
        int s = _pos;
        char c0 = _src[_pos];
        char c1 = _pos + 1 < _src.Length ? _src[_pos + 1] : '\0';

        if (c0 == '0' && (c1 == 'x' || c1 == 'X' || c1 == 'b' || c1 == 'B' || c1 == 'o' || c1 == 'O')) {
            int radix = (c1 == 'x' || c1 == 'X') ? 16 : (c1 == 'b' || c1 == 'B') ? 2 : 8;
            Advance();
            Advance();
            int ds = _pos;
            while (_pos < _src.Length && (IsRadixDigit(_src[_pos], radix) || _src[_pos] == '_')) Advance();
            string digits = _src.Substring(ds, _pos - ds).Replace("_", "");
            if (digits.Length == 0) {
                _diags.Error(start, "malformed numeric literal: no digits after the base prefix");
                _prevKind = TokenKind.Int;
                return new Token(TokenKind.Int, "0", start);
            }
            try {
                long v = Convert.ToInt64(digits, radix);
                _prevKind = TokenKind.Int;
                return new Token(TokenKind.Int, v.ToString(CultureInfo.InvariantCulture), start);
            } catch (Exception) {
                _diags.Error(start, $"integer literal '{_src.Substring(s, _pos - s)}' does not fit in int64");
                _prevKind = TokenKind.Int;
                return new Token(TokenKind.Int, "0", start);
            }
        }

        // decimal (int or float): scan with a look-ahead index so line/column tracking stays exact
        int p = _pos;
        bool isFloat = false;
        while (p < _src.Length && (char.IsDigit(_src[p]) || _src[p] == '_')) p++;
        if (p < _src.Length && _src[p] == '.' && p + 1 < _src.Length && char.IsDigit(_src[p + 1])) {
            isFloat = true;
            p++;
            while (p < _src.Length && (char.IsDigit(_src[p]) || _src[p] == '_')) p++;
        }
        if (p < _src.Length && (_src[p] == 'e' || _src[p] == 'E')) {
            int q = p + 1;
            if (q < _src.Length && (_src[q] == '+' || _src[q] == '-')) q++;
            if (q < _src.Length && char.IsDigit(_src[q])) {
                isFloat = true;
                p = q;
                while (p < _src.Length && (char.IsDigit(_src[p]) || _src[p] == '_')) p++;
            }
        }
        while (_pos < p) Advance();

        string lexeme = _src.Substring(s, _pos - s).Replace("_", "");
        if (isFloat) {
            if (double.TryParse(lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && !double.IsInfinity(dv)) {
                _prevKind = TokenKind.Float;
                return new Token(TokenKind.Float, lexeme, start);
            }
            _diags.Error(start, $"malformed float literal '{lexeme}'");
            _prevKind = TokenKind.Float;
            return new Token(TokenKind.Float, "0", start);
        }
        if (long.TryParse(lexeme, NumberStyles.None, CultureInfo.InvariantCulture, out long iv)) {
            _prevKind = TokenKind.Int;
            return new Token(TokenKind.Int, lexeme, start);
        }
        _diags.Error(start, $"integer literal '{lexeme}' does not fit in int64");
        _prevKind = TokenKind.Int;
        return new Token(TokenKind.Int, "0", start);
    }

    private static bool IsRadixDigit(char c, int radix) {
        if (radix == 2) return c == '0' || c == '1';
        if (radix == 8) return c >= '0' && c <= '7';
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    }

    // ----------------------------------------------------------------- strings

    /// <summary>
    /// <c>'a'</c>: a Unicode code point. It is one character of source - so a rune in the
    /// supplementary planes is written as the character itself, not as an escape - and its value
    /// is that code point, as an int32. The escapes are the same ones a string has.
    /// </summary>
    private Token ScanRune(SourcePos start) {
        string text = ScanQuoted('\'', start);
        if (text.Length == 0) {
            _diags.Error(start, "empty rune literal: write the character between the quotes");
            _prevKind = TokenKind.Rune;
            return new Token(TokenKind.Rune, "0", start);
        }
        int codePoint;
        try {
            codePoint = char.ConvertToUtf32(text, 0);
        } catch (ArgumentException) {
            _diags.Error(start, "a rune literal must be one valid character");
            _prevKind = TokenKind.Rune;
            return new Token(TokenKind.Rune, "0", start);
        }
        if (text.Length != (codePoint > 0xFFFF ? 2 : 1)) {
            _diags.Error(start, "a rune literal holds exactly one character ('ab' is a string: use \"ab\")");
        }
        _prevKind = TokenKind.Rune;
        return new Token(TokenKind.Rune, codePoint.ToString(System.Globalization.CultureInfo.InvariantCulture), start);
    }

    private Token ScanString(SourcePos start) {
        string text = ScanQuoted('"', start);
        _prevKind = TokenKind.String;    // a string ends a statement, like any other literal
        return new Token(TokenKind.String, text, start);
    }

    /// <summary>The body of a quoted literal: both quote styles decode the same escapes.</summary>
    private string ScanQuoted(char quote, SourcePos start) {
        Advance(); // opening quote
        var sb = new StringBuilder();
        bool terminated = false;
        while (_pos < _src.Length) {
            char c = _src[_pos];
            if (c == '\n') break;
            if (c == quote) {
                Advance();
                terminated = true;
                break;
            }
            if (c == '\\') {
                Advance();
                if (_pos >= _src.Length) break;
                char e = _src[_pos];
                Advance();
                switch (e) {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    case '\'': sb.Append('\''); break;
                    case '0': sb.Append('\0'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'v': sb.Append('\v'); break;
                    case 'x': AppendHexEscape(sb, 2, start); break;
                    case 'u': AppendHexEscape(sb, 4, start); break;
                    case 'U': AppendHexEscape(sb, 8, start); break;
                    default:
                        _diags.Error(start, $"unknown escape sequence '\\{e}' in string literal");
                        sb.Append(e);
                        break;
                }
                continue;
            }
            sb.Append(c);
            Advance();
        }
        if (!terminated) _diags.Error(start, "unterminated string literal");
        return sb.ToString();
    }

    private void AppendHexEscape(StringBuilder sb, int digits, SourcePos start) {
        int value = 0;
        for (int i = 0; i < digits; i++) {
            if (_pos >= _src.Length) {
                _diags.Error(start, "unterminated escape sequence in string literal");
                return;
            }
            char h = _src[_pos];
            Advance();
            int d;
            if (h >= '0' && h <= '9') d = h - '0';
            else if (h >= 'a' && h <= 'f') d = h - 'a' + 10;
            else if (h >= 'A' && h <= 'F') d = h - 'A' + 10;
            else {
                _diags.Error(start, $"invalid hex digit '{h}' in escape sequence");
                return;
            }
            value = value * 16 + d;
        }
        if (digits <= 4) sb.Append((char)value);
        else if (value <= 0x10FFFF) sb.Append(char.ConvertFromUtf32(value));
    }

    private Token ScanRawString(SourcePos start) {
        Advance(); // opening backtick
        var sb = new StringBuilder();
        bool terminated = false;
        while (_pos < _src.Length) {
            char c = _src[_pos];
            if (c == '`') {
                Advance();
                terminated = true;
                break;
            }
            sb.Append(c);
            Advance();
        }
        if (!terminated) _diags.Error(start, "unterminated raw string literal");
        _prevKind = TokenKind.String;
        return new Token(TokenKind.String, sb.ToString(), start);
    }

    // ------------------------------------------------------- lisp form capture

    /// <summary>
    /// After the <c>comptime</c> keyword, captures the balanced S-expression that follows it
    /// as raw text. Returns null when the next source character (after trivia) is not '('.
    /// </summary>
    private string? TryScanLispForm(out SourcePos startPos) {
        while (_pos < _src.Length) {
            char c = _src[_pos];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f') {
                Advance();
                continue;
            }
            if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '/') {
                while (_pos < _src.Length && _src[_pos] != '\n') Advance();
                continue;
            }
            if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '*') {
                Advance();
                Advance();
                while (_pos < _src.Length) {
                    if (_src[_pos] == '*' && _pos + 1 < _src.Length && _src[_pos + 1] == '/') {
                        Advance();
                        Advance();
                        break;
                    }
                    Advance();
                }
                continue;
            }
            break;
        }
        startPos = Pos();
        if (_pos >= _src.Length || _src[_pos] != '(') return null;

        int start = _pos;
        int depth = 0;
        while (_pos < _src.Length) {
            char c = _src[_pos];
            if (c == '"') {
                Advance();
                while (_pos < _src.Length) {
                    if (_src[_pos] == '\\') {
                        Advance();
                        if (_pos < _src.Length) Advance();
                        continue;
                    }
                    if (_src[_pos] == '"') {
                        Advance();
                        break;
                    }
                    Advance();
                }
                continue;
            }
            if (c == ';') {
                while (_pos < _src.Length && _src[_pos] != '\n') Advance();
                continue;
            }
            if (c == '(') {
                depth++;
                Advance();
                continue;
            }
            if (c == ')') {
                depth--;
                Advance();
                if (depth == 0) return _src.Substring(start, _pos - start);
                continue;
            }
            Advance();
        }
        _diags.Error(startPos, "unterminated lisp form after 'comptime': missing ')'");
        return _src.Substring(start);
    }
}
