using System.Globalization;
using SmallGo.Diagnostics;

namespace SmallGo.Syntax;

public sealed class Parser {
    private readonly List<Token> _tokens;
    private readonly DiagnosticBag _diags;
    private readonly string _file;
    private int _i;

    /// <summary>
    /// True while parsing an unparenthesized if/for header: a bare <c>Ident {</c> there is a block,
    /// not a class literal (same rule as Go's composite literals).
    /// </summary>
    private bool _noLiteral;

    private Parser(string file, List<Token> tokens, DiagnosticBag diags) {
        _file = file;
        _tokens = tokens;
        _diags = diags;
    }

    public static ParsedFile? Parse(string file, string source, DiagnosticBag diags) {
        var lexer = new Lexer(file, source, diags);
        var tokens = lexer.Tokenize();
        var parser = new Parser(file, tokens, diags);
        try {
            var program = parser.ParseProgram();
            return new ParsedFile(file, source, program);
        } catch (ParseAbort) {
            return null;
        }
    }

    // ---------------------------------------------------------------- plumbing

    private sealed class ParseAbort : Exception { }

    private Token Current => _tokens[_i];

    private Token Peek(int n) => _i + n < _tokens.Count ? _tokens[_i + n] : _tokens[_tokens.Count - 1];

    private Token Advance() => _tokens[_i++];

    private bool Check(TokenKind kind) => Current.Kind == kind;

    private bool Accept(TokenKind kind) {
        if (Current.Kind != kind) return false;
        _i++;
        return true;
    }

    private Token Expect(TokenKind kind, string what) {
        if (Current.Kind != kind) Fail(Current.Pos, $"expected {what}, found {Describe(Current)}");
        return Advance();
    }

    private void Fail(SourcePos pos, string message) {
        _diags.Error(pos, message);
        throw new ParseAbort();
    }

    private static string Describe(Token t) {
        switch (t.Kind) {
            case TokenKind.EOF: return "end of file";
            case TokenKind.Semi: return "';'";
            case TokenKind.LispForm: return "a lisp form";
            default: return $"'{t.Text}'";
        }
    }

    private string ExpectIdent(string what) {
        if (!Check(TokenKind.Identifier)) Fail(Current.Pos, $"expected {what}, found {Describe(Current)}");
        return Advance().Text;
    }

    /// <summary>Parses a type reference, including type arguments: <c>int64</c>, <c>Point</c>,
    /// <c>List[int64]</c>, <c>Map[string, List[int]]</c>.</summary>
    private TypeRef ParseTypeRef(string context) {
        if (!Check(TokenKind.Identifier)) {
            Fail(Current.Pos, $"expected a type {context}, found {Describe(Current)}");
        }
        var nameToken = Advance();
        var args = new List<TypeRef>();
        if (Check(TokenKind.LBracket)) {
            Advance();
            if (!Check(TokenKind.RBracket)) {
                while (true) {
                    args.Add(ParseTypeRef("as a type argument"));
                    if (!Accept(TokenKind.Comma)) break;
                }
            }
            Expect(TokenKind.RBracket, "']' to close the type arguments");
        }
        return new TypeRef(nameToken.Pos, nameToken.Text, args);
    }

    private bool ParseVisibility() {
        if (Accept(TokenKind.Public)) return true;
        Accept(TokenKind.Private);
        return false;
    }

    // ----------------------------------------------------------------- program

