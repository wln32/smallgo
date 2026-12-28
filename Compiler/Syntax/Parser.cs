using System.Globalization;
using Knot.Diagnostics;

namespace Knot.Syntax;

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

    /// <summary>Package clause of the file being parsed (null when there is none).</summary>
    private string? _packageName;
    private SourcePos _packageNamePos;
    private readonly List<ImportDecl> _imports = new();

    private Parser(string file, List<Token> tokens, DiagnosticBag diags) {
        _file = file;
        _tokens = tokens;
        _diags = diags;
    }

    /// <summary>
    /// Parses a file. Errors are reported and recovered from at statement/declaration level, so a
    /// file with mistakes still yields a partial tree (what an editor needs).
    /// </summary>
    public static ParsedFile? Parse(string file, string source, DiagnosticBag diags) {
        var lexer = new Lexer(file, source, diags);
        var tokens = lexer.Tokenize();
        var parser = new Parser(file, tokens, diags);
        try {
            var program = parser.ParseProgram();
            var parsed = new ParsedFile(file, source, program) {
                PackageName = parser._packageName,
                PackageNamePos = parser._packageNamePos,
            };
            parsed.Imports.AddRange(parser._imports);
            return parsed;
        } catch (ParseAbort) {
            // only reached if recovery itself ran out of room; keep the file out of the pipeline
            return null;
        }
    }

    /// <summary>
    /// Skips tokens until the next plausible statement boundary: ';', '}', a statement keyword
    /// or end of file. Always consumes at least one token so a caller cannot spin.
    /// </summary>
    private void SyncToStatementStart() {
        if (!Check(TokenKind.EOF) && !Check(TokenKind.RBrace)) Advance();
        while (!Check(TokenKind.EOF) && !Check(TokenKind.RBrace)) {
            switch (Current.Kind) {
                case TokenKind.Semi:
                    Advance();
                    return;
                case TokenKind.Class:
                case TokenKind.Func:
                case TokenKind.Var:
                case TokenKind.Const:
                case TokenKind.If:
                case TokenKind.For:
                case TokenKind.Return:
                case TokenKind.Defer:
                case TokenKind.Break:
                case TokenKind.Continue:
                case TokenKind.Comptime:
                case TokenKind.Public:
                case TokenKind.Private:
                    return;
            }
            Advance();
        }
    }

    /// <summary>Skips tokens until the next top-level declaration keyword (or end of file).</summary>
    private void SyncToDeclarationStart() {
        if (!Check(TokenKind.EOF)) Advance();
        while (!Check(TokenKind.EOF)) {
            switch (Current.Kind) {
                case TokenKind.Class:
                case TokenKind.Func:
                case TokenKind.Var:
                case TokenKind.Const:
                case TokenKind.Comptime:
                case TokenKind.Public:
                case TokenKind.Private:
                    return;
            }
            Advance();
        }
    }

    // ---------------------------------------------------------------- plumbing

    private sealed class ParseAbort : Exception { }

    private Token Current => _tokens[_i];

    private Token Peek(int n) => _i + n < _tokens.Count ? _tokens[_i + n] : _tokens[_tokens.Count - 1];

    private Token Advance() {
        var token = _tokens[_i];
        if (_i < _tokens.Count - 1) _i++;
        return token;
    }

    private bool Check(TokenKind kind) => Current.Kind == kind;

    /// <summary>Stamps a node's end position with the start of the next (unconsumed) token.</summary>
    private T Finish<T>(T node) where T : Node {
        node.End = Current.Pos;
        return node;
    }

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
        // a function type: func(int64, string) bool  (no return type written means void)
        if (Check(TokenKind.Func)) {
            var funcToken = Advance();
            Expect(TokenKind.LParen, "'(' after 'func' in a function type");
            var parameters = new List<TypeRef>();
            if (!Check(TokenKind.RParen)) {
                while (true) {
                    parameters.Add(ParseTypeRef("of a function type parameter"));
                    if (!Accept(TokenKind.Comma)) break;
                }
            }
            Expect(TokenKind.RParen, "')' to close the parameters of a function type");
            // a return type only if a type actually follows: 'var f func();' has none
            TypeRef? returnType = null;
            if (Check(TokenKind.Identifier) || Check(TokenKind.LParen) || Check(TokenKind.Func)) {
                returnType = ParseTypeRef("of a function type result");
            }
            return TypeRef.Function(funcToken.Pos, parameters, returnType);
        }

        // C# style tuple type sugar: (int64, string) / (sum int64, rest int64)
        if (Check(TokenKind.LParen)) {
            var paren = Advance();
            var elements = new List<TypeRef>();
            var names = new List<string?>();
            if (!Check(TokenKind.RParen)) {
                while (true) {
                    var (name, type) = ParseTupleElement("in a tuple type");
                    names.Add(name);
                    elements.Add(type);
                    if (!Accept(TokenKind.Comma)) break;
                }
            }
            Expect(TokenKind.RParen, "')' to close the tuple type");
            if (elements.Count < 2) {
                Fail(paren.Pos, "a tuple type needs at least two elements, e.g. (int64, string)");
            }
            return new TypeRef(paren.Pos, "Tuple", elements, names);
        }

        if (!Check(TokenKind.Identifier)) {
            Fail(Current.Pos, $"expected a type {context}, found {Describe(Current)}");
        }
        var nameToken = Advance();
        string typeName = nameToken.Text;
        var typePos = nameToken.Pos;
        var qualifierPos = SourcePos.None;
        // 'shapes.Point': a type of another package, named through the package. The position is
        // the type name itself, so diagnostics and go-to-definition land on "Point".
        if (Check(TokenKind.Dot)) {
            Advance();
            var memberPos = Current.Pos;
            string member = ExpectIdent("a type name after '.'");
            typeName = $"{typeName}.{member}";
            typePos = memberPos;
            qualifierPos = nameToken.Pos;
        }
        var args = new List<TypeRef>();
        List<string?>? argNames = null;
        if (Check(TokenKind.LBracket)) {
            Advance();
            if (!Check(TokenKind.RBracket)) {
                while (true) {
                    if (typeName == "Tuple") {
                        // Tuple[sum int64, rest int64]: names are allowed for tuples only
                        var (elementName, elementType) = ParseTupleElement("in a tuple type");
                        argNames ??= new List<string?>();
                        while (argNames.Count < args.Count) argNames.Add(null);
                        argNames.Add(elementName);
                        args.Add(elementType);
                    } else {
                        args.Add(ParseTypeRef("as a type argument"));
                    }
                    if (!Accept(TokenKind.Comma)) break;
                }
            }
            Expect(TokenKind.RBracket, "']' to close the type arguments");
        }
        var result = new TypeRef(typePos, typeName, args) { QualifierPos = qualifierPos };
        if (argNames != null) {
            while (argNames.Count < args.Count) argNames.Add(null);
            result.ArgNames.AddRange(argNames);
        }
        return result;
    }

    /// <summary>Parses <c>Type</c> or <c>name Type</c> (the latter only when two identifiers follow).</summary>
    private (string? Name, TypeRef Type) ParseTupleElement(string context) {
        if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Identifier) {
            string elementName = Advance().Text;
            return (elementName, ParseTypeRef(context));
        }
        return (null, ParseTypeRef(context));
    }

    /// <summary>Parses <c>[T, U: bound, V: other?]</c> after a class or function name.</summary>
    private List<TypeParamDecl> ParseTypeParamList() {
        var typeParams = new List<TypeParamDecl>();
        if (!Accept(TokenKind.LBracket)) return typeParams;
        if (!Check(TokenKind.RBracket)) {
            while (true) {
                var pos = Current.Pos;
                if (!Check(TokenKind.Identifier)) {
                    Fail(Current.Pos, $"expected a type parameter name, found {Describe(Current)}");
                }
                string name = Advance().Text;
                string? bound = null;
                if (Accept(TokenKind.Colon)) {
                    if (!Check(TokenKind.Identifier)) {
                        Fail(Current.Pos, $"expected the name of a trait or a lisp constraint after '{name}:', found {Describe(Current)}");
                    }
                    // 'T: Shape', 'T: shapes.Shape' and 'T: Iterator[int64]' name a trait
                    // (possibly instantiated); anything else is a lisp predicate called with the
                    // type argument
                    var text = new System.Text.StringBuilder(Advance().Text);
                    while (true) {
                        if (Check(TokenKind.Dot)) {
                            Advance();
                            if (!Check(TokenKind.Identifier)) {
                                Fail(Current.Pos, $"expected a trait name after '{text}.' in the constraint of '{name}', found {Describe(Current)}");
                            }
                            text.Append('.').Append(Advance().Text);
                            continue;
                        }
                        // a lisp predicate is kebab-case ('T: ctype.list-of?'): '-' belongs to the
                        // name here, where it cannot be arithmetic
                        if (Check(TokenKind.Minus) && Peek(1).Kind == TokenKind.Identifier) {
                            Advance();
                            text.Append('-').Append(Advance().Text);
                            continue;
                        }
                        break;
                    }
                    if (Check(TokenKind.LBracket)) {
                        var traitArgs = ParseTypeArgList();
                        text.Append('[').Append(string.Join(", ", traitArgs.Select(a => a.ToString()))).Append(']');
                    }
                    bound = text.ToString();
                }
                typeParams.Add(new TypeParamDecl(pos, name, bound));
                if (!Accept(TokenKind.Comma)) break;
            }
        }
        Expect(TokenKind.RBracket, "']' to close the type parameter list");
        return typeParams;
    }

    /// <summary>
    /// Parses an optional <c>where (...)</c> tail. The condition is a single lisp form that sees
    /// every type parameter bound to its concrete type name.
    /// </summary>
    private ComptimeExpr? ParseWhereTail() {
        if (!Accept(TokenKind.Where)) return null;
        if (!Check(TokenKind.LispForm)) {
            Fail(Current.Pos,
                $"'where' must be followed by a lisp form, e.g. where (numeric? T), found {Describe(Current)}");
        }
        var form = Advance();
        return Finish(new ComptimeExpr(form.Pos, form.Text));
    }

    private bool ParseVisibility() {
        if (Accept(TokenKind.Public)) return true;
        Accept(TokenKind.Private);
        return false;
    }

    // ----------------------------------------------------------------- program

    private ProgramNode ParseProgram() {
        var program = new ProgramNode(Current.Pos);
        ParseHeader();
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.EOF)) break;
            var start = Current.Pos;
            try {
                ParseOneDeclaration(program, start);
            } catch (ParseAbort) {
                // the diagnostic is already reported; skip to the next declaration and carry on
                SyncToDeclarationStart();
            }
        }
        return program;
    }

    /// <summary>
    /// The optional file header: <c>package name</c> (at most once, must come first) followed by the
    /// <c>import</c> declarations. Both are file-level metadata, not declarations.
    /// </summary>
    private void ParseHeader() {
        while (Check(TokenKind.Semi)) Advance();
        if (Check(TokenKind.Package)) {
            Advance();
            _packageNamePos = Current.Pos;
            _packageName = ExpectIdent("a package name, e.g. 'package shapes'");
            while (Check(TokenKind.Semi)) Advance();
        }

        while (Check(TokenKind.Import)) {
            var start = Current.Pos;
            Advance();
            if (Check(TokenKind.LParen)) {
                Advance();
                while (true) {
                    while (Check(TokenKind.Semi)) Advance();
                    if (Check(TokenKind.RParen)) {
                        Advance();
                        break;
                    }
                    if (Check(TokenKind.EOF)) {
                        _diags.Error(Current.Pos, "expected ')' to close the import block, found end of file");
                        break;
                    }
                    // one bad line must not swallow the rest of the block
                    try {
                        ParseOneImport(start);
                    } catch (ParseAbort) {
                        SyncToStatementStart();
                    }
                }
            } else {
                try {
                    ParseOneImport(start);
                } catch (ParseAbort) {
                    SyncToStatementStart();
                }
            }
            while (Check(TokenKind.Semi)) Advance();
        }
    }

    /// <summary>One import: <c>"path"</c> or <c>alias "path"</c>.</summary>
    private void ParseOneImport(SourcePos start) {
        string? alias = null;
        var aliasPos = SourcePos.None;
        if (Check(TokenKind.Identifier)) {
            aliasPos = Current.Pos;
            alias = Advance().Text;
        }
        if (!Check(TokenKind.String)) {
            Fail(Current.Pos, $"expected an import path in double quotes, found {Describe(Current)}");
        }
        var path = Advance();
        if (path.Text.Length == 0) {
            _diags.Error(path.Pos, "an import path cannot be empty");
            return;
        }
        _imports.Add(new ImportDecl(start, path.Text, alias) { PathPos = path.Pos, AliasPos = aliasPos });
    }

    private void ParseOneDeclaration(ProgramNode program, SourcePos start) {
        {
            bool isPublic = ParseVisibility();
            if (Check(TokenKind.Class)) {
                program.Decls.Add(ParseClass(start, isPublic));
            } else if (Check(TokenKind.Trait)) {
                program.Decls.Add(ParseTrait(start, isPublic));
            } else if (Check(TokenKind.Impl)) {
                if (isPublic) Fail(start, "an impl block has no visibility of its own: mark the trait or the methods");
                program.Decls.Add(ParseImpl(start));
            } else if (Check(TokenKind.Func)) {
                program.Decls.Add(ParseFunc(start, isPublic));
            } else if (Check(TokenKind.Var)) {
                program.Decls.Add(ParseValueDecl(start, isPublic, isConst: false));
            } else if (Check(TokenKind.Const)) {
                program.Decls.Add(ParseValueDecl(start, isPublic, isConst: true));
            } else if (Check(TokenKind.Extern)) {
                program.Decls.Add(ParseExtern(start, isPublic));
            } else if (Check(TokenKind.Comptime)) {
                Advance();
                if (!Check(TokenKind.LispForm)) {
                    Fail(Current.Pos, "'comptime' must be followed by a lisp form, e.g. comptime (define (f x) x)");
                }
                var form = Advance();
                var comptimeForm = Finish(new ComptimeExpr(start, form.Text));
                program.Decls.Add(Finish(new TopLevelComptime(comptimeForm)));
            } else if (Check(TokenKind.Package)) {
                Fail(Current.Pos, "'package' must be the first declaration in a file");
            } else if (Check(TokenKind.Import)) {
                Fail(Current.Pos, "'import' must come before the other declarations");
            } else {
                Fail(Current.Pos, $"expected 'class', 'trait', 'impl', 'func', 'var' or 'const', found {Describe(Current)}");
            }
        }
    }

    /// <summary>
    /// <c>extern func sqrt(x float64) float64</c>, or with a different C symbol name:
    /// <c>extern func c_abs(x int64) int64 as "abs"</c>. There is no body - the declaration says what
    /// C provides, and the native build links it.
    /// </summary>
    private ExternFuncDecl ParseExtern(SourcePos start, bool isPublic) {
        Expect(TokenKind.Extern, "'extern'");
        if (!Check(TokenKind.Func)) {
            Fail(Current.Pos, $"expected 'func' after 'extern', found {Describe(Current)}");
        } else {
            Advance();
        }
        var namePos = Current.Pos;
        string name = ExpectIdent("a function name");
        if (Check(TokenKind.LBracket)) {
            Fail(Current.Pos, "an extern function cannot have type parameters: C has no generics");
        }
        var parameters = ParseParamList();
        TypeRef? returnType = null;
        if (!Check(TokenKind.Semi) && !Check(TokenKind.RBrace) && !Check(TokenKind.EOF) && !CheckAs()) {
            returnType = ParseTypeRef($"for the result of '{name}'");
        }
        string cName = name;
        if (CheckAs()) {
            Advance();                                  // 'as' is contextual: only here does it mean anything
            if (!Check(TokenKind.String)) {
                Fail(Current.Pos, $"expected a C symbol name in quotes after 'as', found {Describe(Current)}");
            } else {
                cName = Advance().Text;
            }
        }
        if (Check(TokenKind.LBrace)) {
            Fail(Current.Pos, $"an extern function has no body: '{name}' is provided by C");
            ParseBlock();
        }
        Accept(TokenKind.Semi);
        return Finish(new ExternFuncDecl(start, name, parameters, returnType, cName, isPublic, _file) {
            NamePos = namePos,
        });
    }

    /// <summary><c>as</c> is not a keyword: it only means something after an extern function.</summary>
    private bool CheckAs() => Check(TokenKind.Identifier) && Current.Text == "as";

    private ClassDecl ParseClass(SourcePos start, bool isPublic) {
        Expect(TokenKind.Class, "'class'");
        var classNamePos = Current.Pos;
        string name = ExpectIdent("a class name");
        var decl = new ClassDecl(start, name, isPublic, _file) { NamePos = classNamePos };
        decl.TypeParams = ParseTypeParamList();
        decl.Where = ParseWhereTail();
        Expect(TokenKind.LBrace, "'{'");
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) {
                _diags.Error(Current.Pos, $"expected '}}' to close class '{name}', found end of file");
                break;
            }
            var fpos = Current.Pos;
            bool fieldPublic = ParseVisibility();

            // 'index(…)' is the class's indexer: the one member that is not a name
            if (IsIndexerStart()) {
                ParseIndexer(decl, fpos, fieldPublic);
                Accept(TokenKind.Semi);
                continue;
            }

            var fieldNamePos = Current.Pos;
            string fieldName = ExpectIdent("a property name");
            if (Check(TokenKind.LParen)) {
                Fail(Current.Pos, "methods must be declared at the top level as 'func (receiver Class) Name(...)'");
            }
            var fieldType = ParseTypeRef($"for property '{fieldName}'");
            decl.Properties.Add(ParsePropertyBody(fpos, fieldName, fieldType, fieldPublic, fieldNamePos));
            Accept(TokenKind.Semi);
        }
        Expect(TokenKind.RBrace, "'}'");
        return Finish(decl);
    }

    /// <summary>
    /// True at <c>index ( … )</c>: an identifier called <c>index</c> followed by a parenthesis. A
    /// property named <c>index</c> would be followed by its type, so the two never clash.
    /// </summary>
    private bool IsIndexerStart() =>
        Check(TokenKind.Identifier) && Current.Text == "index" && Peek(1).Kind == TokenKind.LParen;

    /// <summary><c>index(i int64) int64 { get { … } set { … } }</c></summary>
    private void ParseIndexer(ClassDecl decl, SourcePos start, bool isPublic) {
        var namePos = Current.Pos;
        Advance();                                  // 'index'
        var parameters = ParseParamList();
        if (parameters.Count == 0) {
            Fail(start, "'index' needs at least one index parameter, e.g. index(i int64) int64");
        }
        var valueType = ParseTypeRef("for the value the indexer reads");
        // a second indexer is an error, but the class is still the class it was: report it and
        // read the rest of the declaration so nothing below it loses its parse
        bool duplicate = decl.Indexer != null;
        if (duplicate) _diags.Error(start, $"class '{decl.Name}' already has an indexer");

        var indexer = new IndexerDecl(start, valueType, isPublic) { NamePos = namePos };
        indexer.Params.AddRange(parameters);
        var (hasGetter, getter, hasSetter, setter) = ParseAccessors("the indexer", start, allowAuto: false);
        indexer.HasGetter = hasGetter;
        indexer.Getter = getter;
        indexer.HasSetter = hasSetter;
        indexer.Setter = setter;
        if (!duplicate) decl.Indexer = indexer;
    }

    /// <summary>
    /// The tail of a property declaration: nothing (an auto-property with 'get' and 'set'), or a
    /// <c>{ get … set … }</c> block whose accessors are either <c>;</c> (generated) or a body.
    /// </summary>
    private PropertyDecl ParsePropertyBody(SourcePos start, string name, TypeRef type, bool isPublic, SourcePos namePos) {
        var property = new PropertyDecl(start, name, type, isPublic) { NamePos = namePos };
        if (!Check(TokenKind.LBrace)) {
            // 'public x int64': an auto-property, readable and writable
            property.HasGetter = true;
            property.HasSetter = true;
            return property;
        }

        var (hasGetter, getter, hasSetter, setter) = ParseAccessors($"property '{name}'", start, allowAuto: true);
        property.HasGetter = hasGetter;
        property.Getter = getter;
        property.HasSetter = hasSetter;
        property.Setter = setter;
        return property;
    }

    /// <summary>
    /// The <c>{ get … set … }</c> block of a property or an indexer. An accessor is either
    /// <c>get;</c> (generated) or <c>get { … }</c>; mixing the two in one declaration is an error,
    /// and only a property can be automatic (an indexer has nothing to generate from).
    /// </summary>
    private (bool HasGetter, BlockStmt? Getter, bool HasSetter, BlockStmt? Setter) ParseAccessors(
        string what, SourcePos start, bool allowAuto) {
        Expect(TokenKind.LBrace, "'{'");
        bool hasGetter = false, hasSetter = false;
        BlockStmt? getter = null, setter = null;
        bool bodySeen = false;
        bool autoSeen = false;

        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) {
                Fail(Current.Pos, $"expected '}}' to close {what}, found end of file");
            }

            var accessorPos = Current.Pos;
            if (!Check(TokenKind.Identifier)) {
                Fail(Current.Pos, $"expected 'get' or 'set' in {what}, found {Describe(Current)}");
            }
            string accessor = Advance().Text;
            if (accessor is not ("get" or "set")) {
                Fail(accessorPos, $"expected 'get' or 'set' in {what}, found '{accessor}'");
            }

            bool generated = Accept(TokenKind.Semi);
            BlockStmt? body = null;
            if (!generated) {
                if (!Check(TokenKind.LBrace)) {
                    Fail(Current.Pos, $"expected '{{' or ';' after '{accessor}', found {Describe(Current)}");
                }
                body = ParseBlock();
            }
            // the accessors of one declaration are read to the end even when they are wrong: the
            // first 'get' and the first 'set' are kept, the rest are reported and dropped
            if (generated && !allowAuto) {
                _diags.Error(accessorPos, $"{what} cannot be automatic: write a '{accessor} {{ … }}' body");
            }

            // an auto accessor and a written one cannot be mixed (same rule as C#)
            if (generated && bodySeen) {
                _diags.Error(accessorPos, $"{what} mixes ';' and a body: an auto-property cannot have a hand-written accessor");
            }
            if (!generated && autoSeen) {
                _diags.Error(accessorPos, $"{what} mixes ';' and a body: an auto-property cannot have a hand-written accessor");
            }
            if (generated) autoSeen = true; else bodySeen = true;

            if (accessor == "get") {
                if (hasGetter) {
                    _diags.Error(accessorPos, $"{what} already has a 'get'");
                    continue;
                }
                hasGetter = true;
                getter = body;
            } else {
                if (hasSetter) {
                    _diags.Error(accessorPos, $"{what} already has a 'set'");
                    continue;
                }
                hasSetter = true;
                setter = body;
            }
        }
        Expect(TokenKind.RBrace, $"'}}' to close {what}");

        if (!hasGetter && !hasSetter) {
            // an empty block is an error, and the property still gets both accesses so that the
            // declarations after it keep working (an editor should not go dark over one '{}')
            _diags.Error(start, $"{what} needs a 'get' or a 'set' accessor");
            hasGetter = true;
            hasSetter = true;
        }
        return (hasGetter, getter, hasSetter, setter);
    }

    /// <summary><c>trait Shape { func area() float64; func name() string { … } }</c></summary>
    private TraitDecl ParseTrait(SourcePos start, bool isPublic) {
        Expect(TokenKind.Trait, "'trait'");
        var namePos = Current.Pos;
        string name = ExpectIdent("a trait name");
        var decl = new TraitDecl(start, name, isPublic, _file) { NamePos = namePos };
        // 'trait Iterator[T]': the same optional parameter list a class can have
        decl.TypeParams = ParseTypeParamList();
        // 'trait Both: Base, Named { … }': the traits a class must implement as well
        if (Accept(TokenKind.Colon)) {
            while (true) {
                decl.Supertraits.Add(ParseTypeRef($"for a trait that '{name}' builds on"));
                if (!Accept(TokenKind.Comma)) break;
            }
        }
        Expect(TokenKind.LBrace, "'{'");
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) {
                Fail(Current.Pos, $"expected '}}' to close trait '{name}', found end of file");
            }
            if (!Check(TokenKind.Func)) {
                Fail(Current.Pos, $"expected 'func' inside trait '{name}', found {Describe(Current)}");
            }
            Advance();                                  // 'func'
            var methodPos = Current.Pos;
            string methodName = ExpectIdent("a method name");
            if (Check(TokenKind.LBracket)) {
                Fail(Current.Pos, "a trait method cannot have type parameters");
            }
            var parameters = ParseParamList();
            TypeRef? returnType = null;
            if (!Check(TokenKind.LBrace) && !Check(TokenKind.Semi) && !Check(TokenKind.RBrace)) {
                returnType = ParseTypeRef("or '{' to start the default body");
            }
            BlockStmt? body = null;
            if (Check(TokenKind.LBrace)) body = ParseBlock();
            Accept(TokenKind.Semi);
            decl.Methods.Add(new TraitMethodDecl(methodPos, methodName, parameters, returnType, body) { NamePos = methodPos });
        }
        Expect(TokenKind.RBrace, "'}' to close the trait");
        return Finish(decl);
    }

    /// <summary>
    /// <c>impl Shape for Circle { func area() float64 { … } }</c>, and the inherent form
    /// <c>impl Circle { static func new() Circle { … } }</c> that adds constructors and factories to a
    /// class without promising a trait. A member may say <c>public</c> (visible to other packages)
    /// and <c>static</c> (no receiver: called as <c>Circle.new(...)</c>).
    /// </summary>
    /// <summary>
    /// True for a name that can only be a type parameter: not one of the builtin type names. Used
    /// to tell 'impl List[T]' (a block that declares its own parameters) from 'impl List[int64]'
    /// (which would be naming one instance).
    /// </summary>
    private static bool IsTypeParameterName(string name) =>
        name.Length > 0 && !char.IsLower(name[0]) &&
        name is not ("int64" or "int32" or "float64" or "bool" or "string" or "List" or "Map" or "Nullable" or "Tuple");

    private ImplDecl ParseImpl(SourcePos start) {
        Expect(TokenKind.Impl, "'impl'");
        var head = ParseTypeRef("for the trait or class being implemented");
        TypeRef? trait = null;
        TypeRef receiver;
        if (Check(TokenKind.For)) {
            Advance();
            trait = head;                          // 'impl Iterator[int64] for C': type arguments are the trait's
            receiver = ParseTypeRef("for the class that implements the trait");
            // 'impl Iterator[U] for WhereIter[U]' declares its own type parameters through the
            // receiver, the same way 'impl List[T]' does. A concrete instance like Box[int64] is
            // still not an impl target.
            bool genericReceiver = receiver.Args.Count > 0 &&
                receiver.Args.All(arg => arg.Args.Count == 0 && IsTypeParameterName(arg.Name));
            if (receiver.Args.Count > 0 && !genericReceiver) {
                Fail(receiver.Pos, "impls are for classes only (not for a generic instance like Box[int64])");
            }
        } else {
            // 'impl Circle { … }': no trait, just the class - and a class template cannot be
            // extended this way (its instances are what would need the methods). Type arguments
            // are allowed when they are plain names: 'impl List[T] { … }' declares the parameters
            // its methods work for rather than naming one instance, so 'impl Box[int64]' stays a
            // mistake.
            bool named = head.Args.Count > 0 && head.Args.All(arg => arg.Args.Count == 0 && IsTypeParameterName(arg.Name));
            if (head.Args.Count > 0 && !named) {
                Fail(head.Pos, "an impl block is for a plain class or a builtin container (impl List[T]), not a generic instance like Box[int64]");
            }
            receiver = head;
        }
        var decl = new ImplDecl(start, trait, receiver, _file);
        foreach (var arg in receiver.Args) {
            if (!decl.TypeParams.Any(p => p.Name == arg.Name)) {
                decl.TypeParams.Add(new TypeParamDecl(arg.Pos, arg.Name));
            }
        }
        Expect(TokenKind.LBrace, "'{'");
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) {
                Fail(Current.Pos, $"expected '}}' to close the impl block of '{receiver}', found end of file");
            }
            bool memberPublic = false;
            bool memberStatic = false;
            while (true) {
                if (Check(TokenKind.Public)) {
                    Advance();
                    memberPublic = true;
                    continue;
                }
                if (Check(TokenKind.Private)) {
                    Advance();
                    continue;
                }
                if (Check(TokenKind.Static)) {
                    Advance();
                    memberStatic = true;
                    continue;
                }
                break;
            }
            if (!Check(TokenKind.Func)) {
                Fail(Current.Pos, $"expected 'func' in the impl block of '{receiver}', found {Describe(Current)}");
            }
            var methodStart = Current.Pos;
            var method = ParseFunc(methodStart, memberPublic);
            if (method.Receiver != null) {
                Fail(method.Receiver.Pos,
                    "an impl method takes its receiver from the impl block: write 'func area() float64 { … }' and use 'this'");
            }
            // A method may declare type parameters of its own ('func Map[U](f func(T) U) U'), on a
            // class or in an 'impl Class' block. A trait's methods cannot: the trait's call is a
            // virtual one, and a virtual function cannot be a template.
            if (method.TypeParams.Count > 0 && trait != null) {
                Fail(method.Pos, "a trait method cannot have type parameters");
            }
            if (memberStatic) {
                if (trait != null) {
                    Fail(methodStart, "a trait impl method has a receiver: 'static' belongs to an 'impl Class' block");
                }
                method.IsStatic = true;
            }
            decl.Methods.Add(method);
            Accept(TokenKind.Semi);
        }
        Expect(TokenKind.RBrace, "'}' to close the impl block");
        return Finish(decl);
    }

    private FuncDecl ParseFunc(SourcePos start, bool isPublic) {
        Expect(TokenKind.Func, "'func'");
        Param? receiver = null;
        if (Check(TokenKind.LParen)) {
            var rpos = Current.Pos;
            Expect(TokenKind.LParen, "'('");
            var receiverNamePos = Current.Pos;
            string rname = ExpectIdent("a receiver name");
            var rtype = ParseTypeRef($"for the receiver '{rname}'");
            Expect(TokenKind.RParen, "')'");
            receiver = new Param(rpos, rname, rtype) { NamePos = receiverNamePos };
        }
        var funcNamePos = Current.Pos;
        string name = ExpectIdent(receiver == null ? "a function name" : "a method name");
        // 'func (b Box[T]) Map[U](f func(T) U) U': a method may declare type parameters of its own,
        // which are the class's first and its own after them (see RegisterGenericMethod)
        var typeParams = ParseTypeParamList();
        var parameters = ParseParamList();
        TypeRef? returnType = null;
        if (!Check(TokenKind.LBrace) && !Check(TokenKind.Semi) && !Check(TokenKind.EOF) && !Check(TokenKind.Where)) {
            returnType = ParseTypeRef("or '{' to start the function body");
        }
        var where = ParseWhereTail();
        var body = ParseBlock();
        var decl = new FuncDecl(start, name, isPublic, _file, receiver, parameters, returnType, body) { NamePos = funcNamePos };
        decl.TypeParams = typeParams;
        decl.Where = where;
        return Finish(decl);
    }

    /// <summary>
    /// A function literal: <c>func(x int64) int64 { return x * 2 }</c>. It captures whatever it
    /// uses from the enclosing scope (by reference) and is a value of the matching function type;
    /// no return type written means void.
    /// </summary>
    private Expr ParseFuncLiteral() {
        var start = Advance();                       // 'func'
        var parameters = ParseParamList();
        TypeRef? returnType = null;
        if (Check(TokenKind.Identifier) || Check(TokenKind.Func) || Check(TokenKind.LParen)) {
            returnType = ParseTypeRef("of a function literal result");
        }
        if (!Check(TokenKind.LBrace)) {
            Fail(Current.Pos, $"expected '{{' to start the body of a function literal, found {Describe(Current)}");
        }
        var body = ParseBlock();
        return Finish(new FuncLitExpr(start.Pos, parameters, returnType, body));
    }
    private List<Param> ParseParamList() {
        var parameters = new List<Param>();
        Expect(TokenKind.LParen, "'('");
        if (!Check(TokenKind.RParen)) {
            while (true) {
                var ppos = Current.Pos;
                var paramNamePos = Current.Pos;
                string pname = ExpectIdent("a parameter name");
                var ptype = ParseTypeRef($"for parameter '{pname}'");
                parameters.Add(new Param(ppos, pname, ptype) { NamePos = paramNamePos });
                if (!Accept(TokenKind.Comma)) break;
            }
        }
        Expect(TokenKind.RParen, "')'");
        return parameters;
    }

    private ValueDecl ParseValueDecl(SourcePos start, bool isPublic, bool isConst) {
        Expect(isConst ? TokenKind.Const : TokenKind.Var, isConst ? "'const'" : "'var'");
        var valueNamePos = Current.Pos;
        string name = ExpectIdent(isConst ? "a constant name" : "a variable name");
        TypeRef? type = null;
        // a type is written here unless '=' comes first; 'func(...)' and '(a, b)' are types too
        if (Check(TokenKind.Identifier) || Check(TokenKind.Func) || Check(TokenKind.LParen)) type = ParseTypeRef($"for '{name}'");
        Expr? init = null;
        if (Accept(TokenKind.Assign)) {
            init = ParseExpr();
        } else if (isConst) {
            Fail(Current.Pos, $"constant '{name}' must have a value: expected '='");
        }
        Accept(TokenKind.Semi);
        return new ValueDecl(start, name, type, init, isPublic, isConst, _file) { NamePos = valueNamePos };
    }

    // -------------------------------------------------------------- statements

    private BlockStmt ParseBlock() {
        var start = Current.Pos;
        Expect(TokenKind.LBrace, "'{'");
        var block = new BlockStmt(start);
        while (true) {
            while (Check(TokenKind.Semi)) Advance();
            if (Check(TokenKind.RBrace)) break;
            if (Check(TokenKind.EOF)) {
                _diags.Error(Current.Pos, "expected '}' to close block, found end of file");
                break;
            }
            block.Stmts.Add(ParseStmt());
        }
        Expect(TokenKind.RBrace, "'}'");
        return Finish(block);
    }

    private Stmt ParseStmt() {
        var startPos = Current.Pos;
        try {
            return ParseStmtCore();
        } catch (ParseAbort) {
            // the diagnostic is already reported: skip the broken statement and keep going
            SyncToStatementStart();
            return new ErrorStmt(startPos);
        }
    }

    private Stmt ParseStmtCore() {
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
                var values = new List<Expr>();
                if (!Check(TokenKind.Semi) && !Check(TokenKind.RBrace)) {
                    values.Add(ParseExpr());
                    // 'return a, b' returns a tuple whose type comes from the declared return type
                    while (Accept(TokenKind.Comma)) values.Add(ParseExpr());
                }
                Accept(TokenKind.Semi);
                return new ReturnStmt(pos, values);
            }

            case TokenKind.Defer: {
                var pos = Advance().Pos;
                var call = ParseExpr();
                if (call is not CallExpr deferCall) {
                    Fail(pos, "'defer' needs a call, e.g. 'defer close(f)'");
                    Accept(TokenKind.Semi);
                    return new DeferStmt(pos, new CallExpr(pos, new ErrorExpr(pos), new List<Expr>()));
                }
                Accept(TokenKind.Semi);
                return new DeferStmt(pos, deferCall);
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
        var localNamePos = Current.Pos;
        string name = ExpectIdent(isConst ? "a constant name" : "a variable name");
        TypeRef? type = null;
        // a type is written here unless '=' comes first; 'func(...)' and '(a, b)' are types too
        if (Check(TokenKind.Identifier) || Check(TokenKind.Func) || Check(TokenKind.LParen)) type = ParseTypeRef($"for '{name}'");
        Expr? init = null;
        if (Accept(TokenKind.Assign)) {
            init = ParseExpr();
        } else if (isConst) {
            Fail(Current.Pos, $"constant '{name}' must have a value: expected '='");
        } else if (type == null) {
            Fail(Current.Pos, $"variable '{name}' needs a type or an initial value");
        }
        if (!Check(TokenKind.RBrace) && !Check(TokenKind.EOF)) Expect(TokenKind.Semi, "';' or newline after declaration");
        return new LocalVarDecl(pos, name, type, init, isConst) { NamePos = localNamePos };
    }

    private Stmt ParseSimpleStmt() {
        var pos = Current.Pos;

        // tuple deconstruction: 'a, b := expr' or 'a, b = expr' (two or more plain names)
        if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Comma && LooksLikeTupleAssign()) {
            var names = new List<string>();
            var namePositions = new List<SourcePos>();
            while (true) {
                namePositions.Add(Current.Pos);
                names.Add(ExpectIdent("a variable name in a tuple assignment"));
                if (!Accept(TokenKind.Comma)) break;
            }
            bool isDefine = Check(TokenKind.Define);
            if (!isDefine && !Check(TokenKind.Assign)) {
                Fail(Current.Pos, $"expected ':=' or '=' after the names of a tuple assignment, found {Describe(Current)}");
            }
            Advance();
            var tupleValue = ParseExpr();
            var multi = new MultiAssignStmt(pos, names, isDefine, tupleValue);
            multi.NamePositions.AddRange(namePositions);
            return multi;
        }

        var expr = ParseExpr();

        if (Check(TokenKind.Define)) {
            Advance();
            if (expr is not IdentExpr ident) {
                Fail(pos, "the left side of ':=' must be a single identifier");
                throw new ParseAbort();
            }
            var value = ParseExpr();
            return new ShortDeclStmt(pos, ident.Name, value) { NamePos = ident.Pos };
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

    /// <summary>
    /// Parses the tail of a <c>for ... range</c> statement: the subject expression and the body.
    /// The subject is parsed in a no-composite-literal context, so <c>for range xs {</c> works.
    /// </summary>
    private ForRangeStmt ParseForRange(SourcePos pos, string? keyName, string? valueName) {
        bool saved = _noLiteral;
        _noLiteral = true;
        Expr subject;
        try {
            subject = ParseExpr();
        } finally {
            _noLiteral = saved;
        }
        var body = ParseBlock();
        return new ForRangeStmt(pos, keyName, valueName, subject, body);
    }

    /// <summary>Parses an if/for header expression: class literals must be parenthesized here.</summary>
    private Expr ParseCondition() {        bool saved = _noLiteral;
        _noLiteral = true;
        try {
            return ParseExpr();
        } finally {
            _noLiteral = saved;
        }
    }

    private Stmt ParseFor() {
        var pos = Current.Pos;
        Expect(TokenKind.For, "'for'");

        // 'for ... range xs { }': three shapes, decided by a short lookahead
        if (Check(TokenKind.Range)) {
            Advance();
            return ParseForRange(pos, null, null);
        }
        if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Define && Peek(2).Kind == TokenKind.Range) {
            var keyPos = Current.Pos;
            string keyName = Advance().Text;
            Advance(); // ':='
            Advance(); // 'range'
            var single = ParseForRange(pos, keyName, null);
            single.KeyPos = keyPos;
            return single;
        }
        if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Comma &&
            Peek(2).Kind == TokenKind.Identifier && Peek(3).Kind == TokenKind.Define &&
            Peek(4).Kind == TokenKind.Range) {
            var keyPos = Current.Pos;
            string keyName = Advance().Text;
            Advance(); // ','
            var valuePos = Current.Pos;
            string valueName = Advance().Text;
            Advance(); // ':='
            Advance(); // 'range'
            var pair = ParseForRange(pos, keyName, valueName);
            pair.KeyPos = keyPos;
            pair.ValuePos = valuePos;
            return pair;
        }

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

    private Expr ParseExpr() => ParseCoalesce();

    /// <summary>
    /// <c>??</c> binds looser than every binary operator, so <c>a ?? b + 1</c> is <c>a ?? (b + 1)</c>
    /// (same as C#). It is right associative.
    /// </summary>
    private Expr ParseCoalesce() {
        var left = ParseBinary(1);
        if (!Check(TokenKind.QuestionQuestion)) return left;
        var op = Advance();
        var right = ParseCoalesce();
        return Finish(new BinaryExpr(op.Pos, "??", left, right));
    }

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
            // 'x is T' sits at comparison precedence (3) but its right side is a *type*, not an
            // expression, so it cannot go through the operator table
            if (Check(TokenKind.Is) && minPrecedence <= 3) {
                var opToken = Advance();
                var type = ParseTypeRef("after 'is'");
                left = Finish(new IsExpr(opToken.Pos, left, type));
                continue;
            }
            int prec = Precedence(Current.Kind);
            if (prec == 0 || prec < minPrecedence) break;
            var opToken2 = Advance();
            var right = ParseBinary(prec + 1);
            left = Finish(new BinaryExpr(opToken2.Pos, opToken2.Text, left, right));
        }
        return left;
    }

    private Expr ParseUnary() {
        if (Check(TokenKind.Minus) || Check(TokenKind.Bang)) {
            var op = Advance();
            var operand = ParseUnary();
            return Finish(new UnaryExpr(op.Pos, op.Text, operand));
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix() {
        var expr = Finish(ParsePrimary());
        while (true) {
            // generic function call with explicit type arguments: First[int64](xs, 0).
            // A qualified call (shapes.First[int64](xs, 0)) arrives here as a selector.
            //
            // 'fns[i](x)' is followed by '(' too, and '[i]' reads like a type list just as well as
            // '[int64]' does - the parser cannot tell a generic function's name from a variable's.
            // So only the brackets that can ONLY be a type list (they hold 'func', '(' or ',') are
            // taken here; every other one stays an index expression and the checker, which knows
            // what the name is, turns it back into type arguments when it has to.
            if (Check(TokenKind.LBracket) && (expr is IdentExpr || expr is SelectorExpr) &&
                BracketFollowedBy(_i, TokenKind.LParen) && LooksLikeTypeArgList(_i) && BracketReadsOnlyAsTypes(_i)) {
                var pos = Current.Pos;
                var typeArgs = ParseTypeArgList();
                var callArgs = ParseArgs();
                expr = Finish(new CallExpr(pos, expr, callArgs) { TypeArgs = typeArgs });
                continue;
            }
            if (Check(TokenKind.LBracket)) {
                var bracket = Advance();
                bool saved = _noLiteral;
                _noLiteral = false;
                try {
                    // 's[from:to]': a substring in byte offsets. Either side may be left out -
                    // s[:3], s[2:] and s[:] mean 0 and len(s) - so a ':' right after the bracket
                    // starts a slice whose start is 0.
                    Expr? from = Check(TokenKind.Colon) ? null : ParseExpr();
                    if (Check(TokenKind.Colon)) {
                        Advance();
                        Expr? to = Check(TokenKind.RBracket) ? null : ParseExpr();
                        Expect(TokenKind.RBracket, "']'");
                        expr = Finish(new SliceExpr(bracket.Pos, expr, from, to));
                        continue;
                    }
                    // a list or a map has one index; a class indexer may take several: g[row, col]
                    var indices = new List<Expr> { from! };
                    while (Accept(TokenKind.Comma)) indices.Add(ParseExpr());
                    Expect(TokenKind.RBracket, "']'");
                    var indexExpr = new IndexExpr(bracket.Pos, expr, indices[0]);
                    for (int i = 1; i < indices.Count; i++) indexExpr.Indices.Add(indices[i]);
                    expr = Finish(indexExpr);
                } finally {
                    _noLiteral = saved;
                }
                continue;
            }
            if (Check(TokenKind.Dot) || Check(TokenKind.QuestionDot)) {
                bool nullSafe = Check(TokenKind.QuestionDot);
                var dot = Advance();
                var memberPos = Current.Pos;
                if (!Check(TokenKind.Identifier)) {
                    // 'x.' with the name still being typed: the missing name is reported, but the
                    // selector stays in the tree with an empty name, so the expression before the
                    // dot keeps its type and an editor can list what may follow (see CheckSelector)
                    _diags.Error(memberPos, $"expected {(nullSafe ? "a field or method name after '?.'" : "a field or method name after '.'")}, found {Describe(Current)}");
                    expr = Finish(new SelectorExpr(dot.Pos, expr, "", nullSafe) { NamePos = memberPos });
                    continue;
                }
                string name = Advance().Text;
                expr = Finish(new SelectorExpr(dot.Pos, expr, name, nullSafe) { NamePos = memberPos });
                continue;
            }
            if (Check(TokenKind.LParen)) {
                var callPos = Current.Pos;
                var args = ParseArgs();
                expr = Finish(new CallExpr(callPos, expr, args));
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
            // a function literal: func(x int64) int64 { return x * 2 }
            case TokenKind.Func:
                return ParseFuncLiteral();

            // Every primary expression records where it ends: a '?' in the editor asks 'what type
            // is the expression before this dot', and an expression with no end cannot be the answer.
            case TokenKind.Int:
                Advance();
                return Finish(new IntLit(token.Pos, long.Parse(token.Text, CultureInfo.InvariantCulture)));

            case TokenKind.Float:
                Advance();
                return Finish(new FloatLit(token.Pos, double.Parse(token.Text, CultureInfo.InvariantCulture)));

            case TokenKind.String:
                Advance();
                return Finish(new StringLit(token.Pos, token.Text));

            case TokenKind.Rune:
                Advance();
                return Finish(new RuneLit(token.Pos, int.Parse(token.Text, CultureInfo.InvariantCulture)));

            case TokenKind.True:
                Advance();
                return Finish(new BoolLit(token.Pos, true));

            case TokenKind.False:
                Advance();
                return new BoolLit(token.Pos, false);

            case TokenKind.Nil:
                Advance();
                return Finish(new NilLit(token.Pos));

            case TokenKind.Comptime: {
                Advance();
                if (!Check(TokenKind.LispForm)) {
                    Fail(Current.Pos, "'comptime' must be followed by a lisp form, e.g. comptime (cond ((== N 1) #t) (else #f))");
                }
                var form = Advance();
                // the whole 'comptime (…)' is the span: an editor underlines all of it
                return Finish(new ComptimeExpr(token.Pos, form.Text));
            }

            case TokenKind.Identifier: {
                if (!_noLiteral && Peek(1).Kind == TokenKind.LBrace) return ParseCompositeLiteral();
                if (!_noLiteral && Peek(1).Kind == TokenKind.LBracket && BracketFollowedBy(_i + 1, TokenKind.LBrace)) {
                    return ParseCompositeLiteral();
                }
                if (!_noLiteral && QualifiedLiteralAhead()) return ParseCompositeLiteral();
                Advance();
                return Finish(new IdentExpr(token.Pos, token.Text));
            }

            case TokenKind.LParen: {
                // '(int64, string){1, "a"}': a tuple type in parentheses used as a literal head
                if (!_noLiteral && ParenFollowedByBrace()) return ParseCompositeLiteral();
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
                // keep the statement alive: report and substitute a placeholder expression
                _diags.Error(token.Pos, $"expected an expression, found {Describe(token)}");
                if (!Check(TokenKind.EOF) && !Check(TokenKind.Semi) && !Check(TokenKind.RBrace)) Advance();
                return new ErrorExpr(token.Pos);
        }
    }

    /// <summary>
    /// Whether the tokens between the '[' at <paramref name="openIndex"/> and its matching ']' are
    /// something that can only be a list of types: it holds <c>func</c>, <c>(</c> or <c>,</c>.
    /// <c>twice[(int64, string)](x)</c> and <c>First[func(int64) int64](f)</c> are read as type
    /// arguments right here; <c>First[int64](xs, 0)</c> and <c>fns[i](x)</c> are both legal index
    /// expressions, so they are parsed as one and left to the checker to sort out.
    /// </summary>
    private bool BracketReadsOnlyAsTypes(int openIndex) {
        int depth = 0;
        for (int k = openIndex + 1; k < _tokens.Count; k++) {
            var kind = _tokens[k].Kind;
            if (kind == TokenKind.EOF) return false;
            if (kind == TokenKind.LBracket) {
                depth++;
                continue;
            }
            if (kind == TokenKind.RBracket) {
                if (depth == 0) return false;   // the bracket closed without a type-only token
                depth--;
                continue;
            }
            if (kind == TokenKind.Func || kind == TokenKind.LParen || kind == TokenKind.Comma) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the tokens between the '[' at <paramref name="openIndex"/> and its matching ']' can
    /// be a list of types at all. Together with <see cref="BracketReadsOnlyAsTypes"/> this keeps
    /// <c>fns[g(1)](x)</c> an index expression (the integer inside is not a type) while still
    /// letting <c>twice[(int64, string)](x)</c> through.
    /// </summary>
    private bool LooksLikeTypeArgList(int openIndex) {
        int depth = 1;
        for (int k = openIndex + 1; k < _tokens.Count; k++) {
            var kind = _tokens[k].Kind;
            if (kind == TokenKind.EOF) return false;
            if (kind == TokenKind.LBracket) {
                depth++;
                continue;
            }
            if (kind == TokenKind.RBracket) {
                depth--;
                if (depth == 0) return k > openIndex + 1;   // '[]' is never a type list
                continue;
            }
            if (!CanAppearInType(kind)) return false;
            // '(' opens a tuple type ('(int64, string)') or a function type ('func(int64) bool') -
            // both at the start of an element. After a name it is a call: 'fns[idx()](x)'.
            if (kind == TokenKind.LParen) {
                var previous = _tokens[k - 1].Kind;
                if (previous != TokenKind.LBracket && previous != TokenKind.Comma &&
                    previous != TokenKind.Func) {
                    return false;
                }
            }
        }
        return false;
    }

    /// <summary>The tokens that can appear inside a written type: <c>shapes.List[int64]</c>, <c>func(int64) bool</c>.</summary>
    private static bool CanAppearInType(TokenKind kind) {
        switch (kind) {
            case TokenKind.Identifier:
            case TokenKind.Comma:
            case TokenKind.Dot:
            case TokenKind.LParen:
            case TokenKind.RParen:
            case TokenKind.Func:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Parses <c>[int64, string]</c>: the explicit type arguments of a generic call.</summary>
    private List<TypeRef> ParseTypeArgList() {
        var args = new List<TypeRef>();
        Expect(TokenKind.LBracket, "'['");
        if (!Check(TokenKind.RBracket)) {
            while (true) {
                args.Add(ParseTypeRef("as a type argument"));
                if (!Accept(TokenKind.Comma)) break;
            }
        }
        Expect(TokenKind.RBracket, "']' to close the type arguments");
        return args;
    }

    /// <summary>
    /// Scans from the '[' at <paramref name="openIndex"/> to its matching ']' and reports whether
    /// the following token is <paramref name="after"/>. Used to tell
    /// <c>List[int64]{...}</c> (literal) and <c>First[int64](...)</c> (generic call) apart from
    /// <c>xs[0]</c> (index expression).
    /// </summary>
    private bool BracketFollowedBy(int openIndex, TokenKind after) {
        int depth = 0;
        for (int k = openIndex; k < _tokens.Count; k++) {
            var kind = _tokens[k].Kind;
            if (kind == TokenKind.LBracket) {
                depth++;
            } else if (kind == TokenKind.RBracket) {
                depth--;
                if (depth == 0) {
                    return k + 1 < _tokens.Count && _tokens[k + 1].Kind == after;
                }
            } else if (kind == TokenKind.EOF) {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the identifier at the cursor begins a qualified composite literal, <c>pkg.Type{</c>
    /// or <c>pkg.Type[int64]{</c>. Same rule as the unqualified case: inside an if/for header a
    /// name followed by <c>{</c> is a value and the brace opens a block.
    /// </summary>
    private bool QualifiedLiteralAhead() {
        if (Peek(1).Kind != TokenKind.Dot || Peek(2).Kind != TokenKind.Identifier) return false;
        if (Peek(3).Kind == TokenKind.LBrace) return true;
        return Peek(3).Kind == TokenKind.LBracket && BracketFollowedBy(_i + 3, TokenKind.LBrace);
    }

    /// <summary>
    /// Decides whether <c>(...) {</c> is a parenthesized tuple type followed by a literal body
    /// (as in <c>(int64, string){1, "a"}</c>) rather than a grouped expression.
    /// </summary>
    private bool ParenFollowedByBrace() {
        int depth = 0;
        for (int k = _i; k < _tokens.Count; k++) {
            var kind = _tokens[k].Kind;
            if (kind == TokenKind.LParen) {
                depth++;
            } else if (kind == TokenKind.RParen) {
                depth--;
                if (depth == 0) return k + 1 < _tokens.Count && _tokens[k + 1].Kind == TokenKind.LBrace;
            } else if (kind == TokenKind.EOF) {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Decides whether <c>Identifier , Identifier , ... :=</c> / <c>=</c> starts a tuple
    /// deconstruction, so that <c>a, b := f()</c> is not mistaken for an expression.
    /// </summary>
    private bool LooksLikeTupleAssign() {
        int k = _i;
        while (k < _tokens.Count && _tokens[k].Kind == TokenKind.Identifier) {
            k++;
            if (k >= _tokens.Count || _tokens[k].Kind != TokenKind.Comma) break;
            k++;
        }
        return k < _tokens.Count && (_tokens[k].Kind == TokenKind.Define || _tokens[k].Kind == TokenKind.Assign);
    }

    /// <summary>
    /// Parses <c>Type{...}</c>: <c>List[T]{a, b}</c>, <c>Map[K, V]{k: v}</c>, <c>Point{x: 1}</c>
    /// or <c>Box[int64]{value: 1}</c>. The shape of the braces is decided by the type name.
    /// </summary>
    private Expr ParseCompositeLiteral() {        var type = ParseTypeRef("of a composite literal");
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

            if (type.Name == "Map") {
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
            }

            if (type.Name == "Tuple") {
                var tupleItems = new List<FieldInit>();
                while (!Check(TokenKind.RBrace)) {
                    var pos = Current.Pos;
                    if (Check(TokenKind.Identifier) && Peek(1).Kind == TokenKind.Colon) {
                        string name = Advance().Text;
                        Advance(); // ':'
                        tupleItems.Add(new FieldInit(pos, name, ParseExpr()));
                    } else {
                        tupleItems.Add(new FieldInit(pos, null, ParseExpr()));
                    }
                    if (!Accept(TokenKind.Comma)) break;
                }
                Expect(TokenKind.RBrace, "'}'");
                return new TupleLitExpr(type.Pos, type, tupleItems);
            }

            var inits = new List<FieldInit>();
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
            Expect(TokenKind.RBrace, "'}'");
            return new ClassLitExpr(type.Pos, type, inits);
        } finally {
            _noLiteral = saved;
        }
    }
}
