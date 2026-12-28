using System.Globalization;
using System.Text;

namespace Knot.Lisp;

/// <summary>Reader for the comptime lisp dialect.</summary>
public sealed class LispReader {
    private readonly string _src;
    private int _pos;

    public LispReader(string source) {
        _src = source;
    }

    public static LVal ReadOne(string source, out string leftover) {
        var reader = new LispReader(source);
        var value = reader.ReadDatum();
        leftover = source.Substring(reader._pos).Trim();
        return value;
    }

    public static List<LVal> ReadAll(string source) {
        var reader = new LispReader(source);
        var result = new List<LVal>();
        while (true) {
            reader.SkipTrivia();
            if (reader._pos >= source.Length) return result;
            result.Add(reader.ReadDatum());
        }
    }

    private void SkipTrivia() {
        while (_pos < _src.Length) {
            char c = _src[_pos];
            if (char.IsWhiteSpace(c)) {
                _pos++;
                continue;
            }
            if (c == ';') {
                while (_pos < _src.Length && _src[_pos] != '\n') _pos++;
                continue;
            }
            if (c == '#' && _pos + 1 < _src.Length && _src[_pos + 1] == '|') {
                _pos += 2;
                while (_pos < _src.Length && !(_src[_pos] == '|' && _pos + 1 < _src.Length && _src[_pos + 1] == '#')) _pos++;
                _pos = Math.Min(_src.Length, _pos + 2);
                continue;
            }
            break;
        }
    }

    public LVal ReadDatum() {
        SkipTrivia();
        if (_pos >= _src.Length) throw new LispException("unexpected end of lisp form");
        char c = _src[_pos];

        switch (c) {
            case '(': {
                _pos++;
                var items = new List<LVal>();
                LVal? tail = null;
                while (true) {
                    SkipTrivia();
                    if (_pos >= _src.Length) throw new LispException("unterminated list in lisp form");
                    if (_src[_pos] == ')') {
                        _pos++;
                        break;
                    }
                    // dotted pair:  (a . b)
                    if (_src[_pos] == '.' && _pos + 1 < _src.Length &&
                        (char.IsWhiteSpace(_src[_pos + 1]) || _src[_pos + 1] == '(')) {
                        _pos++;
                        tail = ReadDatum();
                        SkipTrivia();
                        if (_pos >= _src.Length || _src[_pos] != ')') {
                            throw new LispException("expected ')' after the tail of a dotted pair");
                        }
                        _pos++;
                        break;
                    }
                    items.Add(ReadDatum());
                }
                LVal result = tail ?? LNil.Instance;
                for (int i = items.Count - 1; i >= 0; i--) result = new LPair(items[i], result);
                return result;
            }

            // '[1 2 3]' is a vector and '{"a" 1}' a map. Both are written as the call that builds
            // them, so what is inside is evaluated like any other argument: '{"U" (if (= T
            // "int64") "string" "int64")}' says what it looks like it says. A quoted one stays the
            // call it was read from.
            case '[': {
                _pos++;
                var items = new List<LVal> { new LSym("vector") };
                while (true) {
                    SkipTrivia();
                    if (_pos >= _src.Length) throw new LispException("unterminated vector in lisp form");
                    if (_src[_pos] == ']') {
                        _pos++;
                        break;
                    }
                    items.Add(ReadDatum());
                }
                return LValOps.List(items);
            }

            // '{"a" 1 "b" 2}': key/value pairs, one after the other
            case '{': {
                _pos++;
                var items = new List<LVal> { new LSym("hash-map") };
                while (true) {
                    SkipTrivia();
                    if (_pos >= _src.Length) throw new LispException("unterminated map in lisp form");
                    if (_src[_pos] == '}') {
                        _pos++;
                        break;
                    }
                    items.Add(ReadDatum());
                    SkipTrivia();
                    if (_pos >= _src.Length || _src[_pos] == '}') {
                        throw new LispException("a map literal needs a value after every key, e.g. {\"a\" 1}");
                    }
                    items.Add(ReadDatum());
                }
                return LValOps.List(items);
            }

            case ')':
            case ']':
                throw new LispException($"unexpected '{c}' in lisp form");

            case '"':
                return ReadString();

            case '\'':
                _pos++;
                return new LPair(new LSym("quote"), new LPair(ReadDatum(), LNil.Instance));

            case '`':
                _pos++;
                return new LPair(new LSym("quasiquote"), new LPair(ReadDatum(), LNil.Instance));

            case ',':
                _pos++;
                if (_pos < _src.Length && _src[_pos] == '@') {
                    _pos++;
                    return new LPair(new LSym("unquote-splicing"), new LPair(ReadDatum(), LNil.Instance));
                }
                return new LPair(new LSym("unquote"), new LPair(ReadDatum(), LNil.Instance));

            case '#':
                return ReadSharp();
        }

        // atom
        int start = _pos;
        while (_pos < _src.Length && !IsDelimiter(_src[_pos])) _pos++;
        string token = _src.Substring(start, _pos - start);
        if (token.Length == 0) throw new LispException($"unexpected character '{c}' in lisp form");
        return ParseAtom(token);
    }

    private static bool IsDelimiter(char c) =>
        char.IsWhiteSpace(c) || c == '(' || c == ')' || c == '[' || c == ']' ||
        c == '{' || c == '}' || c == '"' || c == ';' || c == '\'' || c == '`' || c == ',';

    private LVal ReadSharp() {
        _pos++; // '#'
        if (_pos >= _src.Length) throw new LispException("unexpected end of lisp form after '#'");
        char c = _src[_pos];
        switch (c) {
            case 't':
                _pos++;
                return LBool.True;
            case 'f':
                _pos++;
                return LBool.False;
            case '(': {
                // '#(1 2 3)' is read as a list; the vector literal is '[1 2 3]'
                var inner = ReadDatum();
                return inner;
            }
            default:
                throw new LispException($"unsupported '#' syntax: '#{c}'");
        }
    }

    private LVal ReadString() {
        _pos++; // opening quote
        var sb = new StringBuilder();
        while (true) {
            if (_pos >= _src.Length) throw new LispException("unterminated string in lisp form");
            char c = _src[_pos++];
            if (c == '"') break;
            if (c == '\\') {
                if (_pos >= _src.Length) throw new LispException("unterminated string in lisp form");
                char e = _src[_pos++];
                switch (e) {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case '0': sb.Append('\0'); break;
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    default: sb.Append(e); break;
                }
                continue;
            }
            sb.Append(c);
        }
        return new LString(sb.ToString());
    }

    private static LVal ParseAtom(string token) {
        if (token == "nil" || token == "()") return LNil.Instance;
        if (token == "#t" || token == "true") return LBool.True;
        if (token == "#f" || token == "false") return LBool.False;

        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long iv)) {
            return new LInt(iv);
        }
        if (token.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 &&
            double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) {
            return new LFloat(dv);
        }
        return new LSym(token);
    }
}