    private ProgramNode ParseProgram() {
        var program = new ProgramNode(Current.Pos);
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.EOF)) break;
            var start = Current.Pos;
            bool isPublic = ParseVisibility();
            if (Check(TokenKind.Class)) {
                program.Decls.Add(ParseClass(start, isPublic));
            } else if (Check(TokenKind.Func)) {
                program.Decls.Add(ParseFunc(start, isPublic));
            } else if (Check(TokenKind.Var)) {
                program.Decls.Add(ParseValueDecl(start, isPublic, isConst: false));
            } else if (Check(TokenKind.Const)) {
                program.Decls.Add(ParseValueDecl(start, isPublic, isConst: true));
            } else if (Check(TokenKind.Comptime)) {
                Advance();
                if (!Check(TokenKind.LispForm)) {
                    Fail(Current.Pos, "'comptime' must be followed by a lisp form, e.g. comptime (define (f x) x)");
                }
                var form = Advance();
                program.Decls.Add(new TopLevelComptime(new ComptimeExpr(start, form.Text)));
            } else {
                Fail(Current.Pos, $"expected 'class', 'func', 'var' or 'const', found {Describe(Current)}");
            }
        }
        return program;
    }

    private ClassDecl ParseClass(SourcePos start, bool isPublic) {
        Expect(TokenKind.Class, "'class'");
        string name = ExpectIdent("a class name");
        var decl = new ClassDecl(start, name, isPublic, _file);
        Expect(TokenKind.LBrace, "'{'");
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) Fail(Current.Pos, $"expected '}}' to close class '{name}', found end of file");
            var fpos = Current.Pos;
            bool fieldPublic = ParseVisibility();
            string fieldName = ExpectIdent("a field name");
            if (Check(TokenKind.LParen)) {
                Fail(Current.Pos, "methods must be declared at the top level as 'func (receiver Class) Name(...)'");
            }
            var fieldType = ParseTypeRef($"for field '{fieldName}'");
            decl.Fields.Add(new FieldDecl(fpos, fieldName, fieldType, fieldPublic));
            Accept(TokenKind.Semi);
        }
        Expect(TokenKind.RBrace, "'}'");
        return decl;
    }

    private FuncDecl ParseFunc(SourcePos start, bool isPublic) {
        Expect(TokenKind.Func, "'func'");
        Param? receiver = null;
        if (Check(TokenKind.LParen)) {
            var rpos = Current.Pos;
            Expect(TokenKind.LParen, "'('");
            string rname = ExpectIdent("a receiver name");
            var rtype = ParseTypeRef($"for the receiver '{rname}'");
            Expect(TokenKind.RParen, "')'");
            receiver = new Param(rpos, rname, rtype);
        }
        string name = ExpectIdent(receiver == null ? "a function name" : "a method name");
        var parameters = ParseParamList();
        TypeRef? returnType = null;
        if (!Check(TokenKind.LBrace) && !Check(TokenKind.Semi) && !Check(TokenKind.EOF)) {
            returnType = ParseTypeRef("or '{' to start the function body");
        }
        var body = ParseBlock();
        return new FuncDecl(start, name, isPublic, _file, receiver, parameters, returnType, body);
    }

    private List<Param> ParseParamList() {
        var parameters = new List<Param>();
        Expect(TokenKind.LParen, "'('");
        if (!Check(TokenKind.RParen)) {
            while (true) {
                var ppos = Current.Pos;
                string pname = ExpectIdent("a parameter name");
                var ptype = ParseTypeRef($"for parameter '{pname}'");
                parameters.Add(new Param(ppos, pname, ptype));
                if (!Accept(TokenKind.Comma)) break;
            }
        }
        Expect(TokenKind.RParen, "')'");
        return parameters;
    }

    private ValueDecl ParseValueDecl(SourcePos start, bool isPublic, bool isConst) {
        Expect(isConst ? TokenKind.Const : TokenKind.Var, isConst ? "'const'" : "'var'");
        string name = ExpectIdent(isConst ? "a constant name" : "a variable name");
        TypeRef? type = null;
        if (Check(TokenKind.Identifier)) type = ParseTypeRef($"for '{name}'");
        Expr? init = null;
        if (Accept(TokenKind.Assign)) {
            init = ParseExpr();
        } else if (isConst) {
            Fail(Current.Pos, $"constant '{name}' must have a value: expected '='");
        }
        Accept(TokenKind.Semi);
        return new ValueDecl(start, name, type, init, isPublic, isConst, _file);
    }

    // -------------------------------------------------------------- statements

    private BlockStmt ParseBlock() {
        var start = Current.Pos;
        Expect(TokenKind.LBrace, "'{'");
        var block = new BlockStmt(start);
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) Fail(Current.Pos, "expected '}' to close block, found end of file");
            block.Stmts.Add(ParseStmt());
        }
        Expect(TokenKind.RBrace, "'}'");
        return block;
    }

    private Stmt ParseStmt() {
        switch (Current.Kind) {
            case TokenKind.Var:
                return ParseLocalDecl(isConst: false);
            case TokenKind.Const:
                return ParseLocalDecl(isConst: true);
            case TokenKind.If:
                return ParseIf();
            case TokenKind.For:
                return ParseFor();
            case TokenKind.Return: {
                var pos = Advance().Pos;
                Expr? value = null;
                if (!Check(TokenKind.Semi) && !Check(TokenKind.RBrace)) value = ParseExpr();
                Accept(TokenKind.Semi);
                return new ReturnStmt(pos, value);
            }
            case TokenKind.Break: {
                var pos = Advance().Pos;
                Accept(TokenKind.Semi);
                return new BreakStmt(pos);
            }
            case TokenKind.Continue: {
                var pos = Advance().Pos;
                Accept(TokenKind.Semi);
                return new ContinueStmt(pos);
            }
            case TokenKind.LBrace:
                return ParseBlock();
            case TokenKind.Public:
            case TokenKind.Private:
                Fail(Current.Pos, "'public' and 'private' are only allowed on top-level declarations and class fields");
                break;
        }
        var stmt = ParseSimpleStmt();
        if (!Check(TokenKind.RBrace) && !Check(TokenKind.EOF)) {
            Expect(TokenKind.Semi, "';' or newline after statement");
        }
        return stmt;
    }

    private LocalVarDecl ParseLocalDecl(bool isConst) {
        var pos = Advance().Pos;
        string name = ExpectIdent(isConst ? "a constant name" : "a variable name");
        TypeRef? type = null;
        if (Check(TokenKind.Identifier)) type = ParseTypeRef($"for '{name}'");
        Expr? init = null;
        if (Accept(TokenKind.Assign)) {
            init = ParseExpr();
        } else if (isConst) {
            Fail(Current.Pos, $"constant '{name}' must have a value: expected '='");
        } else if (type == null) {
            Fail(Current.Pos, $"variable '{name}' needs a type or an initial value");
        }
        if (!Check(TokenKind.RBrace) && !Check(TokenKind.EOF)) Expect(TokenKind.Semi, "';' or newline after declaration");
        return new LocalVarDecl(pos, name, type, init, isConst);
    }

    private Stmt ParseSimpleStmt() {
        var pos = Current.Pos;
        var expr = ParseExpr();

        if (Check(TokenKind.Define)) {
            Advance();
            if (expr is not IdentExpr ident) {
                Fail(pos, "the left side of ':=' must be a single identifier");
            }
            var value = ParseExpr();
            return new ShortDeclStmt(pos, ((IdentExpr)expr).Name, value);
        }

        string? op = null;
        switch (Current.Kind) {
            case TokenKind.Assign: op = "="; break;
            case TokenKind.PlusAssign: op = "+="; break;
            case TokenKind.MinusAssign: op = "-="; break;
            case TokenKind.StarAssign: op = "*="; break;
            case TokenKind.SlashAssign: op = "/="; break;
        }
        if (op != null) {
            Advance();
            var value = ParseExpr();
            return new AssignStmt(pos, op, expr, value);
        }

        if (Check(TokenKind.PlusPlus)) {
            Advance();
            return new IncDecStmt(pos, expr, isIncrement: true);
        }
        if (Check(TokenKind.MinusMinus)) {
            Advance();
            return new IncDecStmt(pos, expr, isIncrement: false);
        }
        return new ExprStmt(pos, expr);
    }

    private IfStmt ParseIf() {
        var pos = Current.Pos;
        Expect(TokenKind.If, "'if'");
        var cond = ParseCondition();
        var then = ParseBlock();
        Stmt? @else = null;
        if (Check(TokenKind.Semi) && Peek(1).Kind == TokenKind.Else) {
            Fail(Peek(1).Pos, "'else' must be on the same line as the closing '}' of the if statement");
        }
        if (Accept(TokenKind.Else)) {
            @else = Check(TokenKind.If) ? ParseIf() : ParseBlock();
        }
        return new IfStmt(pos, cond, then, @else);
    }

    /// <summary>Parses an if/for header expression: class literals must be parenthesized here.</summary>
    private Expr ParseCondition() {
        bool saved = _noLiteral;
        _noLiteral = true;
        try {
            return ParseExpr();
        } finally {
            _noLiteral = saved;
        }
    }

    private ForStmt ParseFor() {
        var pos = Current.Pos;
        Expect(TokenKind.For, "'for'");

        if (Check(TokenKind.LBrace)) {
            var body = ParseBlock();
            return new ForStmt(pos, null, null, null, body);
        }

        bool saved = _noLiteral;
        _noLiteral = true;
        Stmt? init = null;
        Expr? cond = null;
        Stmt? post = null;
        try {
            if (!Check(TokenKind.Semi)) init = ParseSimpleStmt();
            if (Accept(TokenKind.Semi)) {
                if (!Check(TokenKind.Semi)) cond = ParseExpr();
                Expect(TokenKind.Semi, "';'");
                if (!Check(TokenKind.LBrace)) post = ParseSimpleStmt();
            } else {
                if (init is ExprStmt es) {
                    cond = es.Value;
                    init = null;
                } else {
                    Fail(Current.Pos, "expected ';' or '{' after the for loop initializer");
                }
            }
        } finally {
            _noLiteral = saved;
        }
        var loopBody = ParseBlock();
        return new ForStmt(pos, init, cond, post, loopBody);
    }

    // ------------------------------------------------------------- expressions

    private Expr ParseExpr() => ParseBinary(1);

    private static int Precedence(TokenKind kind) {
        switch (kind) {
            case TokenKind.OrOr: return 1;
            case TokenKind.AndAnd: return 2;
            case TokenKind.EqEq:
            case TokenKind.NotEq:
            case TokenKind.Lt:
            case TokenKind.Le:
            case TokenKind.Gt:
            case TokenKind.Ge: return 3;
            case TokenKind.Plus:
            case TokenKind.Minus: return 4;
            case TokenKind.Star:
            case TokenKind.Slash:
            case TokenKind.Percent: return 5;
            default: return 0;
        }
    }

    private Expr ParseBinary(int minPrecedence) {
        var left = ParseUnary();
        while (true) {
            int prec = Precedence(Current.Kind);
            if (prec == 0 || prec < minPrecedence) break;
            var opToken = Advance();
            var right = ParseBinary(prec + 1);
            left = new BinaryExpr(opToken.Pos, opToken.Text, left, right);
        }
        return left;
    }

    private Expr ParseUnary() {
        if (Check(TokenKind.Minus) || Check(TokenKind.Bang)) {
            var op = Advance();
            var operand = ParseUnary();
            return new UnaryExpr(op.Pos, op.Text, operand);
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix() {
        var expr = ParsePrimary();
        while (true) {
            if (Check(TokenKind.LBracket)) {
                var bracket = Advance();
                bool saved = _noLiteral;
                _noLiteral = false;
                Expr index;
                try {
                    index = ParseExpr();
                } finally {
                    _noLiteral = saved;
                }
                Expect(TokenKind.RBracket, "']'");
                expr = new IndexExpr(bracket.Pos, expr, index);
                continue;
            }
            if (Check(TokenKind.Dot)) {
                var dot = Advance();
                string name = ExpectIdent($"a field or method name after '.'");
                expr = new SelectorExpr(dot.Pos, expr, name);
                continue;
            }
            if (Check(TokenKind.LParen)) {
                var callPos = Current.Pos;
                var args = ParseArgs();
                expr = new CallExpr(callPos, expr, args);
                continue;
            }
            break;
        }
        return expr;
    }

    private List<Expr> ParseArgs() {
        var args = new List<Expr>();
        Expect(TokenKind.LParen, "'('");
        bool saved = _noLiteral;
        _noLiteral = false;
        try {
            if (!Check(TokenKind.RParen)) {
                while (true) {
                    args.Add(ParseExpr());
                    if (!Accept(TokenKind.Comma)) break;
                }
            }
        } finally {
            _noLiteral = saved;
        }
        Expect(TokenKind.RParen, "')'");
        return args;
    }

    private Expr ParsePrimary() {
        var token = Current;
        switch (token.Kind) {
            case TokenKind.Int:
                Advance();
                return new IntLit(token.Pos, long.Parse(token.Text, CultureInfo.InvariantCulture));

            case TokenKind.Float:
                Advance();
                return new FloatLit(token.Pos, double.Parse(token.Text, CultureInfo.InvariantCulture));

            case TokenKind.String:
                Advance();
                return new StringLit(token.Pos, token.Text);

            case TokenKind.True:
                Advance();
                return new BoolLit(token.Pos, true);

            case TokenKind.False:
                Advance();
                return new BoolLit(token.Pos, false);

            case TokenKind.Nil:
                Advance();
                return new NilLit(token.Pos);

            case TokenKind.Comptime: {
                Advance();
                if (!Check(TokenKind.LispForm)) {
                    Fail(Current.Pos, "'comptime' must be followed by a lisp form, e.g. comptime (cond ((== N 1) #t) (else #f))");
                }
                var form = Advance();
                return new ComptimeExpr(token.Pos, form.Text);
            }

            case TokenKind.Identifier: {
                if (!_noLiteral && Peek(1).Kind == TokenKind.LBrace) return ParseClassLiteral();
                if (!_noLiteral && Peek(1).Kind == TokenKind.LBracket && LooksLikeContainerLiteral()) {
                    return ParseContainerLiteral();
                }
                Advance();
                return new IdentExpr(token.Pos, token.Text);
            }

            case TokenKind.LParen: {
                Advance();
                bool saved = _noLiteral;
                _noLiteral = false;
                Expr inner;
                try {
                    inner = ParseExpr();
                } finally {
                    _noLiteral = saved;
                }
                Expect(TokenKind.RParen, "')'");
                return inner;
            }

            default:
                Fail(token.Pos, $"expected an expression, found {Describe(token)}");
                throw new ParseAbort();
        }
    }

    private ClassLitExpr ParseClassLiteral() {
        var token = Advance(); // class name
        Expect(TokenKind.LBrace, "'{'");
        var inits = new List<FieldInit>();
        bool saved = _noLiteral;
        _noLiteral = false;
        try {
            while (!Check(TokenKind.RBrace)) {
                var pos = Current.Pos;
                if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Colon) {
                    string fname = Advance().Text;
                    Advance(); // ':'
                    inits.Add(new FieldInit(pos, fname, ParseExpr()));
                } else {
                    inits.Add(new FieldInit(pos, null, ParseExpr()));
                }
                if (!Accept(TokenKind.Comma)) break;
            }
        } finally {
            _noLiteral = saved;
        }
        Expect(TokenKind.RBrace, "'}'");
        return new ClassLitExpr(token.Pos, token.Text, inits);
    }

    /// <summary>
    /// Decides whether <c>Ident [ ... ]</c> starts a container literal (<c>List[int64]{...}</c>)
    /// or is an identifier followed by an index expression (<c>xs[0]</c>): the token right after
    /// the matching ']' must be '{'. Same trick as Go's parenthesized composite literal rule.
    /// </summary>
    private bool LooksLikeContainerLiteral() {
        int depth = 0;
        for (int k = _i + 1; k < _tokens.Count; k++) {
            var kind = _tokens[k].Kind;
            if (kind == TokenKind.LBracket) {
                depth++;
            } else if (kind == TokenKind.RBracket) {
                depth--;
                if (depth == 0) {
                    return k + 1 < _tokens.Count && _tokens[k + 1].Kind == TokenKind.LBrace;
                }
            } else if (kind == TokenKind.EOF) {
                return false;
            }
        }
        return false;
    }

    private Expr ParseContainerLiteral() {
        var type = ParseTypeRef("of a container literal");
        if (type.Name != "List" && type.Name != "Map") {
            Fail(type.Pos, $"only 'List[T]' and 'Map[K, V]' can be built with a literal, not '{type.Name}'");
        }
        Expect(TokenKind.LBrace, "'{'");
        bool saved = _noLiteral;
        _noLiteral = false;
        try {
            if (type.Name == "List") {
                var items = new List<Expr>();
                while (!Check(TokenKind.RBrace)) {
                    items.Add(ParseExpr());
                    if (!Accept(TokenKind.Comma)) break;
                }
                Expect(TokenKind.RBrace, "'}'");
                return new ListLitExpr(type.Pos, type, items);
            }
            var entries = new List<MapEntry>();
            while (!Check(TokenKind.RBrace)) {
                var keyPos = Current.Pos;
                var key = ParseExpr();
                Expect(TokenKind.Colon, "':' after a map key");
                var value = ParseExpr();
                entries.Add(new MapEntry(keyPos, key, value));
                if (!Accept(TokenKind.Comma)) break;
            }
            Expect(TokenKind.RBrace, "'}'");
            return new MapLitExpr(type.Pos, type, entries);
        } finally {
            _noLiteral = saved;
        }
    }
}
