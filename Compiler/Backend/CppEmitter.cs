using System.Globalization;
using System.Text;
using Knot.Diagnostics;
using Knot.Semantics;
using Knot.Syntax;

namespace Knot.Backend;

/// <summary>
/// Emits one C++ file for a checked Knot program.
///
/// The front end has already done the hard parts - comptime ran, generics are monomorphized,
/// every expression has a type - so the emitter only has to be faithful. What makes it unlike a
/// bytecode writer is that the types are all known, so nothing is boxed: an int64 is an
/// <c>kn_int64</c>, a <c>List[int64]</c> is a <c>KnList&lt;kn_int64&gt;*</c>, a class is a struct
/// with methods, a trait is an abstract base class. There is no tagged union anywhere.
///
/// Two rules keep the emitted code honest:
///   - every expression that is not a literal or a name lands in a fresh temporary, because C++
///     leaves the evaluation order of operands unspecified and Knot's is left to right;
///   - break and continue are explicit gotos, so a loop whose body contains another loop or a
///     return still behaves the way the interpreter's does.
/// </summary>
public sealed class CppEmitter {
    private readonly CheckResult _info;

    /// <summary>
    /// Reserved for the two things the generated source does not carry yet: '#line' directives
    /// per statement, and the Knot call stack a --debug build prints under a panic. Both are
    /// wired to the compiler's own --debug switch (see <see cref="DebugTrace"/>), so turning them
    /// on is a change here and nowhere else.
    /// </summary>
    private readonly bool _debug;

    public static string Emit(Compilation compilation, bool debug) =>
        new CppEmitter(compilation.Result, debug).Run();

    private CppEmitter(CheckResult info, bool debug) {
        _info = info;
        _debug = debug;
    }

    // ---------------------------------------------------------------- buffers

    // Everything is emitted into its own buffer and assembled in Run(): a string literal, a tuple
    // struct or a function thunk can be discovered in the middle of a function body but has to be
    // declared before it.
    private readonly StringBuilder _lits = new();
    // A generated type is spelled in two places that belong to different halves of the file: the
    // struct itself has to be complete before anything holds it by value (a trait base's method
    // result, a class field), while its printer and comparison have to come after the classes -
    // they reach a class through KnObj, which needs the class to be defined. Hence four buffers
    // instead of two.
    private readonly StringBuilder _forward = new();
    private readonly StringBuilder _shapes = new();
    private readonly StringBuilder _shapeOps = new();
    private readonly StringBuilder _types = new();
    // The environment of a deferred call holds values that were evaluated where the 'defer' was
    // written. Its fields can be any type the program has, so the struct is written after them.
    private readonly StringBuilder _deferEnvs = new();
    // The collector's view of a generated type can only be written once the type is complete - and
    // offsetof needs the type even to parse - so the traces are gathered while the types are
    // emitted and written out afterwards, in dependency order.
    private readonly StringBuilder _traces = new();
    // The globals array names the descriptor of every global, so it comes after the traces too.
    private readonly StringBuilder _roots = new();
    private readonly List<(string Name, List<(string Field, string CppType)> Fields)> _pendingTraces = new();
    private readonly HashSet<string> _pendingTraceNames = new(StringComparer.Ordinal);
    private readonly StringBuilder _thunks = new();
    private readonly StringBuilder _protos = new();
    private readonly StringBuilder _bodies = new();

    // ------------------------------------------------------------ name tables

    private readonly Dictionary<string, string> _classId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _traitId = new(StringComparer.Ordinal);
    private readonly Dictionary<FuncInfo, string> _funcId = new();
    private readonly Dictionary<string, string> _globalId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _literalId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _tupleId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fnTypeId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<FuncInfo, string> _thunkId = new();
    private readonly Dictionary<FuncInfo, string> _envName = new();
    private readonly Dictionary<FuncInfo, List<(string Name, KnType Type)>> _literalCaptures = new();
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    private readonly HashSet<FuncInfo> _literals = new();

    // ------------------------------------------------------- per function state

    /// <summary>
    /// What a Knot name means in the generated code. A captured variable lives in a cell - one
    /// slot in the collected heap that the function and every closure over it point at - which is
    /// what makes capture by reference work: both sides read and write through the same cell.
    /// </summary>
    private readonly record struct Binding(string Cpp, bool IsCell, KnType Type) {
        /// <summary>The binding as an expression: the value itself, or the cell's contents.</summary>
        public string Read => IsCell ? Cpp + "->value" : Cpp;
    }

    private StringBuilder _fn = new();
    private int _indent;
    private int _temp;
    private int _label;
    private FuncInfo? _current;
    private readonly Stack<Dictionary<string, Binding>> _scopes = new();
    /// <summary>
    /// One entry per loop being emitted. A loop the emitter could spell as a real C++ <c>for</c>
    /// takes <c>break</c>/<c>continue</c> keywords; the ones that needed labels keep the two
    /// names. Either way the innermost loop is the one a break or continue belongs to, which is
    /// exactly what C++ does with a keyword.
    /// </summary>
    private readonly Stack<(bool Keyword, string Break, string Continue)> _loops = new();

    /// <summary>The locals of the function being emitted that some closure below it captures.</summary>
    private HashSet<string> _captured = new(StringComparer.Ordinal);

    // ================================================================== driver

    private string Run() {
        NameEntities();
        EmitTraitBases();
        EmitClassDecls();
        EmitGlobals();
        EmitFunctions();
        FlushTraces();

        var sb = new StringBuilder();
        sb.Append("/* generated by the Knot C++ backend - do not edit */\n");
        sb.Append("#include \"knot_rt.hpp\"\n\n");
        sb.Append(_forward);
        sb.Append(_shapes);
        sb.Append(_types);
        sb.Append(_deferEnvs);
        sb.Append(_traces);
        sb.Append(_roots);
        sb.Append(_shapeOps);
        sb.Append(_lits);
        sb.Append(_protos);
        sb.Append(_thunks);
        sb.Append(_bodies);
        sb.Append(MainFunction());
        return sb.ToString();
    }

    private void NameEntities() {
        // the runtime's own names are off limits for anything the program declares
        foreach (string reserved in new[] {
            "KnObj", "KnString", "KnList", "KnMap", "KnOpt", "KnBuf", "KnEntry", "KnKey", "KnVec",
            "KnCell", "KnTrace", "KnTraceObject", "KnPos", "KnDeferScope", "KnDeferEntry",
            "KnPanic", "KnRuntimeError", "KnGcRoot",
            // the collector's own names: a class called Vec became KnVec and collided with the
            // runtime's growable array, which is exactly what this list is here to prevent
            "GcRef", "GcFrame", "GcRoots", "GcDesc", "GcHeader", "GcChunk",
        }) _taken.Add(reserved);

        foreach (var cls in _info.ClassOrder) {
            _classId[cls.Name] = Unique("Kn" + TypeName(cls.Name));
        }
        foreach (var trait in _info.Traits.Values) {
            if (!_traitId.ContainsKey(trait.Name)) _traitId[trait.Name] = Unique("Kn" + TypeName(trait.Name));
        }
        foreach (var (key, fn) in _info.Functions) {
            if (!_funcId.ContainsKey(fn)) _funcId[fn] = Unique("knf_" + Mangle(key));
        }
        foreach (var global in _info.GlobalOrder) {
            _globalId[global.Name] = Unique("kng_" + Mangle(global.Name));
        }
        foreach (var literal in _info.Literals) _literals.Add(literal);
    }

    private string Unique(string name) {
        string candidate = name;
        int n = 2;
        while (!_taken.Add(candidate)) candidate = name + "_" + n++;
        return candidate;
    }

    /// <summary>A class or trait name as a C++ type: <c>shapes.Point</c> becomes <c>KnShapes_Point</c>.</summary>
    private static string TypeName(string name) {
        var sb = new StringBuilder();
        foreach (string part in name.Split('.')) {
            if (sb.Length > 0) sb.Append('_');
            sb.Append(Mangle(part));
        }
        return sb.ToString();
    }

    private static string Mangle(string name) {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) {
            sb.Append(char.IsLetterOrDigit(c) && c < 128 ? c : '_');
        }
        while (sb.Length > 0 && sb[^1] == '_') sb.Length--;
        if (sb.Length == 0 || char.IsDigit(sb[0])) sb.Insert(0, '_');
        string text = sb.ToString();
        return CppKeywords.Contains(text) ? text + "_" : text;
    }

    private static readonly HashSet<string> CppKeywords = new(StringComparer.Ordinal) {
        "alignas", "alignof", "and", "and_eq", "asm", "auto", "bitand", "bitor", "bool", "break",
        "case", "catch", "char", "char8_t", "char16_t", "char32_t", "class", "compl", "concept",
        "const", "consteval", "constexpr", "constinit", "const_cast", "continue", "co_await",
        "co_return", "co_yield", "decltype", "default", "delete", "do", "double", "dynamic_cast",
        "else", "enum", "explicit", "export", "extern", "false", "float", "for", "friend", "goto",
        "if", "inline", "int", "long", "mutable", "namespace", "new", "noexcept", "not", "not_eq",
        "nullptr", "operator", "or", "or_eq", "private", "protected", "public", "register",
        "reinterpret_cast", "requires", "return", "short", "signed", "sizeof", "static",
        "static_assert", "static_cast", "struct", "switch", "template", "this", "thread_local",
        "throw", "true", "try", "typedef", "typeid", "typename", "union", "unsigned", "using",
        "virtual", "void", "volatile", "wchar_t", "while", "xor", "xor_eq",
    };

    // ================================================================ type mapping

    /// <summary>The C++ type a Knot type is represented by.</summary>
    /// <summary>
    /// True when a C++ value of this type holds a word the collector has to see. That is every
    /// reference (class, trait, list, map, function value) and every value whose layout contains
    /// one: a KnString carries the block its bytes live in, a Nullable[T] carries a T, a tuple
    /// carries its elements. It is the same question KnTrace&lt;T&gt;::has_ptrs answers in C++.
    /// </summary>
    /// <summary>
    /// A C++ type that can never hold a pointer. Everything else is rooted: a slot costs one word,
    /// and a word that is not a pointer is dismissed by the collector in a couple of comparisons.
    /// Being generous here is what keeps the rule simple enough to trust - the one thing that must
    /// never happen is a pointer that is not rooted.
    /// </summary>
    private static bool IsScalarCpp(string type) =>
        type is "kn_int64" or "kn_int32" or "kn_float64" or "kn_bool" or "void" or "KnPos" or "int"
            or "std::size_t" or "std::nullptr_t" or "std::uint8_t";

    /// <summary>
    /// Roots a local: the frame is handed the *address* of the variable, so a later assignment is
    /// seen by the collector without a single instruction at the assignment.
    /// </summary>
    /// <summary>
    /// A value the collector can see. It runs at the top of an allocation and reads the roots the
    /// frame registered - the addresses of named variables - so a value that is only in a C++
    /// temporary, a register, is invisible to it. Whenever a value has to outlive the next
    /// allocation inside the same expression - '(a + b) + c', 'f(g())', an element of a literal
    /// whose evaluation allocates - it is named in a local of its own first.
    /// </summary>
    private string Rooted(string text, KnType type) {
        string cppType = Cpp(type);
        if (IsScalarCpp(cppType) || cppType is "void" or "std::nullptr_t") return text;
        if (_rootedNames.Contains(text) || _globalId.ContainsValue(text)) return text;
        if (text.StartsWith("kn_lit_", StringComparison.Ordinal)) return text;
        return Temp(cppType, text);
    }

    private void RootLocal(string name, string cppType) {
        if (IsScalarCpp(cppType)) return;
        _rootedNames.Add(name);
        // The index is the emitter's own: the frame is a run of slots, and this variable always
        // lives in the same one of them, however many times a loop runs the declaration. The slot
        // is only written when the type can hold a pointer at all - '(int64, bool)' and
        // 'Nullable[int64]' have none, so registering them would tell the collector nothing.
        Line($"if constexpr (KnTrace<{cppType}>::has_ptrs) kn_fr_.add({_gcSlots}, (void*)&{name}, KnTrace<{cppType}>::desc());");
        _gcSlots++;
    }
    private string Cpp(KnType t) {
        switch (t.Kind) {
            case TypeKind.Int: case TypeKind.UntypedInt: return "kn_int64";
            case TypeKind.Int32: return "kn_int32";
            case TypeKind.Float: case TypeKind.UntypedFloat: return "kn_float64";
            case TypeKind.Bool: return "kn_bool";
            case TypeKind.String: return "KnString";
            case TypeKind.Void: return "void";
            // a value of type 'nil' has no value at all - that is what nullptr is
            case TypeKind.Nil: return "std::nullptr_t";
            case TypeKind.Class: return ClassName(t.ClassName!) + "*";
            case TypeKind.Trait: return TraitName(t.TraitName!) + "*";
            case TypeKind.List: return "KnList<" + Cpp(t.ElemType!) + ">*";
            case TypeKind.Map: return "KnMap<" + Cpp(t.KeyType!) + ", " + Cpp(t.ElemType!) + ">*";
            case TypeKind.Nullable: return "KnOpt<" + Cpp(t.Underlying!) + ">";
            case TypeKind.Tuple: return TupleCpp(t);
            case TypeKind.Function: return FunctionValueCpp(t);
            default: return "kn_int64";
        }
    }

    private string ClassName(string name) =>
        _classId.TryGetValue(name, out string? id) ? id : "KnUnknown";

    private string TraitName(string name) =>
        _traitId.TryGetValue(name, out string? id) ? id : "KnUnknown";

    /// <summary>A short unique tag for a type, used to name the structs that stand for it.</summary>
    private string Tag(KnType t) {
        switch (t.Kind) {
            case TypeKind.Int: case TypeKind.UntypedInt: return "i64";
            case TypeKind.Float: case TypeKind.UntypedFloat: return "f64";
            case TypeKind.Bool: return "bool";
            case TypeKind.String: return "str";
            case TypeKind.Void: return "void";
            case TypeKind.Class: return ClassName(t.ClassName!);
            case TypeKind.Trait: return TraitName(t.TraitName!);
            case TypeKind.List: return "List_" + Tag(t.ElemType!);
            case TypeKind.Map: return "Map_" + Tag(t.KeyType!) + "_" + Tag(t.ElemType!);
            case TypeKind.Nullable: return "Opt_" + Tag(t.Underlying!);
            case TypeKind.Tuple: return TupleCpp(t);
            case TypeKind.Function: return FunctionValueCpp(t);
            default: return "x";
        }
    }

    private string TupleCpp(KnType t) {
        string key = t.Display;
        if (_tupleId.TryGetValue(key, out string? existing)) return existing;
        var elements = t.Elements!;
        var sb = new StringBuilder("KnTuple");
        sb.Append(elements.Count);
        foreach (var element in elements) sb.Append('_').Append(Tag(element));
        string name = Unique(sb.ToString());
        _tupleId[key] = name;
        EmitTupleShape(name, elements);
        return name;
    }

    private string FunctionValueCpp(KnType t) {
        string key = t.Display;
        if (_fnTypeId.TryGetValue(key, out string? existing)) return existing;
        var parameters = t.FunctionParams!;
        var sb = new StringBuilder("KnFn");
        sb.Append(parameters.Count);
        foreach (var parameter in parameters) sb.Append('_').Append(Tag(parameter));
        sb.Append("_R_").Append(Tag(t.FunctionReturn ?? KnType.Void));
        string name = Unique(sb.ToString());
        _fnTypeId[key] = name;
        EmitFunctionValueShape(name, t);
        return name;
    }

    /// <summary>
    /// The zero value of a type: what a variable declared without one starts as, and what a map
    /// hands back for a key it does not have. Scalars are written with their type so that a
    /// template argument can be deduced from them.
    /// </summary>
    private string Zero(KnType t) {
        switch (t.Kind) {
            case TypeKind.Int: case TypeKind.UntypedInt: return "((kn_int64)0)";
            case TypeKind.Int32: return "((kn_int32)0)";
            case TypeKind.Float: case TypeKind.UntypedFloat: return "((kn_float64)0)";
            case TypeKind.Bool: return "false";
            case TypeKind.String: return "KnString{}";
            case TypeKind.Nullable: return Cpp(t) + "()";
            case TypeKind.Tuple: return TupleCpp(t) + "()";
            case TypeKind.Function: return FunctionValueCpp(t) + "()";
            case TypeKind.Nil: return "nullptr";
            default: return "nullptr";
        }
    }

    // ============================================================= shape: tuples

    /// <summary>
    /// The collector's view of a struct this program declared: which of its words are pointers.
    /// Every field is listed and the *field's own* KnTrace decides whether it contributes a slot
    /// and at which offset - a scalar contributes none, a KnString contributes the block it holds,
    /// a tuple contributes its elements. So nothing here has to know the layout: offsetof does,
    /// and it comes from the same C++ compiler that lays the struct out.
    /// </summary>
    private void EmitTrace(string name, IEnumerable<(string Field, string CppType)> fields) {
        if (!_pendingTraceNames.Add(name)) return;
        _pendingTraces.Add((name, fields.ToList()));
    }

    /// <summary>
    /// Writes the queued traces: a trace names KnTrace of its field types, and one of those can be
    /// another generated type, whose own trace has to be complete first. Value types cannot contain
    /// themselves, so the queue always drains - and if it somehow does not, what is left is written
    /// in the order it was asked for rather than dropped.
    /// </summary>
    private void FlushTraces() {
        var pending = new List<(string Name, List<(string Field, string CppType)> Fields)>(_pendingTraces);
        while (pending.Count > 0) {
            int before = pending.Count;
            var next = new List<(string Name, List<(string, string)> Fields)>();
            foreach (var entry in pending) {
                // a field type that spells a type still waiting has to wait for it
                bool ready = true;
                foreach (var (_, cppType) in entry.Fields) {
                    foreach (var other in pending) {
                        if (other.Name == entry.Name) continue;
                        if (cppType.Contains(other.Name, StringComparison.Ordinal)) { ready = false; break; }
                    }
                    if (!ready) break;
                }
                if (ready) EmitOneTrace(entry.Name, entry.Fields);
                else next.Add(entry);
            }
            if (next.Count == before) {
                foreach (var entry in next) EmitOneTrace(entry.Name, entry.Fields);
                break;
            }
            pending = next;
        }
    }

    private void EmitOneTrace(string name, List<(string Field, string CppType)> list) {
        var sb = new StringBuilder();
        sb.Append($"/* how the collector reads a {name} */\n");
        sb.Append($"template <> struct KnTrace<{name}> : KnTraceObject<{name}> {{\n");
        sb.Append($"    using Self = {name};\n");
        sb.Append("    static constexpr int nslots = " +
                  (list.Count == 0 ? "0" : string.Join(" + ", list.Select(f => $"KnTrace<{f.CppType}>::nslots"))) + ";\n");
        sb.Append("    static constexpr kn_bool has_ptrs = nslots > 0;\n");
        // always there, even with nothing to collect: KnTraceObject::desc() calls it unconditionally
        sb.Append("    static void collect(uint16_t* out, int& n, uint16_t base) {\n");
        sb.Append("        (void)out; (void)n; (void)base;\n");
        foreach (var (field, cppType) in list) {
            sb.Append($"        KnTrace<{cppType}>::collect(out, n, (uint16_t)(base + offsetof(Self, {Mangle(field)})));\n");
        }
        sb.Append("    }\n");
        sb.Append("};\n\n");
        _traces.Append(sb);
    }
    private void EmitTupleShape(string name, IReadOnlyList<KnType> elements) {
        if (!_emittedShapes.Add(name)) return;
        var sb = new StringBuilder();
        sb.Append($"/* {string.Join(", ", elements.Select(e => e.Display))} - a value, like C#'s ValueTuple */\n");
        sb.Append($"struct {name} {{\n");
        for (int i = 0; i < elements.Count; i++) {
            sb.Append($"    {Cpp(elements[i])} f{i};\n");
        }
        sb.Append("};\n\n");
        _shapes.Append(sb);
        EmitTrace(name, elements.Select((e, i) => ($"f{i}", Cpp(e))));

        // it prints as (a, b) - and (...) once the depth runs out, like the interpreter
        var print = new StringBuilder();
        print.Append($"static void kn_print_into(KnBuf& b, const {name}& t, int depth) {{\n");
        print.Append("    if (depth > 8) { b.add(\"(...)\"); return; }\n");
        print.Append("    b.add(\"(\");\n");
        for (int i = 0; i < elements.Count; i++) {
            if (i > 0) print.Append("    b.add(\", \");\n");
            print.Append($"    kn_print_into(b, t.f{i}, depth + 1);\n");
        }
        print.Append("    b.add(\")\");\n}\n\n");
        _shapeOps.Append(print);

        // a tuple is a value, so it compares element by element - and C++ writes that in one line
        var eq = new StringBuilder();
        eq.Append($"/* element-wise: a tuple is a value */\n");
        eq.Append($"static kn_bool operator==(const {name}& x, const {name}& y) {{\n");
        eq.Append($"    return true");
        for (int i = 0; i < elements.Count; i++) eq.Append($" && x.f{i} == y.f{i}");
        eq.Append(";\n}\n\n");
        _shapeOps.Append(eq);
    }

    // ===================================================== shape: function values

    /// <summary>
    /// The function-value shape holds three words: the thunk (code), the environment (collected) and
    /// the name (static text). Only the environment is a pointer to keep alive.
    /// </summary>
    private void EmitFunctionTrace(string name) {
        if (!_emittedShapes.Add("trace:" + name)) return;
        var sb = new StringBuilder();
        sb.Append($"/* how the collector reads a {name}: the environment, and nothing else */\n");
        sb.Append($"template <> struct KnTrace<{name}> : KnTraceObject<{name}> {{\n");
        sb.Append($"    using Self = {name};\n");
        sb.Append("    static constexpr int nslots = 1;\n");
        sb.Append("    static constexpr kn_bool has_ptrs = true;\n");
        sb.Append("    static void collect(uint16_t* out, int& n, uint16_t base) {\n");
        sb.Append("        out[n++] = (uint16_t)(base + offsetof(Self, env));\n");
        sb.Append("    }\n");
        sb.Append("};\n\n");
        _shapes.Append(sb);
    }

    private void EmitFunctionValueShape(string name, KnType type) {
        if (!_emittedShapes.Add(name)) return;
        var parameters = type.FunctionParams!;
        var sb = new StringBuilder();
        sb.Append($"/* {type.Display} */\n");
        sb.Append($"struct {name} {{\n");
        sb.Append($"    {Cpp(type.FunctionReturn ?? KnType.Void)} (*thunk)(void* env");
        foreach (var parameter in parameters) sb.Append(", ").Append(Cpp(parameter));
        sb.Append(");\n");
        sb.Append("    void* env;\n");
        sb.Append("    const char* name;\n");
        sb.Append("};\n\n");
        sb.Append($"static void kn_print_into(KnBuf& b, const {name}& f, int depth) {{\n");
        sb.Append("    b.add(\"<func \");\n");
        sb.Append("    b.add(f.name ? f.name : \"?\");\n");
        sb.Append("    b.add(\">\");\n}\n\n");
        sb.Append($"/* two function values are the same function with the same captures */\n");
        sb.Append($"static kn_bool operator==(const {name}& x, const {name}& y) {{\n");
        sb.Append("    return x.thunk == y.thunk && x.env == y.env;\n}\n\n");
        _shapes.Append(sb);
        EmitFunctionTrace(name);
    }

    // ======================================================== traits and classes

    private void EmitTraitBases() {
        var sb = new StringBuilder();
        foreach (var trait in _info.Traits.Values) {
            if (!_traitId.TryGetValue(trait.Name, out string? id)) continue;
            sb.Append($"/* trait {trait.Name}: an abstract base class, so a trait-typed value is a normal\n");
            sb.Append($"   C++ pointer and calling through it is a virtual call. KnObj is a virtual base so\n");
            sb.Append($"   that a value seen through a trait is still the object it really is */\n");
            sb.Append($"struct {id} : virtual KnObj {{\n");
            foreach (var method in trait.Methods) {
                sb.Append($"    virtual {Cpp(method.ReturnType)} {Mangle(method.Name)}(");
                for (int i = 0; i < method.ParamTypes.Length; i++) {
                    if (i > 0) sb.Append(", ");
                    sb.Append($"{Cpp(method.ParamTypes[i])} a{i}");
                }
                sb.Append(") = 0;\n");
            }
            sb.Append("};\n\n");
        }
        _types.Append(sb);
    }

    private void EmitClassDecls() {
        // classes name each other in fields and signatures, so every one is declared first
        var forward = new StringBuilder();
        foreach (var cls in _info.ClassOrder) forward.Append($"struct {ClassName(cls.Name)};\n");
        _forward.Append(forward).Append('\n');

        var sb = new StringBuilder();
        foreach (var cls in _info.ClassOrder) {
            string name = ClassName(cls.Name);
            sb.Append($"/* class {cls.Name} */\n");
            sb.Append($"struct {name} : virtual KnObj");
            foreach (var impl in cls.Impls) {
                if (_traitId.TryGetValue(impl.Trait.Name, out string? traitId)) sb.Append(", ").Append(traitId);
            }
            sb.Append(" {\n");

            // a KnString member default-constructs to "", which is exactly the zero value of the
            // type: 'box.name == ""' is true on a fresh instance without any initializer here
            foreach (var field in cls.Fields) {
                sb.Append($"    {Cpp(field.Type)} {Mangle(field.Name)};\n");
            }
            if (cls.Fields.Count > 0) sb.Append('\n');

            // the printer KnObj asks for: the class name, then its backing fields by name.
            // Fields are reached through 'this' so that a field called 'b' cannot shadow the buffer.
            sb.Append("    void kn_print(KnBuf& __buf, int depth) const override {\n");
            if (cls.Fields.Count == 0) {
                sb.Append($"        __buf.add(\"{Escape(cls.Name)}{{}}\");\n");
            } else {
                sb.Append($"        if (depth > 8) {{ __buf.add(\"{Escape(cls.Name)}{{...}}\"); return; }}\n");
                sb.Append($"        __buf.add(\"{Escape(cls.Name)}{{\");\n");
                for (int i = 0; i < cls.Fields.Count; i++) {
                    var field = cls.Fields[i];
                    if (i > 0) sb.Append("        __buf.add(\", \");\n");
                    sb.Append($"        __buf.add(\"{Escape(field.Name)}: \");\n");
                    sb.Append($"        kn_print_into(__buf, this->{Mangle(field.Name)}, depth + 1);\n");
                }
                sb.Append("        __buf.add(\"}\");\n");
            }
            sb.Append("    }\n");

            // the methods are declared here and defined once every class is complete
            foreach (var method in cls.MethodOrder) {
                sb.Append("    ").Append(MethodSignature(cls, method)).Append(";\n");
            }
            sb.Append("};\n\n");
            EmitTrace(name, cls.Fields.Select(f => (f.Name, Cpp(f.Type))));
        }
        _types.Append(sb);
    }

    /// <summary>The declaration of one method inside its class body.</summary>
    private string MethodSignature(ClassInfo cls, FuncInfo method) {
        var sb = new StringBuilder();
        if (method.IsStatic) sb.Append("static ");
        sb.Append(Cpp(method.ReturnType)).Append(' ').Append(Mangle(method.Name)).Append('(');
        var captured = CapturedNames(method.Decl.Body);
        for (int i = 0; i < method.ParamTypes.Length; i++) {
            if (i > 0) sb.Append(", ");
            sb.Append(Cpp(method.ParamTypes[i])).Append(' ').Append(ParamSignature(method, i, captured));
        }
        sb.Append(')');
        if (!method.IsStatic && OverridesTrait(cls, method)) sb.Append(" override");
        return sb.ToString();
    }

    private static bool OverridesTrait(ClassInfo cls, FuncInfo method) {
        foreach (var impl in cls.Impls) {
            foreach (var traitMethod in impl.Trait.Methods) {
                if (traitMethod.Name == method.Name) return true;
            }
        }
        return false;
    }

    // ================================================================== globals

    private void EmitGlobals() {
        var sb = new StringBuilder();
        // the roots the collector walks: every global whose type can hold a pointer, each with the
        // description of its own words. A plain reference is one slot at offset 0; a global of a
        // value type that holds pointers (a KnString, a tuple) is read the way an object is.
        var roots = new List<string>();
        if (_info.GlobalOrder.Count > 0) {
            sb.Append("/* top-level variables */\n");
            foreach (var global in _info.GlobalOrder) {
                string id = _globalId[global.Name];
                sb.Append($"static {Cpp(global.Type)} {id} = {Zero(global.Type)};\n");
                if (!IsScalarCpp(Cpp(global.Type))) roots.Add($"{{ &{id}, KnTrace<decltype({id})>::desc() }}");
            }
            sb.Append('\n');
        }
        _types.Append(sb);

        var rootArray = new StringBuilder();
        rootArray.Append("/* the globals the collector has to keep alive */\n");
        rootArray.Append("static KnGcRoot kn_global_roots[" + Math.Max(1, roots.Count) + "] = {\n");
        foreach (string root in roots) rootArray.Append("    ").Append(root).Append(",\n");
        rootArray.Append("};\n");
        rootArray.Append($"static const int kn_global_root_count_generated = {roots.Count};\n\n");
        _roots.Append(rootArray);
    }

    // ================================================================ functions

    private void EmitFunctions() {
        foreach (var fn in _info.Functions.Values) EmitPrototype(fn);
        // the anonymous function behind every function literal is a function like any other here
        foreach (var fn in _info.Literals) EmitPrototype(fn);
        EmitGlobalInit();

        foreach (var fn in _info.Functions.Values) {
            if (fn.IsExtern) continue;          // C provides the body
            EmitFunctionBody(fn);
        }
        foreach (var cls in _info.ClassOrder) {
            foreach (var method in cls.MethodOrder) EmitMethodBody(cls, method);
        }
        foreach (var fn in _info.Literals) EmitLiteralBody(fn);
    }

    /// <summary>
    /// A function literal's body. It takes the environment as a leading argument - which is the
    /// whole difference from a named function - and binds each captured variable to the cell the
    /// environment points at, so reading and writing it goes through the same slot the enclosing
    /// function uses.
    /// </summary>
    private void EmitLiteralBody(FuncInfo fn) {
        BeginFunction(fn.File);
        _current = fn;
        _captured = CapturedNames(fn.Decl.Body);
        _stackLocals.Clear();
        foreach (string name in FindStackLocals(fn.Decl.Body)) _stackLocals.Add(name);
        _literalCaptures.TryGetValue(fn, out var captures);
        var sb = new StringBuilder();
        sb.Append($"static {Cpp(fn.ReturnType)} {FuncName(fn)}(void* __env");
        for (int i = 0; i < fn.ParamTypes.Length; i++) {
            sb.Append($", {Cpp(fn.ParamTypes[i])} {ParamSignature(fn, i)}");
        }
        sb.Append(") {\n");
        if (captures == null || captures.Count == 0) {
            Line("(void)__env;");
        } else {
            string env = EnvType(fn);
            Line($"{env}* kn_env = ({env}*)__env;");
            for (int i = 0; i < captures.Count; i++) {
                Bind(captures[i].Name, $"kn_env->c{i}", isCell: true, captures[i].Type);
            }
        }
        BindParameters(fn);
        EmitDeferScope(fn.Decl.Body);
        OpenFrame();
        sb.Append(_fn).Append("}\n\n");
        _bodies.Append(sb);
    }

    /// <summary>The environment struct of a literal: one cell pointer per captured variable.</summary>
    private void EmitEnvStruct(string name, List<(string Name, KnType Type)> captures) {
        if (!_emittedShapes.Add(name)) return;
        var sb = new StringBuilder();
        sb.Append($"/* the cells this closure captured */\nstruct {name} {{\n");
        for (int i = 0; i < captures.Count; i++) {
            sb.Append($"    KnCell<{Cpp(captures[i].Type)}>* c{i};\n");
        }
        sb.Append("};\n\n");
        _shapes.Append(sb);
        EmitTrace(name, captures.Select((c, i) => ($"c{i}", $"KnCell<{Cpp(c.Type)}>*")));
    }

    private string EnvType(FuncInfo literal) {
        if (_envName.TryGetValue(literal, out string? existing)) return existing;
        string name = $"KnEnv_{_envName.Count + 1}";
        _envName[literal] = name;
        return name;
    }

    private void EmitPrototype(FuncInfo fn) {
        var sb = new StringBuilder();
        if (fn.IsExtern) {
            // the C side of the boundary: int64, float64, bool and string map to C's own types
            sb.Append($"extern \"C\" {CExtern(fn.ReturnType)} {fn.ExternName}(");
            for (int i = 0; i < fn.ParamTypes.Length; i++) {
                if (i > 0) sb.Append(", ");
                sb.Append($"{CExtern(fn.ParamTypes[i])} a{i}");
            }
            sb.Append(");\n");
            _protos.Append(sb);
            return;
        }
        sb.Append($"static {Cpp(fn.ReturnType)} {FuncName(fn)}(");
        // a function literal takes its environment as a leading argument; a named function does not
        bool literal = _literals.Contains(fn);
        if (literal) sb.Append("void* __env");
        var captured = CapturedNames(fn.Decl.Body);
        for (int i = 0; i < fn.ParamTypes.Length; i++) {
            if (literal || i > 0) sb.Append(", ");
            sb.Append($"{Cpp(fn.ParamTypes[i])} {ParamSignature(fn, i, captured)}");
        }
        sb.Append(");\n");
        _protos.Append(sb);
    }

    /// <summary>What a type is on the far side of an <c>extern func</c>: C's own types.</summary>
    private static string CExtern(KnType t) => t.Kind switch {
        TypeKind.Int => "int64_t",
        TypeKind.Float => "double",
        TypeKind.Bool => "int",
        TypeKind.String => "const char*",
        TypeKind.Void => "void",
        _ => "int64_t",
    };

    private void EmitGlobalInit() {
        var sb = new StringBuilder();
        sb.Append("static void kn_globals_init() {\n");
        _fn = new StringBuilder();
        _indent = 1;
        _temp = 0;
        _label = 0;
        _current = null;
        _scopes.Clear();
        _loops.Clear();
        _gcSlots = 0;
        _rootedNames.Clear();
        _stackLocals.Clear();
        _notNull.Clear();
        _notNullUndo.Clear();
        PushScope();
        foreach (var global in _info.GlobalOrder) {
            if (global.Init == null) continue;
            string value = ExprInto(global.Init, global.Type);
            Line($"{_globalId[global.Name]} = {value};");
        }
        OpenFrame();
        sb.Append(_fn);
        sb.Append("}\n\n");
        _bodies.Append(sb);
    }

    private string FuncName(FuncInfo fn) {
        if (_funcId.TryGetValue(fn, out string? id)) return id;
        id = Unique("knf_" + Mangle(fn.Name));
        _funcId[fn] = id;
        return id;
    }

    private void BeginFunction(string file) {
        _fn = new StringBuilder();
        _indent = 1;
        _temp = 0;
        _gcSlots = 0;
        _rootedNames.Clear();
        _stackLocals.Clear();
        _notNull.Clear();
        _notNullUndo.Clear();
        _label = 0;
        _scopes.Clear();
        _loops.Clear();
        PushScope();
        _ = file;
    }

    private void EmitFunctionBody(FuncInfo fn) {
        BeginFunction(fn.File);
        _current = fn;
        _captured = CapturedNames(fn.Decl.Body);
        _stackLocals.Clear();
        foreach (string name in FindStackLocals(fn.Decl.Body)) _stackLocals.Add(name);
        var sb = new StringBuilder();
        sb.Append($"static {Cpp(fn.ReturnType)} {FuncName(fn)}(");
        for (int i = 0; i < fn.ParamTypes.Length; i++) {
            if (i > 0) sb.Append(", ");
            sb.Append($"{Cpp(fn.ParamTypes[i])} {ParamSignature(fn, i)}");
        }
        sb.Append(") {\n");
        BindParameters(fn);
        EmitDeferScope(fn.Decl.Body);
        OpenFrame();
        sb.Append(_fn).Append("}\n\n");
        _bodies.Append(sb);
    }

    /// <summary>
    /// The name a parameter has in the generated signature. It is the Knot name itself, so the
    /// body reads <c>p.x</c> rather than <c>p.x</c> copied out of <c>a0</c>. The one exception is
    /// a parameter a closure captures: it needs an argument name and a cell name, because the
    /// body has to read and write the cell.
    /// </summary>
    private string ParamSignature(FuncInfo fn, int i, HashSet<string>? captured = null) {
        captured ??= _captured;
        string name = i < fn.ParamNames.Length ? fn.ParamNames[i] : "p" + i;
        string local = SafeLocal(Mangle(name));
        return captured.Contains(name) ? local + "_arg" : local;
    }

    /// <summary>Binds the parameters the body reads: the parameter itself, or the cell around it.</summary>
    private void BindParameters(FuncInfo fn) {
        for (int i = 0; i < fn.ParamTypes.Length; i++) {
            string name = i < fn.ParamNames.Length ? fn.ParamNames[i] : "p" + i;
            string local = SafeLocal(Mangle(name));
            if (_captured.Contains(name)) {
                Line($"KnCell<{Cpp(fn.ParamTypes[i])}>* {local} = kn_cell<{Cpp(fn.ParamTypes[i])}>({local}_arg);");
                Bind(name, local, isCell: true, fn.ParamTypes[i]);
                RootLocal(local, $"KnCell<{Cpp(fn.ParamTypes[i])}>*");
            } else {
                Bind(name, local, type: fn.ParamTypes[i]);
                RootLocal(local, Cpp(fn.ParamTypes[i]));
            }
        }
    }

    private void EmitMethodBody(ClassInfo cls, FuncInfo method) {
        BeginFunction(method.File);
        _current = method;
        _captured = CapturedNames(method.Decl.Body);
        _stackLocals.Clear();
        foreach (string name in FindStackLocals(method.Decl.Body)) _stackLocals.Add(name);
        var sb = new StringBuilder();
        sb.Append($"{Cpp(method.ReturnType)} {ClassName(cls.Name)}::{Mangle(method.Name)}(");
        for (int i = 0; i < method.ParamTypes.Length; i++) {
            if (i > 0) sb.Append(", ");
            sb.Append($"{Cpp(method.ParamTypes[i])} {ParamSignature(method, i)}");
        }
        sb.Append(") {\n");
        if (!method.IsStatic && method.ReceiverName != null) {
            // the receiver is the object itself: 'p.x' in the body is a member access on this
            Bind(method.ReceiverName, "this");
        }
        Bind("this", "this");
        BindParameters(method);
        EmitDeferScope(method.Decl.Body);
        OpenFrame();
        sb.Append(_fn).Append("}\n\n");
        _bodies.Append(sb);
    }

    /// <summary>
    /// A function that defers anything holds one defer scope, and its body sits inside a try
    /// block: the scope's destructor is the one place reached both on a normal return and while
    /// the stack unwinds, which is exactly Go's rule for when a deferred call runs. A function
    /// that defers nothing gets neither - its body is a plain block, and an exception thrown
    /// through it simply keeps going.
    /// </summary>
    private void EmitDeferScope(BlockStmt body) {
        if (!AstWalk.ContainsDefer(body)) {
            EmitBlock(body);
            return;
        }
        // the scope's own buffer is collected memory, so it is a root like any other local
        Line("KnDeferScope kn_df;");
        RootLocal("kn_df", "KnDeferScope");
        Line("try {");
        _indent++;
        EmitBlock(body);
        _indent--;
        Line("} catch (...) {");
        Line("    throw;   /* kn_df's destructor has already run this frame's defers */");
        Line("}");
    }

    // =============================================================== statements

    private void EmitBlock(BlockStmt block) {
        PushScope();
        PushNotNull();
        foreach (var stmt in block.Stmts) EmitStmt(stmt);
        PopNotNull();
        PopScope();
    }

    private void EmitStmt(Stmt stmt) {
        switch (stmt) {
            case BlockStmt block:
                Line("{");
                _indent++;
                EmitBlock(block);
                _indent--;
                Line("}");
                break;
            case LocalVarDecl decl: {
                var type = TypeOfNode(decl);
                if (decl.Init is ClassLitExpr stackLit && _stackLocals.Contains(decl.Name)
                    && type.Kind == TypeKind.Class) {
                    DeclareStackValue(decl.Name, type, stackLit);
                    break;
                }
                string value = decl.Init != null ? ExprInto(decl.Init, type) : Zero(type);
                DeclareLocalValue(decl.Name, type, value);
                break;
            }
            case ShortDeclStmt shortDecl: {
                var type = TypeOfNode(shortDecl);
                if (shortDecl.Init is ClassLitExpr stackLit && _stackLocals.Contains(shortDecl.Name)
                    && type.Kind == TypeKind.Class) {
                    DeclareStackValue(shortDecl.Name, type, stackLit);
                    break;
                }
                string value = ExprInto(shortDecl.Init, type);
                DeclareLocalValue(shortDecl.Name, type, value);
                break;
            }
            case MultiAssignStmt multi: EmitMultiAssign(multi); break;
            case AssignStmt assign: EmitAssign(assign); break;
            case IncDecStmt incDec: EmitIncDec(incDec); break;
            case ExprStmt exprStmt: Expr(exprStmt.Value); break;
            case IfStmt ifStmt: EmitIf(ifStmt); break;
            case ForStmt forStmt: EmitFor(forStmt); break;
            case ForRangeStmt range: EmitForRange(range); break;
            case DeferStmt deferStmt: EmitDefer(deferStmt); break;
            case ReturnStmt returnStmt: EmitReturn(returnStmt); break;
            case BreakStmt:
                if (_loops.Count > 0) {
                    var loop = _loops.Peek();
                    Line(loop.Keyword ? "break;" : $"goto {loop.Break};");
                }
                break;
            case ContinueStmt:
                if (_loops.Count > 0) {
                    var loop = _loops.Peek();
                    Line(loop.Keyword ? "continue;" : $"goto {loop.Continue};");
                }
                break;
            case ErrorStmt: break;
        }
    }

    private void EmitIf(IfStmt ifStmt) {
        // 'if s is Dog { s.bark() }': the branch sees a Dog, so it gets a Dog* under the same name
        (string Name, KnType Type)? narrowed = null;
        bool narrowsThen = false;
        if (ifStmt.Cond is IsExpr test && test.Target is IdentExpr target && DynamicIs(test, out var tested)) {
            narrowed = (target.Name, tested);
            narrowsThen = true;
        } else if (ifStmt.Cond is UnaryExpr { Op: "!" } unary && unary.Operand is IsExpr inner
                   && inner.Target is IdentExpr innerTarget && DynamicIs(inner, out var innerTested)) {
            narrowed = (innerTarget.Name, innerTested);
            narrowsThen = false;
        }

        string cond = Expr(ifStmt.Cond);
        Line($"if {Paren(cond)} {{");
        _indent++;
        if (narrowed is { } thenOnly && narrowsThen) EmitNarrowedBranch(ifStmt.Then, thenOnly);
        else EmitBlock(ifStmt.Then);
        _indent--;
        Line("}");
        if (ifStmt.Else != null) {
            Line("else {");
            _indent++;
            if (narrowed is { } elseOnly && !narrowsThen) {
                if (ifStmt.Else is BlockStmt elseBlock) EmitNarrowedBranch(elseBlock, elseOnly);
                else if (ifStmt.Else is IfStmt elseIf) EmitNested(elseIf);
            } else if (ifStmt.Else is BlockStmt block) {
                EmitBlock(block);
            } else if (ifStmt.Else is IfStmt nested) {
                EmitNested(nested);
            }
            _indent--;
            Line("}");
        }
    }

    private void EmitNarrowedBranch(BlockStmt body, (string Name, KnType Type) narrowed) {
        // the test already ran, so the downcast is known to succeed; the name keeps its meaning
        string source = Lookup(narrowed.Name)?.Read ?? SafeLocal(Mangle(narrowed.Name));
        string bound = $"__narrow{_temp++}";
        Line($"{Cpp(narrowed.Type)} {bound} = dynamic_cast<{Cpp(narrowed.Type)}>({source});");
        PushScope();
        Bind(narrowed.Name, bound);
        foreach (var stmt in body.Stmts) EmitStmt(stmt);
        PopScope();
    }

    private void EmitNested(IfStmt ifStmt) {
        string cond = Expr(ifStmt.Cond);
        Line($"if {Paren(cond)} {{");
        _indent++;
        EmitBlock(ifStmt.Then);
        _indent--;
        Line("}");
        if (ifStmt.Else != null) {
            Line("else {");
            _indent++;
            if (ifStmt.Else is BlockStmt block) EmitBlock(block);
            else if (ifStmt.Else is IfStmt nested) EmitNested(nested);
            _indent--;
            Line("}");
        }
    }

    /// <summary>
    /// <c>for b := 0; b &lt; 3; b++</c> becomes the C++ loop it already looks like. Three things
    /// have to hold for the head of a C++ <c>for</c> to carry the pieces of a Knot one: each piece
    /// has to be a single expression (so nothing that needs a temporary of its own), the post has
    /// to be an assignment or an increment, and <c>continue</c> has to reach the post - which is
    /// what a C++ <c>for</c> does too. When a piece does need temporaries the loop is emitted with
    /// labels instead, which can hold any number of statements in the same order.
    /// </summary>
    private void EmitFor(ForStmt forStmt) {
        string breakLabel = $"L_break_{_label}";
        string continueLabel = $"L_continue_{_label}";
        _label++;
        Line("{");
        _indent++;
        PushScope();

        string initText = forStmt.Init == null ? "" : Scratch(() => EmitStmt(forStmt.Init));
        // Go 1.22: every iteration gets its own loop variable, so a closure made in the body sees
        // the value that iteration had. With a cell that means a fresh cell per iteration, seeded
        // from the one before.
        var loopVars = new List<string>();
        switch (forStmt.Init) {
            case ShortDeclStmt shortDecl: loopVars.Add(shortDecl.Name); break;
            case LocalVarDecl decl: loopVars.Add(decl.Name); break;
        }
        var swaps = new List<string>();
        foreach (string name in loopVars) {
            if (!_captured.Contains(name)) continue;
            if (Lookup(name) is not { IsCell: true } cell) continue;
            swaps.Add($"{cell.Cpp} = kn_cell<{Cpp(cell.Type)}>({cell.Cpp}->value)");
        }

        string condText = "";
        string condStmts = "";
        if (forStmt.Cond != null) {
            string expression = "";
            condStmts = Scratch(() => { expression = Expr(forStmt.Cond); });
            condText = expression;
        }
        string postStmts = "";
        if (forStmt.Post is AssignStmt or IncDecStmt) postStmts = Scratch(() => EmitStmt(forStmt.Post));

        bool natural = CountStatements(initText) <= 1 && CountStatements(condStmts) == 0
            && (forStmt.Post == null || CountStatements(postStmts) == 1);

        if (natural) {
            string init = initText.Trim().TrimEnd(';');
            string post = postStmts.Trim().TrimEnd(';');
            if (swaps.Count > 0) {
                post = post.Length > 0 ? "(" + string.Join(", ", swaps) + ", " + post + ")" : string.Join(", ", swaps);
            }
            _loops.Push((true, "", ""));
            Line($"for ({init}; {condText}; {post}) {{");
            _indent++;
            EmitBlock(forStmt.Body);
            _indent--;
            Line("}");
            _loops.Pop();
        } else {
            Paste(initText);
            _loops.Push((false, breakLabel, continueLabel));
            Line("for (;;) {");
            _indent++;
            Paste(condStmts);
            if (forStmt.Cond != null) Line($"if (!{Paren(condText)}) goto {breakLabel};");
            EmitBlock(forStmt.Body);
            Line($"{continueLabel}: ;");
            // the next iteration gets its own copy of the loop variable, so the post statement
            // works on the new one and this iteration's closures keep the cell they were given
            foreach (string swap in swaps) Line(swap + ";");
            Paste(postStmts);
            _indent--;
            Line("}");
            _loops.Pop();
            Line($"{breakLabel}: ;");
        }
        _indent--;
        PopScope();
        Line("}");
    }

    /// <summary>Runs part of the emitter against a scratch buffer instead of the function body.</summary>
    private string Scratch(Action emit) {
        var saved = _fn;
        int savedIndent = _indent;
        var buffer = new StringBuilder();
        _fn = buffer;
        _indent = 0;
        try {
            emit();
        } finally {
            _fn = saved;
            _indent = savedIndent;
        }
        return buffer.ToString();
    }

    private static int CountStatements(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Writes statements that were emitted into a scratch buffer back into the body.</summary>
    private void Paste(string text) {
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            Line(line.Trim());
        }
    }

    /// <summary>
    /// <c>for v := range it</c> over an iterator: one call to <c>Next()</c> per iteration, and the
    /// loop ends when the second half of the pair is false. Nothing is labelled - a real
    /// <c>for (;;)</c> with keyword break and continue already means exactly what Knot means.
    /// </summary>
    private void EmitIteratorRange(ForRangeStmt range, RangeIterator iterator) {
        var subjectType = TypeOfNode(range.Subject);
        // Next() answers a (T, bool); the tuple it returns is the one the protocol declared
        var stepType = KnType.TupleOf(new[] { iterator.Element, KnType.Bool });
        string step = TupleCpp(stepType);

        Line("{");
        _indent++;
        PushScope();
        string it = Temp(Cpp(subjectType), Expr(range.Subject));
        NeedCheck(it, $"cannot call method 'Next' on a nil {Escape(TypeNameOf(range.Subject))}", range.Subject);
        _loops.Push((true, "", ""));
        Line("for (;;) {");
        _indent++;
        string pair = Temp(step, $"{it}->Next()");
        Line($"if (!({pair}.f1)) break;");
        if (iterator.Destructured) {
            // the element is a Tuple[A, B]: the two names are its halves. Both real and neither
            // captured, that is one structured binding; otherwise pick the fields out by hand.
            var halves = iterator.Element.Elements!;
            bool both = range.KeyName is not null and not "_" && range.ValueName is not null and not "_";
            bool bindable = both && !_captured.Contains(range.KeyName!) && !_captured.Contains(range.ValueName!);
            if (bindable) {
                string key = SafeLocalName(range.KeyName!);
                string value = SafeLocalName(range.ValueName!);
                Line($"auto [{key}, {value}] = {pair}.f0;");
                Bind(range.KeyName!, key, type: halves[0]);
                Bind(range.ValueName!, value, type: halves[1]);
            } else {
                if (range.KeyName is not null and not "_") {
                    DeclareLocalValue(range.KeyName, halves[0], $"{pair}.f0.f0");
                }
                if (range.ValueName is not null and not "_") {
                    DeclareLocalValue(range.ValueName, halves[1], $"{pair}.f0.f1");
                }
            }
        } else {
            // one value: whichever name the loop wrote gets it
            if (range.KeyName is not null and not "_") {
                DeclareLocalValue(range.KeyName, iterator.Element, $"{pair}.f0");
            }
            if (range.ValueName is not null and not "_") {
                DeclareLocalValue(range.ValueName, iterator.Element, $"{pair}.f0");
            }
        }
        EmitBlock(range.Body);
        _indent--;
        Line("}");
        _loops.Pop();
        _indent--;
        PopScope();
        Line("}");
    }

    /// <summary>
    /// 'for i := range n': n counts 0..n-1. The loop variable is declared inside the body, so it
    /// is per-iteration like every other range variable - and becomes a cell when a closure
    /// captures it.
    /// </summary>
    private void EmitCountRange(ForRangeStmt range) {
        string at = $"__at{_label++}";
        Line("{");
        _indent++;
        PushScope();
        // the loop variable has the type of the count, as in Go: int32 counts in int32
        var countType = TypeOfNode(range.Subject);
        string width = Cpp(countType);
        string count = Temp(width, Expr(range.Subject));
        _loops.Push((true, "", ""));
        Line($"for ({width} {at} = 0; {at} < {count}; {at}++) {{");
        _indent++;
        BindRangeNames(range, countType, at, countType, at);
        EmitBlock(range.Body);
        _indent--;
        Line("}");
        _loops.Pop();
        _indent--;
        PopScope();
        Line("}");
    }

    /// <summary>
    /// 'for i, ch := range s': one iteration per UTF-8 code point. The index is the byte offset
    /// (as Go's is) and the character is a one-character KnString pointing into the same block -
    /// Knot has no rune type, so the character IS a string.
    /// </summary>
    private void EmitStringRange(ForRangeStmt range) {
        string at = $"__at{_label++}";
        Line("{");
        _indent++;
        PushScope();
        string text = Temp("KnString", Expr(range.Subject));
        _loops.Push((true, "", ""));
        Line($"for (kn_int64 {at} = 0; {at} < {text}.len; {at} += kn_utf8_len({text}.data + {at})) {{");
        _indent++;
        // the character is a view into the string's own bytes: no allocation
        string character = $"KnString({text}.data + {at}, kn_utf8_len({text}.data + {at}), {text}.block)";
        BindRangeNames(range, KnType.Int, at, KnType.String, character);
        EmitBlock(range.Body);
        _indent--;
        Line("}");
        _loops.Pop();
        _indent--;
        PopScope();
        Line("}");
    }

    /// <summary>Binds the loop's names: the key gets one expression, the value another.</summary>
    private void BindRangeNames(ForRangeStmt range, KnType keyType, string keyValue,
        KnType valueType, string valueValue) {
        if (range.KeyName is not null and not "_") {
            DeclareLocalValue(range.KeyName, keyType, keyValue);
        }
        if (range.ValueName is not null and not "_") {
            DeclareLocalValue(range.ValueName, valueType, valueValue);
        }
    }

    private void EmitForRange(ForRangeStmt range) {
        if (_info.RangeIteratorAt(range) is { } iterator) {
            EmitIteratorRange(range, iterator);
            return;
        }
        var subjectType = TypeOfNode(range.Subject);
        if (subjectType.Kind is TypeKind.Int or TypeKind.Int32) {
            EmitCountRange(range);
            return;
        }
        if (subjectType.Kind == TypeKind.String) {
            EmitStringRange(range);
            return;
        }
        string breakLabel = $"L_break_{_label}";
        string continueLabel = $"L_continue_{_label}";
        _label++;
        string index = $"__i{_label}";

        Line("{");
        _indent++;
        PushScope();
        _loops.Push((false, breakLabel, continueLabel));

        if (subjectType.Kind == TypeKind.Map) {
            var keyType = subjectType.KeyType!;
            var valueType = subjectType.ElemType!;
            string map = Temp(Cpp(subjectType), "nullptr");
            Line($"{map} = {Expr(range.Subject)};");
            string keys = Temp($"KnList<{Cpp(keyType)}>*", $"KnKeys({map})");
            // the count is taken once, at the top of the loop: the body may append to the list
            string count = Temp("kn_int64", $"KnLen({keys})");
            Line($"kn_int64 {index} = 0;");
            Line("for (;;) {");
            _indent++;
            Line($"if ({index} >= {count}) goto {breakLabel};");
            string key = "";
            if (range.KeyName != null && range.KeyName != "_") {
                key = DeclareLocalValue(range.KeyName, keyType,
                    $"KnAt({keys}, {index}, {Here(range)})");
            }
            if (range.ValueName != null && range.ValueName != "_") {
                string lookup = key.Length > 0 ? IdentName(range.KeyName!)
                    : Temp(Cpp(keyType), $"KnAt({keys}, {index}, {Here(range)})");
                DeclareLocalValue(range.ValueName, valueType,
                    $"KnGet({map}, {lookup}, {Zero(valueType)})");
            }
            EmitBlock(range.Body);
            Line($"{continueLabel}: ;");
            Line($"{index}++;");
            _indent--;
            Line("}");
        } else {
            var elementType = subjectType.ElemType ?? KnType.Int;
            string list = Temp(Cpp(subjectType), "nullptr");
            Line($"{list} = {Expr(range.Subject)};");
            string count = Temp("kn_int64", $"KnLen({list})");
            Line($"kn_int64 {index} = 0;");
            Line("for (;;) {");
            _indent++;
            Line($"if ({index} >= {count}) goto {breakLabel};");
            if (range.KeyName != null && range.KeyName != "_") {
                DeclareLocalValue(range.KeyName, KnType.Int, index);
            }
            if (range.ValueName != null && range.ValueName != "_") {
                DeclareLocalValue(range.ValueName, elementType,
                    $"KnAt({list}, {index}, {Here(range)})");
            }
            EmitBlock(range.Body);
            Line($"{continueLabel}: ;");
            Line($"{index}++;");
            _indent--;
            Line("}");
        }

        _loops.Pop();
        _indent--;
        Line($"{breakLabel}: ;");
        PopScope();
        Line("}");
    }

    /// <summary>
    /// 'defer call(...)': the callee and its arguments are evaluated here - CallText lands them in
    /// temporaries in this body - and the call itself becomes a closure the frame's defer scope
    /// runs on the way out. The closure is allocated in the collected heap, so whatever it
    /// captured stays reachable until it has run.
    /// </summary>
    private void EmitDefer(DeferStmt deferStmt) {
        // The call is captured, not made: what it names is evaluated here and now, into a struct
        // of its own, and the deferred call reads those fields back. So the arguments are frozen
        // where the 'defer' is written (x = 99 afterwards cannot change what is printed), the
        // receiver of a method is frozen with them, and the struct is a type the generator knows -
        // which is the only reason the collector can read it exactly.
        _materialize = true;
        _materialized.Clear();
        string call = CallText(deferStmt.Call);
        _materialize = false;

        string envName = Unique("KnEnvDef");
        var fields = new List<(string Field, string CppType)>();
        var env = new StringBuilder();
        env.Append("/* what one 'defer' captured, so that the call can still be made later */\n");
        env.Append($"struct {envName} {{\n");
        for (int i = 0; i < _materialized.Count; i++) {
            env.Append($"    {_materialized[i].CppType} f{i};\n");
            fields.Add(($"f{i}", _materialized[i].CppType));
        }
        if (_materialized.Count == 0) env.Append("    int unused;\n");
        env.Append("};\n\n");
        _deferEnvs.Append(env);
        EmitTrace(envName, fields);

        // the thunk: the very text the capture produced, with every temporary named after the field
        // it was stored in
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < _materialized.Count; i++) map[_materialized[i].Name] = $"e->f{i}";
        string thunk = Unique("kn_dfthunk");
        var body = new StringBuilder();
        body.Append($"static void {thunk}(void* __env) {{\n");
        body.Append($"    {envName}* e = ({envName}*)__env;\n");
        body.Append($"    (void)e;\n");
        body.Append($"    (void)({ReplaceNames(call, map)});\n");
        body.Append("}\n\n");
        _thunks.Append(body);

        string box = Temp($"{envName}*", $"kn_new<{envName}>()");
        for (int i = 0; i < _materialized.Count; i++) {
            Line($"{box}->f{i} = {_materialized[i].Name};");
        }
        Line($"kn_defer_raw(kn_df, &{thunk}, {box});");
    }

    /// <summary>
    /// Rewrites the names of captured temporaries to the environment fields that hold them. A
    /// member name is left alone (a method may be called t3 as well), and so is anything inside a
    /// string literal.
    /// </summary>
    private static string ReplaceNames(string text, Dictionary<string, string> map) {
        if (map.Count == 0) return text;
        var sb = new StringBuilder();
        int i = 0;
        while (i < text.Length) {
            char c = text[i];
            if (c == '"' || c == '\'') {
                char quote = c;
                sb.Append(c);
                i++;
                while (i < text.Length) {
                    char d = text[i++];
                    sb.Append(d);
                    if (d == '\\' && i < text.Length) { sb.Append(text[i++]); continue; }
                    if (d == quote) break;
                }
                continue;
            }
            if (char.IsLetter(c) || c == '_') {
                int start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                string word = text.Substring(start, i - start);
                if (map.TryGetValue(word, out string? with) && !FollowsMemberAccess(sb)) sb.Append(with);
                else sb.Append(word);
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool FollowsMemberAccess(StringBuilder sb) {
        int k = sb.Length - 1;
        while (k >= 0 && sb[k] == ' ') k--;
        if (k < 0) return false;
        if (sb[k] == '.') return true;
        return sb[k] == '>' && k > 0 && sb[k - 1] == '-';
    }

    private void EmitReturn(ReturnStmt returnStmt) {
        var returnType = _current?.ReturnType ?? KnType.Void;
        if (returnStmt.Values.Count == 0 || returnType.Kind == TypeKind.Void) {
            foreach (var value in returnStmt.Values) Expr(value);
            Line("return;");
            return;
        }
        if (returnStmt.Values.Count == 1) {
            string value = ExprInto(returnStmt.Values[0], returnType);
            Line($"return {value};");
            return;
        }
        // 'return a, b': several values make the tuple the signature promised
        var parts = new List<string>();
        foreach (var value in returnStmt.Values) parts.Add(Expr(value));
        string tuple = TupleCpp(returnType);
        string temp = Temp(tuple, $"{tuple}()");
        for (int i = 0; i < parts.Count; i++) Line($"{temp}.f{i} = {parts[i]};");
        Line($"return {temp};");
    }

    private void EmitMultiAssign(MultiAssignStmt multi) {
        var type = TypeOfNode(multi.Value);
        string value = Expr(multi.Value);
        // 'q, r := f()' is a structured binding when every name is real: one line, and the
        // compiler knows the types. A '_' (or a variable a closure captured, which has to be a
        // cell) falls back to picking the fields out one by one.
        bool bindable = multi.IsDefine && multi.Names.All(n => n != "_" && !_captured.Contains(n));
        if (bindable) {
            string names = string.Join(", ", multi.Names.Select(SafeLocalName));
            Line($"auto [{names}] = {value};");
            foreach (string bound in multi.Names) ForgetNotNull(SafeLocalName(bound));
            var elements = type.Elements ?? Array.Empty<KnType>();
            for (int i = 0; i < multi.Names.Count; i++) {
                Bind(multi.Names[i], SafeLocalName(multi.Names[i]),
                     type: i < elements.Count ? elements[i] : KnType.Int);
            }
            return;
        }
        string tmp = Temp(Cpp(type), value);
        var parts = type.Elements ?? Array.Empty<KnType>();
        for (int i = 0; i < multi.Names.Count; i++) {
            if (multi.Names[i] == "_") continue;
            var elementType = i < parts.Count ? parts[i] : KnType.Int;
            if (multi.IsDefine) {
                DeclareLocalValue(multi.Names[i], elementType, $"{tmp}.f{i}");
            } else {
                Line($"{IdentName(multi.Names[i])} = {tmp}.f{i};");
            }
        }
    }

    private static string SafeLocalName(string knotName) => SafeLocal(Mangle(knotName));

    /// <summary>
    /// Wraps an expression in parentheses unless it is one parenthesised group already. An
    /// operator expression comes out of the emitter as "(a == b)", so an if or a for head that
    /// adds its own pair would read "if ((a == b))".
    /// </summary>
    private static string Paren(string expr) {
        if (expr.Length < 2 || expr[0] != '(' || expr[^1] != ')') return "(" + expr + ")";
        int depth = 0;
        for (int i = 0; i < expr.Length; i++) {
            if (expr[i] == '(') depth++;
            else if (expr[i] == ')') {
                depth--;
                if (depth == 0 && i < expr.Length - 1) return "(" + expr + ")";   // "((a) + (b))" closes early
            }
        }
        return depth == 0 ? expr : "(" + expr + ")";
    }

    private void EmitAssign(AssignStmt assign) {
        var targetType = TypeOfNode(assign.Target);
        string value;
        if (assign.Op == "=") {
            value = ExprInto(assign.Value, targetType);
        } else {
            string left = Expr(assign.Target);
            string right = ExprInto(assign.Value, targetType);
            value = BinaryText(assign.Op.Substring(0, assign.Op.Length - 1), left, right, targetType, assign);
        }
        AssignTo(assign.Target, value);
    }

    /// <summary>Stores a value into whatever the target names.</summary>
    private void AssignTo(Expr target, string value) {
        switch (target) {
            case IdentExpr ident: {
                string assigned = IdentName(ident.Name);
                Line($"{assigned} = {value};");
                ForgetNotNull(assigned);
                break;
            }
            case SelectorExpr selector:
                // a computed property has no slot: assigning to it calls its setter
                if (ComputedProperty(selector) is { Setter: { } setter }) {
                    string receiver = Expr(selector.Target);
                    NeedCheck(receiver, $"cannot write property '{Escape(selector.Name)}' of a nil {Escape(TypeNameOf(selector.Target))}", selector);
                    Line($"{receiver}->{Mangle(setter.Name)}({value});");
                } else {
                    Line($"{FieldAccess(selector, "write")} = {value};");
                }
                break;
            case IndexExpr index:
                EmitIndexAssign(index, value);
                break;
        }
    }

    /// <summary>The property a selector names, when it has hand-written accessors.</summary>
    private PropertyInfo? ComputedProperty(SelectorExpr selector) {
        var targetType = TypeOfNode(selector.Target);
        if (targetType.Kind != TypeKind.Class || targetType.ClassName == null) return null;
        if (!_info.Classes.TryGetValue(targetType.ClassName, out var cls)) return null;
        return cls.PropertyByName.TryGetValue(selector.Name, out var property) && !property.IsAuto ? property : null;
    }

    private void EmitIncDec(IncDecStmt incDec) {
        var targetType = TypeOfNode(incDec.Target);
        string one = targetType.Kind == TypeKind.Float ? "1.0" : "((kn_int64)1)";
        string op = incDec.IsIncrement ? "+" : "-";
        string read = incDec.Target switch {
            IdentExpr ident => IdentName(ident.Name),
            _ => Expr(incDec.Target),
        };
        AssignTo(incDec.Target, BinaryText(op, read, one, targetType, incDec));
    }

    private void EmitIndexAssign(IndexExpr index, string value) {
        var targetType = TypeOfNode(index.Target);
        string target = Expr(index.Target);
        var indices = new List<string>();
        foreach (var i in index.Indices) indices.Add(Expr(i));
        switch (targetType.Kind) {
            case TypeKind.List:
                Line($"KnSet({target}, {indices[0]}, {value}, {Here(index)});");
                break;
            case TypeKind.Map:
                Line($"KnSet({target}, {indices[0]}, {value}, {Here(index)});");
                break;
            default:
                if (IndexerOf(targetType) is { Setter: { } setter }) {
                    NeedCheck(target, $"cannot index a nil {Escape(TypeNameOf(index.Target))}", index);
                    Line($"{target}->{Mangle(setter.Name)}({string.Join(", ", indices)}, {value});");
                }
                break;
        }
    }

    private IndexerInfo? IndexerOf(KnType type) =>
        type.Kind == TypeKind.Class && type.ClassName != null
        && _info.Classes.TryGetValue(type.ClassName, out var cls) ? cls.Indexer : null;

    // ============================================================== expressions

    /// <summary>
    /// An expression's value. With <c>_materialize</c> on, the value is first named in a temporary
    /// of its own: that is what a 'defer' needs, because the arguments have to be captured where the
    /// defer is written and read back later, and what a nested allocation needs, because a value the
    /// collector cannot see - one that is only in a register - is a value an allocation a moment
    /// later may collect. See Rooted() for the same idea without the flag.
    /// </summary>
    private string Expr(Expr expr) => Snapshot(ExprRaw(expr), TypeOfNode(expr));

    /// <summary>
    /// Puts a value in a temporary of its own. While a 'defer' is being captured that is what makes
    /// the value part of the environment the deferred call reads - and the value of a defer is
    /// whatever it was where the 'defer' was written, not where the call finally happens.
    /// </summary>
    private string Snapshot(string text, KnType type) {
        if (!_materialize) return text;
        if (IsConstantText(text)) return text;
        string cppType = Cpp(type);
        if (cppType is "void" or "std::nullptr_t") return text;
        string name = $"t{_temp++}";
        Line($"{cppType} {name} = {text};");
        RootLocal(name, cppType);
        _materialized.Add((name, cppType));
        return name;
    }

    /// <summary>Text that names no value: a number, a keyword, a string or an int constant.</summary>
    private static bool IsConstantText(string text) {
        if (text.Length == 0) return false;
        if (text is "true" or "false" or "nullptr") return true;
        if (text.StartsWith("kn_lit_", StringComparison.Ordinal)) return true;
        char c = text[0];
        return char.IsDigit(c) || c == '-';
    }

    private string ExprRaw(Expr expr) {
        switch (expr) {
            case IntLit intLit: {
                // the checker may have given an integer literal a float type ('1 == 1.0') or an
                // int32 one ('a + 1' where a is int32): the literal has to be that wide, or the
                // addition would promote to int64 and stop wrapping at 32 bits
                var literalType = TypeOfNode(intLit);
                if (literalType.Kind == TypeKind.Float) return FloatLiteral(intLit.Value);
                if (literalType.Kind == TypeKind.Int32) return "((kn_int32)" + IntLiteral(intLit.Value) + ")";
                return IntLiteral(intLit.Value);
            }
            case RuneLit runeLit: return "((kn_int32)" + runeLit.Value + ")";
            case FloatLit floatLit: return FloatLiteral(floatLit.Value);
            case StringLit stringLit: return StringLiteralName(stringLit.Value);
            case BoolLit boolLit: return boolLit.Value ? "true" : "false";
            case NilLit: return "nullptr";
            case IdentExpr ident: return Ident(ident);
            case UnaryExpr unary: return Unary(unary);
            case BinaryExpr binary: return Binary(binary);
            case CallExpr call: return Call(call);
            case SelectorExpr selector: return Selector(selector);
            case IndexExpr index: return IndexRead(index);
            case SliceExpr slice: return SliceRead(slice);
            case ListLitExpr listLit: return ListLiteral(listLit);
            case MapLitExpr mapLit: return MapLiteral(mapLit);
            case TupleLitExpr tupleLit: return TupleLiteral(tupleLit);
            case ClassLitExpr classLit: return ClassLiteral(classLit);
            case IsExpr isExpr: return IsTest(isExpr);
            case FuncLitExpr funcLit: return FunctionLiteral(funcLit);
            default: return "0";
        }
    }

    /// <summary>
    /// Emits an expression that must produce a value of a known type: this is where an untyped
    /// literal is given its concrete C++ type and where 'nil' becomes the zero value.
    /// </summary>
    private string ExprInto(Expr expr, KnType want) {
        if (expr is NilLit) return Zero(want);
        var actual = TypeOfNode(expr);
        if (want.Kind == TypeKind.Nullable && actual.Kind != TypeKind.Nullable) {
            string inner = ExprInto(expr, want.Underlying!);
            string opt = Temp(Cpp(want), Cpp(want) + "()");
            Line($"{opt}.has = true;");
            Line($"{opt}.value = {inner};");
            return opt;
        }
        if (want.Kind == TypeKind.Float && actual.Kind == TypeKind.Int) {
            return "((kn_float64)" + Expr(expr) + ")";
        }
        // a class instance used where its trait is wanted: the upcast is implicit in C++, but a
        // template argument is not deduced through it, so the conversion is spelled out
        if (want.Kind == TypeKind.Trait && actual.Kind == TypeKind.Class) {
            return $"(({Cpp(want)}){Expr(expr)})";
        }
        return Expr(expr);
    }

    private static string IntLiteral(long value) {
        // the most negative int64 has no positive literal in C++: write it as -9223372036854775807 - 1
        if (value == long.MinValue) return "(-9223372036854775807LL - 1)";
        return value.ToString(CultureInfo.InvariantCulture) + "LL";
    }

    private static string FloatLiteral(double value) {
        if (double.IsNaN(value)) return "(0.0 / 0.0)";
        if (double.IsPositiveInfinity(value)) return "(1.0 / 0.0)";
        if (double.IsNegativeInfinity(value)) return "(-1.0 / 0.0)";
        string text = value.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e')) text += ".0";
        return text;
    }

    private string StringLiteralName(string value) {
        if (_literalId.TryGetValue(value, out string? existing)) return existing;
        string name = Unique("kn_lit_" + (_literalId.Count + 1));
        _literalId[value] = name;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder();
        // a literal points at the bytes the compiler already has: no allocation, no copy
        sb.Append($"static constexpr KnString {name}(\"");
        foreach (byte b in bytes) {
            if (b == (byte)'"') sb.Append("\\\"");
            else if (b == (byte)'\\') sb.Append("\\\\");
            else if (b >= 32 && b < 127) sb.Append((char)b);
            else sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
        }
        sb.Append($"\", {bytes.Length});\n");
        _lits.Append(sb);
        return name;
    }

    private static string Escape(string text) {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text) {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c >= 32 && c < 127) sb.Append(c);
            else sb.Append('_');
        }
        return sb.ToString();
    }

    // -------------------------------------------------------------------- names

    private string Ident(IdentExpr ident) {
        Binding? local = Lookup(ident.Name);
        if (local != null) return local.Value.Read;

        string mapped = LocalRef(ident.Name, ident.Pos.File);
        if (_info.Globals.TryGetValue(mapped, out var global) && _globalId.TryGetValue(global.Name, out string? globalId)) {
            return globalId;
        }
        if (_info.Functions.TryGetValue(mapped, out var fn)) return FunctionValue(fn);
        return "0";
    }

    private string IdentName(string name) => Ident(new IdentExpr(default, name));

    private Binding? Lookup(string name) {
        foreach (var scope in _scopes) {
            if (scope.TryGetValue(name, out Binding binding)) return binding;
        }
        return null;
    }

    private string LocalRef(string name, string file) {
        string package = PackageOf(file);
        return package.Length == 0 || package == _info.EntryPackage ? name : package + "." + name;
    }

    private string PackageOf(string? file) =>
        file != null && _info.PackageOfFile.TryGetValue(file, out string? package) ? package : "";

    // ------------------------------------------------------------ unary and binary

    private string Unary(UnaryExpr unary) {
        string operand = Expr(unary.Operand);
        if (unary.Op == "!") return "(!(" + operand + "))";
        var type = TypeOfNode(unary);
        // a lifted negation: an absent operand stays absent
        if (TypeOfNode(unary.Operand).Kind == TypeKind.Nullable) {
            string result = Temp(Cpp(type), Zero(type));
            Line($"if ({operand}.has) {{");
            _indent++;
            Line($"{result}.has = true;");
            Line($"{result}.value = {BinaryText("-", "0", operand + ".value", type.Underlying!, unary)};");
            _indent--;
            Line("}");
            return result;
        }
        if (type.Kind == TypeKind.Float) return "(-(" + operand + "))";
        return "(-" + operand + ")";
    }

    private string Binary(BinaryExpr binary) {
        var leftType = TypeOfNode(binary.Left);
        var rightType = TypeOfNode(binary.Right);
        var resultType = TypeOfNode(binary);

        // 'L ?? R': R is evaluated only when L has no value
        if (binary.Op == "??") return Coalesce(binary, leftType, resultType);
        // '&&' / '||' short-circuit: the right side is only reached when it is needed
        if (binary.Op is "&&" or "||") return ShortCircuit(binary, binary.Op == "&&");
        // 'x == nil' asks whether there is a value at all, not whether it equals something
        if (binary.Op is "==" or "!=" && (binary.Left is NilLit || binary.Right is NilLit)) {
            var other = binary.Left is NilLit ? binary.Right : binary.Left;
            string value = Expr(other);
            string test = TypeOfNode(other).Kind switch {
                TypeKind.Nullable => $"(!({value}).has)",
                // a function value is a pair, not a pointer: no thunk means no function
                TypeKind.Function => $"(({value}).thunk == nullptr)",
                _ => $"(nullptr == {value})",
            };
            return binary.Op == "==" ? test : "(!(" + test + "))";
        }
        if (leftType.Kind == TypeKind.Nullable || rightType.Kind == TypeKind.Nullable) {
            return Lifted(binary, leftType, rightType, resultType);
        }

        // both sides are computed before the operator runs, and a side that allocates would be a
        // collection point with the other side still in a register
        string left = Rooted(Expr(binary.Left), leftType);
        string right = Rooted(Expr(binary.Right), rightType);
        // Knot compares int64 with float64 numerically; C++ would not pick an overload for it
        if (leftType.Kind == TypeKind.Int && rightType.Kind == TypeKind.Float) {
            left = "((kn_float64)" + left + ")";
        } else if (leftType.Kind == TypeKind.Float && rightType.Kind == TypeKind.Int) {
            right = "((kn_float64)" + right + ")";
        }
        // 'a + b' allocates, so its own result has to be reachable before anything else allocates
        return Rooted(BinaryText(binary.Op, left, right, leftType, binary), resultType);
    }

    /// <summary>
    /// <c>L ?? R</c>: R is evaluated only when L has no value - which is why the two sides are
    /// emitted as branches rather than as one expression.
    /// </summary>
    private string Coalesce(BinaryExpr binary, KnType leftType, KnType resultType) {
        string left = Expr(binary.Left);
        string result = Temp(Cpp(resultType), Zero(resultType));
        bool nullable = leftType.Kind == TypeKind.Nullable;
        string test = nullable ? $"{left}.has" : $"({left} != nullptr)";
        string unwrapped = nullable ? $"{left}.value" : left;
        Line($"if {Paren(test)} {{");
        _indent++;
        Line($"{result} = {unwrapped};");
        _indent--;
        Line("} else {");
        _indent++;
        Line($"{result} = {ExprInto(binary.Right, resultType)};");
        _indent--;
        Line("}");
        return result;
    }

    /// <summary>'a &amp;&amp; b' / 'a || b': the right side is only reached when it is needed.</summary>
    private string ShortCircuit(BinaryExpr binary, bool isAnd) {
        string left = Expr(binary.Left);
        string result = Temp("kn_bool", isAnd ? "false" : "true");
        Line(isAnd ? $"if ({Paren(left)}) {{" : $"if (!{Paren(left)}) {{");
        _indent++;
        Line($"{result} = {Expr(binary.Right)};");
        _indent--;
        Line("}");
        return result;
    }

    /// <summary>
    /// The lifted operators, with C#'s rules: an operand without a value makes arithmetic yield
    /// an absent Nullable and a relational comparison yield false.
    /// </summary>
    private string Lifted(BinaryExpr binary, KnType leftType, KnType rightType, KnType resultType) {
        var valueType = resultType.Kind == TypeKind.Nullable
            ? resultType.Underlying!
            : leftType.Kind == TypeKind.Nullable ? leftType.Underlying! : rightType.Underlying!;
        string left = OptOf(binary.Left, leftType, valueType);
        string right = OptOf(binary.Right, rightType, valueType);

        // equality compares the two optionals: both absent counts as equal, like nil == nil
        if (binary.Op is "==" or "!=") {
            return Temp("kn_bool", $"({left} {binary.Op} {right})");
        }

        bool arithmetic = resultType.Kind == TypeKind.Nullable;
        string result = arithmetic
            ? Temp(Cpp(resultType), Cpp(resultType) + "()")
            : Temp("kn_bool", "false");
        Line($"if ({left}.has && {right}.has) {{");
        _indent++;
        string value = BinaryText(binary.Op, $"{left}.value", $"{right}.value", valueType, binary);
        if (arithmetic) {
            Line($"{result}.has = true;");
            Line($"{result}.value = {value};");
        } else {
            Line($"{result} = {value};");
        }
        _indent--;
        Line("}");
        return result;
    }

    /// <summary>An operand of a lifted operator as a Nullable: '<c>kn_some(x)</c>' when it is not one.</summary>
    private string OptOf(Expr expr, KnType actual, KnType valueType) {
        if (actual.Kind == TypeKind.Nullable) {
            string opt = Expr(expr);
            if (actual.Underlying!.Kind == valueType.Kind && actual.Underlying.Display == valueType.Display) {
                return opt;
            }
            return Temp($"KnOpt<{Cpp(valueType)}>", $"kn_opt_as<{Cpp(valueType)}>({opt})");
        }
        string value = ExprInto(expr, valueType);
        return Temp($"KnOpt<{Cpp(valueType)}>", $"kn_some({value})");
    }

    /// <summary>
    /// One binary operator, as the C++ operator it is. The only thing that cannot be an operator
    /// is the check Knot puts in front of integer division: it is emitted as a statement, so the
    /// expression itself stays 'a / b'. Signed arithmetic wraps because the generated program is
    /// compiled with -fwrapv - without it, C++ would call the overflow undefined and the compiler
    /// would be free to optimise the wrap away.
    /// </summary>
    private string BinaryText(string op, string left, string right, KnType type, Node at) {
        bool isFloat = type.Kind == TypeKind.Float;
        switch (op) {
            case "/":
            case "%":
                if (!isFloat) Line($"if ({right} == 0) kn_fail({Here(at)}, \"integer division by zero\");");
                return $"({left} {op} {right})";
            case "&&": return $"({left} && {right})";
            case "||": return $"({left} || {right})";
            default: return $"({left} {op} {right})";
        }
    }

    // ------------------------------------------------------------------ literals

    private string ListLiteral(ListLitExpr lit) {
        var type = TypeOfNode(lit);
        var elementType = type.ElemType ?? KnType.Int;
        var items = new List<string>();
        foreach (var item in lit.Items) items.Add(Rooted(ExprInto(item, elementType), elementType));
        string temp = Temp(Cpp(type), $"kn_new<KnList<{Cpp(elementType)}>>()");
        foreach (string item in items) Line($"KnPush({temp}, {item});");
        return temp;
    }

    private string MapLiteral(MapLitExpr lit) {
        var type = TypeOfNode(lit);
        var keyType = type.KeyType ?? KnType.String;
        var valueType = type.ElemType ?? KnType.Int;
        var keys = new List<string>();
        var values = new List<string>();
        foreach (var entry in lit.Entries) {
            keys.Add(Rooted(ExprInto(entry.Key, keyType), keyType));
            values.Add(Rooted(ExprInto(entry.Value, valueType), valueType));
        }
        string temp = Temp(Cpp(type), $"kn_new<KnMap<{Cpp(keyType)}, {Cpp(valueType)}>>()");
        for (int i = 0; i < keys.Count; i++) {
            Line($"KnSet({temp}, {keys[i]}, {values[i]}, {Here(lit)});");
        }
        return temp;
    }

    /// <summary>
    /// A tuple literal is an aggregate: the elements are evaluated left to right into temporaries
    /// (Knot's order), then braced into the struct in one statement.
    /// </summary>
    private string TupleLiteral(TupleLitExpr lit) {
        var type = TypeOfNode(lit);
        var elements = type.Elements ?? Array.Empty<KnType>();
        string name = TupleCpp(type);
        var values = new List<string>();
        for (int i = 0; i < lit.Items.Count; i++) {
            var elementType = i < elements.Count ? elements[i] : KnType.Int;
            values.Add(Rooted(ExprInto(lit.Items[i].Value, elementType), elementType));
        }
        return Temp(name, $"{name}{{{string.Join(", ", values)}}}");
    }

    private string ClassLiteral(ClassLitExpr lit) {
        var type = TypeOfNode(lit);
        string cls = ClassName(type.ClassName!);
        _info.Classes.TryGetValue(type.ClassName ?? "", out var info);
        var assignments = new List<(string Name, bool IsSetter, string Value)>();
        int positional = 0;
        foreach (var init in lit.Inits) {
            // a positional initializer names a backing slot by its index; a named one names a
            // property, which may be a computed one - and those are written through their setter
            string name = init.Name ?? (info != null && positional < info.Fields.Count
                ? info.Fields[positional].Name : "f" + positional);
            if (init.Name == null) positional++;
            PropertyInfo? property = null;
            if (info != null) info.PropertyByName.TryGetValue(name, out property);
            var fieldType = property?.Type
                ?? (info != null && info.FieldByName.TryGetValue(name, out var field)
                    ? field.Type : TypeOfNode(init.Value));
            bool setter = property != null && !property.IsAuto && property.Setter != null;
            string member = setter ? Mangle(property!.Setter!.Name) : Mangle(name);
            assignments.Add((member, setter, Rooted(ExprInto(init.Value, fieldType), fieldType)));
        }
        string temp = Temp(Cpp(type), $"kn_new<{cls}>()");
        foreach (var (name, setter, value) in assignments) {
            Line(setter ? $"{temp}->{name}({value});" : $"{temp}->{name} = {value};");
        }
        return temp;
    }

    /// <summary>
    /// A function literal. What it captures is decided here, where the enclosing scope is known:
    /// a free name that is a local becomes a cell pointer in the environment, and everything else
    /// (a global, a named function) needs no capture at all - which is why a literal that captures
    /// nothing allocates no environment.
    /// </summary>
    private string FunctionLiteral(FuncLitExpr lit) {
        if (_info.LiteralAt(lit) is not { } info) return "0";
        var type = TypeOfNode(lit);
        string fnType = FunctionValueCpp(type);

        var captures = new List<(string Name, KnType Type)>();
        foreach (string name in FreeNames(lit).OrderBy(n => n, StringComparer.Ordinal)) {
            var binding = Lookup(name);
            if (binding == null) continue;                    // a global or a function: no capture
            if (!binding.Value.IsCell) continue;              // not a local of the enclosing function
            captures.Add((name, binding.Value.Type));
        }
        _literalCaptures[info] = captures;

        string env = "nullptr";
        if (captures.Count > 0) {
            string envName = EnvType(info);
            EmitEnvStruct(envName, captures);
            env = Temp($"{envName}*", $"kn_new<{envName}>()");
            for (int i = 0; i < captures.Count; i++) {
                string cell = Lookup(captures[i].Name)!.Value.Cpp;
                Line($"{env}->c{i} = {cell};");
            }
        }

        string temp = Temp(fnType, "{}");
        Line($"{temp}.thunk = &{FuncName(info)};");
        Line($"{temp}.env = {env};");
        Line($"{temp}.name = \"{Escape(info.Name)}\";");
        return temp;
    }

    /// <summary>
    /// A named function (or a function literal) as a value: the program calls the function
    /// directly, and only a value needs the uniform <c>(void* env, args...)</c> shape.
    /// </summary>
    private string FunctionValue(FuncInfo fn) {
        var type = KnType.FunctionOf(fn.ParamTypes.ToList(), fn.ReturnType);
        string fnType = FunctionValueCpp(type);
        string thunk = ThunkFor(fn);
        string temp = Temp(fnType, "{}");
        Line($"{temp}.thunk = &{thunk};");
        Line($"{temp}.env = nullptr;");
        Line($"{temp}.name = \"{Escape(fn.Name)}\";");
        return temp;
    }

    private string ThunkFor(FuncInfo fn) {
        if (_thunkId.TryGetValue(fn, out string? existing)) return existing;
        string name = Unique("knft_" + Mangle(fn.Name));
        _thunkId[fn] = name;
        var sb = new StringBuilder();
        sb.Append($"static {Cpp(fn.ReturnType)} {name}(void* env");
        for (int i = 0; i < fn.ParamTypes.Length; i++) sb.Append($", {Cpp(fn.ParamTypes[i])} a{i}");
        sb.Append(") {\n    (void)env;\n");
        string args = string.Join(", ", Enumerable.Range(0, fn.ParamTypes.Length).Select(i => $"a{i}"));
        // an extern function is C's: its thunk has to call what the declaration named
        string target = fn.IsExtern ? fn.ExternName! : FuncName(fn);
        if (fn.ReturnType.Kind == TypeKind.Void) sb.Append($"    {target}({args});\n}}\n\n");
        else sb.Append($"    return {target}({args});\n}}\n\n");
        _thunks.Append(sb);
        return name;
    }

    // ----------------------------------------------------------------- selectors

    private string Selector(SelectorExpr selector) {
        // a package-qualified name is one entity, not a member access
        if (_info.PackageRefOf(selector) is { } resolved) return ResolvedName(resolved);
        var targetType = TypeOfNode(selector.Target);
        var resultType = TypeOfNode(selector);

        // Nullable[T].Value and .HasValue
        if (targetType.Kind == TypeKind.Nullable) {
            string opt = Expr(selector.Target);
            if (selector.Name == "HasValue") return Temp("kn_bool", $"{opt}.has");
            return Temp(Cpp(resultType), $"{opt}.value");
        }
        if (targetType.Kind == TypeKind.Tuple) {
            int index = _info.TupleIndexOf(selector) is var i && i >= 0 ? i : 0;
            string tuple = Expr(selector.Target);
            return Temp(Cpp(resultType), $"{tuple}.f{index}");
        }
        if (targetType.Kind == TypeKind.Class) {
            // inside a '?.' chain a nil target is not an error: the chain yields nil
            if (MayBeNil(selector)) {
                string target = Expr(selector.Target);
                return Guarded(target, resultType, () => PropertyRead(selector, target));
            }
            return Temp(Cpp(resultType), FieldAccess(selector, "read"));
        }
        return "0";
    }

    /// <summary>True for a node that sits in a '?.' chain and may therefore hold no value.</summary>
    private bool MayBeNil(Node node) =>
        _info.IsNullable(node) || (node is SelectorExpr selector && selector.IsNullSafe);

    /// <summary>
    /// 'a?.b': when the chain's target turns out to be nil the node yields the zero value - nil
    /// for a reference, an absent Nullable for a value type - and the access is skipped.
    /// </summary>
    private string Guarded(string target, KnType resultType, Func<string> access) {
        if (resultType.Kind == TypeKind.Void) {
            Line($"if ({target} != nullptr) {{");
            _indent++;
            Line(access() + ";");
            _indent--;
            Line("}");
            return "0";
        }
        string result = Temp(Cpp(resultType), Zero(resultType));
        Line($"if ({target} != nullptr) {{");
        _indent++;
        string value = access();
        if (resultType.Kind == TypeKind.Nullable) {
            Line($"{result}.has = true;");
            Line($"{result}.value = {value};");
        } else {
            Line($"{result} = {value};");
        }
        _indent--;
        Line("}");
        return result;
    }

    /// <summary>The property as an expression: the backing field, or the getter of a computed one.</summary>
    private string PropertyRead(SelectorExpr selector, string target) {
        _info.Classes.TryGetValue(TypeOfNode(selector.Target).ClassName ?? "", out var cls);
        if (cls != null && cls.PropertyByName.TryGetValue(selector.Name, out var property) && !property.IsAuto) {
            return $"{target}->{Mangle(property.Getter?.Name ?? selector.Name + "__get")}()";
        }
        return $"{target}->{Mangle(selector.Name)}";
    }

    /// <summary>
    /// The C++ lvalue for a property, with the check that turns a nil receiver into the runtime
    /// error Knot promises instead of a crash.
    /// </summary>
    private string FieldAccess(SelectorExpr selector, string what) {
        string target = Expr(selector.Target);
        string verb = what == "write" ? "write property" : "read property";
        NeedCheck(target, $"cannot {verb} '{Escape(selector.Name)}' of a nil {Escape(TypeNameOf(selector.Target))}", selector);
        return PropertyRead(selector, target);
    }

    private string IndexRead(IndexExpr index) {
        var targetType = TypeOfNode(index.Target);
        string target = Expr(index.Target);
        var indices = new List<string>();
        foreach (var i in index.Indices) indices.Add(Expr(i));
        switch (targetType.Kind) {
            case TypeKind.List:
                return Temp(Cpp(TypeOfNode(index)), $"KnAt({target}, {indices[0]}, {Here(index)})");
            case TypeKind.String:
                // s[i] is the byte at offset i, as a number
                return Temp("kn_int64", $"kn_str_at({target}, {indices[0]}, {Here(index)})");
            case TypeKind.Map: {
                var valueType = targetType.ElemType ?? KnType.Int;
                return Temp(Cpp(valueType), $"KnGet({target}, {indices[0]}, {Zero(valueType)})");
            }
            default:
                if (IndexerOf(targetType) is { Getter: { } getter }) {
                    NeedCheck(target, $"cannot index a nil {Escape(TypeNameOf(index.Target))}", index);
                    return Temp(Cpp(TypeOfNode(index)), $"{target}->{Mangle(getter.Name)}({string.Join(", ", indices)})");
                }
                return "0";
        }
    }

    /// <summary>'s[from:to]': a substring in byte offsets; an omitted side is 0 or len(s).</summary>
    private string SliceRead(SliceExpr slice) {
        string target = Temp("KnString", Expr(slice.Target));
        string from = slice.From == null ? "((kn_int64)0)" : Expr(slice.From);
        string to = slice.To == null ? $"{target}.len" : Expr(slice.To);
        return Temp("KnString", $"kn_str_slice({target}, {from}, {to}, {Here(slice)})");
    }

    // --------------------------------------------------------------------- calls

    private string Call(CallExpr call) {
        string text = CallText(call);
        var type = TypeOfNode(call);
        // a void call is a statement, not something to store
        if (type.Kind == TypeKind.Void || text == "0") {
            if (text != "0") Line(text + ";");
            return "0";
        }
        return Temp(Cpp(type), text);
    }

    /// <summary>The call itself; the arguments have already landed in temporaries by the time it returns.</summary>
    private string CallText(CallExpr call) {
        // 'Show(a)': an upcast to a trait. A class derives from its trait's base, so the conversion
        // is a cast - and there is nothing to call.
        if (call.IsConversion) return $"(({Cpp(TypeOfNode(call))}){Expr(call.Args[0])})";
        // The checker resolved this call to one function instance: a function of an imported
        // package, or a method of a builtin container, which is the same thing once it has been
        // turned into a call of the generic function that implements it. Either way the instance
        // name is the answer, whatever the call looks like.
        if (_info.PackageRefOf(call) is { } exact) {
            var exactFn = FindFunction(exact, call);
            if (exactFn != null) return CallFunction(exactFn, call);
        }
        if (call.Callee is IdentExpr ident) {
            var local = Lookup(ident.Name);
            if (local != null) return InvokeValue(local.Value.Read, call);
            if (LanguageSurface.IsBuiltinFunction(ident.Name)) return Builtin(ident.Name, call);
            if (ident.Name is "int64" or "int32" or "float64" or "bool" or "string") return Conversion(ident.Name, call);
            string mapped = LocalRef(ident.Name, ident.Pos.File);
            var fn = FindFunction(mapped, call);
            if (fn != null) return CallFunction(fn, call);
            // inside a static function, a sibling static is called without the class name
            if (_current is { IsStatic: true, Owner: { } owner }) {
                string sibling = LocalRef(owner.Name + "." + ident.Name, ident.Pos.File);
                if (_info.Functions.TryGetValue(sibling, out var siblingFn)) return CallFunction(siblingFn, call);
            }
            if (_info.Globals.TryGetValue(mapped, out var global)) return InvokeValue(_globalId[global.Name], call);
            return "0";
        }
        if (call.Callee is SelectorExpr selector) {
            if (_info.PackageRefOf(selector) is { } resolved) {
                var fn = FindFunction(resolved, call);
                return fn != null ? CallFunction(fn, call) : "0";
            }
            // A qualified callee whose qualifier is not a value: 'Point.new(3, 4)' is a static
            // function and 'box.Wrap[string]("hi")' is another package's - both are stored as a
            // program function under their qualified name, with no receiver to pass.
            if (selector.Target is IdentExpr qualifier && Lookup(qualifier.Name) == null) {
                string raw = qualifier.Name + "." + selector.Name;
                var qualified = FindFunction(raw, call)
                    ?? FindFunction(LocalRef(raw, qualifier.Pos.File), call);
                if (qualified != null) return CallFunction(qualified, call);
            }
            var targetType = TypeOfNode(selector.Target);
            if (targetType.Kind == TypeKind.Trait) return CallTraitMethod(selector, call);
            if (targetType.Kind == TypeKind.Class) {
                _info.Classes.TryGetValue(targetType.ClassName ?? "", out var cls);
                if (cls != null && cls.Methods.TryGetValue(selector.Name, out var method)) {
                    // a static function is called through the class name and has no receiver
                    if (method.IsStatic) return CallFunction(method, call);
                    // inside a '?.' chain a nil receiver skips the call entirely - arguments and all
                    if (selector.IsNullSafe || _info.IsNullable(call)) {
                        string target = Expr(selector.Target);
                        return Guarded(target, TypeOfNode(call),
                            () => $"{target}->{Mangle(method.Name)}({ArgumentList(call, method.ParamTypes)})");
                    }
                    return CallMethod(selector, method, call);
                }
                if (cls != null && cls.PropertyByName.TryGetValue(selector.Name, out var property)) {
                    string getter = FieldAccess(selector, "read");
                    return InvokeValue(getter, call);
                }
                if (cls != null && cls.FieldByName.ContainsKey(selector.Name)) {
                    string field = FieldAccess(selector, "read");
                    return InvokeValue(field, call);
                }
                return "0";
            }
            return InvokeValue(Expr(call.Callee), call);
        }
        return InvokeValue(Expr(call.Callee), call);
    }

    /// <summary>The argument list of a call, each argument converted to the parameter's type.</summary>
    private string ArgumentList(CallExpr call, KnType[] parameters, bool externCall = false) {
        var args = new List<string>();
        for (int i = 0; i < call.Args.Count; i++) {
            var want = i < parameters.Length ? parameters[i] : TypeOfNode(call.Args[i]);
            if (externCall) args.Add(ExternArg(call.Args[i], want));
            else args.Add(Rooted(ExprInto(call.Args[i], want), want));
        }
        return string.Join(", ", args);
    }

    private string CallFunction(FuncInfo fn, CallExpr call) {
        string name = fn.IsExtern ? fn.ExternName! : FuncName(fn);
        string text = $"{name}({ArgumentList(call, fn.ParamTypes, fn.IsExtern)})";
        if (fn.IsExtern && fn.ReturnType.Kind == TypeKind.String) return $"kn_str_from_c({text})";
        return text;
    }

    private string ExternArg(Expr arg, KnType want) {
        if (want.Kind == TypeKind.String) {
            string value = Expr(arg);
            return $"kn_c_str({value})";
        }
        if (want.Kind == TypeKind.Bool) return $"((int){Expr(arg)})";
        return ExprInto(arg, want);
    }

    private string CallMethod(SelectorExpr selector, FuncInfo method, CallExpr call) {
        string target = Expr(selector.Target);
        NeedCheck(target, $"cannot call method '{Escape(selector.Name)}' on a nil {Escape(TypeNameOf(selector.Target))}", selector);
        return $"{target}->{Mangle(method.Name)}({ArgumentList(call, method.ParamTypes)})";
    }

    private string CallTraitMethod(SelectorExpr selector, CallExpr call) {
        var targetType = TypeOfNode(selector.Target);
        KnType[] parameters = Array.Empty<KnType>();
        // A method of a trait the receiver's trait builds on is declared by that other trait, and a
        // class derives from both bases: the cast is dynamic_cast, which adjusts the pointer, where a
        // static cast between two unrelated bases is undefined behaviour.
        string ownerType = "";
        if (targetType.TraitName != null && _info.Traits.TryGetValue(targetType.TraitName, out var trait)
            && trait.MethodOf(selector.Name, out var declared) is { } method) {
            parameters = method.ParamTypes;
            if (declared.Name != trait.Name) ownerType = Cpp(KnType.Trait(declared.Name));
        }
        string Through(string receiver) => ownerType.Length == 0
            ? $"{receiver}->{Mangle(selector.Name)}({ArgumentList(call, parameters)})"
            : $"dynamic_cast<{ownerType}>({receiver})->{Mangle(selector.Name)}({ArgumentList(call, parameters)})";
        // inside a '?.' chain a nil receiver skips the call entirely, arguments and all
        if (selector.IsNullSafe || _info.IsNullable(call)) {
            string receiver = Expr(selector.Target);
            return Guarded(receiver, TypeOfNode(call), () => Through(receiver));
        }
        string target = Expr(selector.Target);
        NeedCheck(target, $"cannot call method '{Escape(selector.Name)}' on a nil {Escape(TypeNameOf(selector.Target))}", selector);
        return Through(target);
    }

    private string InvokeValue(string callee, CallExpr call) {
        var type = TypeOfNode(call.Callee);
        // the callee may reach here as a bare name (CallText looks a local up itself), so it is
        // captured here as well - a 'defer f(...)' on a function value has to freeze which function
        callee = Snapshot(callee, type);
        var args = new List<string>();
        for (int i = 0; i < call.Args.Count; i++) {
            var want = type.FunctionParams != null && i < type.FunctionParams.Count
                ? type.FunctionParams[i] : TypeOfNode(call.Args[i]);
            args.Add(Rooted(ExprInto(call.Args[i], want), want));
        }
        string list = args.Count > 0 ? ", " + string.Join(", ", args) : "";
        return $"{callee}.thunk({callee}.env{list})";
    }

    private FuncInfo? FindFunction(string mapped, CallExpr call) {
        // a generic function is instantiated per call site: the checker stored the instance under
        // its name with the type arguments written after it
        if (call.TypeArgs.Count > 0) {
            string instance = mapped + "[" + string.Join(", ", call.TypeArgs.Select(t => t.ToString())) + "]";
            if (_info.Functions.TryGetValue(instance, out var generic)) return generic;
        }
        return _info.Functions.TryGetValue(mapped, out var fn) ? fn : null;
    }

    // ------------------------------------------------------------------ builtins

    private string Builtin(string name, CallExpr call) {
        switch (name) {
            case "print":
            case "println": {
                var args = new List<string>();
                foreach (var arg in call.Args) args.Add(Expr(arg));
                return $"kn_{name}({string.Join(", ", args)})";
            }
            case "len":
                return $"KnLen({Expr(call.Args[0])})";
            case "append": {
                var listType = TypeOfNode(call.Args[0]);
                string list = Expr(call.Args[0]);
                string value = ExprInto(call.Args[1], listType.ElemType ?? KnType.Int);
                return $"KnPush({list}, {value})";
            }
            case "has": {
                var mapType = TypeOfNode(call.Args[0]);
                string map = Expr(call.Args[0]);
                string key = ExprInto(call.Args[1], mapType.KeyType ?? KnType.String);
                return $"KnHas({map}, {key})";
            }
            case "delete": {
                var mapType = TypeOfNode(call.Args[0]);
                string map = Expr(call.Args[0]);
                string key = ExprInto(call.Args[1], mapType.KeyType ?? KnType.String);
                Line($"KnDel({map}, {key});");
                return "0";
            }
            case "keys": return $"KnKeys({Expr(call.Args[0])})";
            case "values": return $"KnValues({Expr(call.Args[0])})";
            case "str": return $"kn_str_of({Expr(call.Args[0])})";
            case "parseFloat": return $"kn_parse_float({Expr(call.Args[0])})";
            case "panic": {
                string value = Expr(call.Args[0]);
                Line($"kn_panic_value({value}, {Here(call)});");
                return "0";
            }
        }
        return "0";
    }

    private string Conversion(string name, CallExpr call) {
        var source = TypeOfNode(call.Args[0]);
        switch (name) {
            case "int64":
                if (source.Kind == TypeKind.String) return $"kn_str_to_int({Expr(call.Args[0])}, {Here(call)})";
                return source.Kind is TypeKind.Float or TypeKind.Int32
                    ? $"((kn_int64)({Expr(call.Args[0])}))" : Expr(call.Args[0]);
            case "int32":
                return $"((kn_int32)({Expr(call.Args[0])}))";
            case "float64":
                if (source.Kind == TypeKind.String) return $"kn_str_to_float({Expr(call.Args[0])}, {Here(call)})";
                return $"((kn_float64)({Expr(call.Args[0])}))";
            case "bool":
                return $"((kn_bool)({Expr(call.Args[0])}))";
            case "string":
                return $"kn_str_of({Expr(call.Args[0])})";
        }
        return Expr(call.Args[0]);
    }

    // ----------------------------------------------------------------- type tests

    private bool DynamicIs(IsExpr isExpr, out KnType tested) {
        tested = KnType.Bool;
        if (_info.IsCheckAt(isExpr) is not { } check) return false;
        tested = check.Type;
        return !check.Static;
    }

    private string IsTest(IsExpr isExpr) {
        if (_info.IsCheckAt(isExpr) is { } check && check.Static) {
            return check.Result ? "true" : "false";
        }
        string target = Expr(isExpr.Target);
        var wanted = _info.IsCheckAt(isExpr) is { } dynamic ? dynamic.Type : KnType.Bool;
        if (wanted.Kind is TypeKind.Class or TypeKind.Trait) {
            return $"(dynamic_cast<{Cpp(wanted)}>({target}) != nullptr)";
        }
        return "false";
    }

    // ------------------------------------------------------------------- helpers

    /// <summary>Declares a fresh temporary: <c>type name = init;</c></summary>
    /// <summary>How many roots the function being emitted has registered so far.</summary>
    private int _gcSlots;
    /// <summary>The locals and temporaries of the function being emitted that the frame roots.</summary>
    private readonly HashSet<string> _rootedNames = new(StringComparer.Ordinal);
    /// <summary>Locals of this function that live on the stack instead of the collected heap.</summary>
    private readonly HashSet<string> _stackLocals = new(StringComparer.Ordinal);
    /// <summary>
    /// Receiver names already checked for nil at this point in the emitted code. 'a.x' and 'a.y'
    /// ask the same question of the same variable, and the second answer can only be the first one
    /// again - the check is a branch, not a computation. Only a plain name is tracked: 'a.next' is
    /// a field read that an assignment can change, so it is asked every time.
    /// </summary>
    private readonly HashSet<string> _notNull = new(StringComparer.Ordinal);
    /// <summary>What _notNull held before the branch being emitted; a branch may or may not run.</summary>
    private readonly Stack<HashSet<string>> _notNullUndo = new();
    /// <summary>The body the escape analysis is looking at (for the literal-setter check).</summary>
    private BlockStmt? _currentBody;
    /// <summary>Set while a 'defer' is being captured: every value it names becomes a temporary.</summary>
    private bool _materialize;
    /// <summary>The temporaries that capture created, in the order they were made.</summary>
    private readonly List<(string Name, string CppType)> _materialized = new();

    /// <summary>The frame a function opens: a slot array on its own stack plus the guard.</summary>
    /// <summary>
    /// The frame a function opens: a run of _gcSlots roots in the one global array. A function with
    /// no roots gets nothing at all - no frame, no array, no call on entry or exit.
    /// </summary>
    /// <summary>
    /// Puts the frame at the top of the function body, now that the body has said how many roots it
    /// registers. A body with none gets no frame at all.
    /// </summary>
    private void OpenFrame() {
        string decl = FrameDecl();
        if (decl.Length > 0) _fn.Insert(0, $"    {decl}\n");
    }
    private string FrameDecl() => _gcSlots > 0 ? $"GcFrame kn_fr_({_gcSlots});" : "";

    private string Temp(string type, string init) {
        string name = $"t{_temp++}";
        Line($"{type} {name} = {init};");
        RootLocal(name, type);
        return name;
    }

    /// <summary>
    /// A class instance that lives on the stack: the storage is an ordinary C++ local of the
    /// class's own type, and the Knot name is still a pointer to it, so every use in the program
    /// means exactly what it meant before. No allocation, no block header, no root - the analysis
    /// in FindStackLocals has already shown that the address cannot get out of the frame and that
    /// the class holds nothing for the collector to mark.
    /// </summary>
    private void DeclareStackValue(string knotName, KnType type, ClassLitExpr lit) {
        string cls = ClassName(type.ClassName!);
        _info.Classes.TryGetValue(type.ClassName ?? "", out var info);
        string storage = $"kn_st{_temp++}";
        Line($"{cls} {storage}{{}};");
        string local = SafeLocal(Mangle(knotName));
        ForgetNotNull(local);
        Line($"{cls}* {local} = &{storage};");
        Bind(knotName, local, type: type);
        int positional = 0;
        foreach (var init in lit.Inits) {
            string name = init.Name ?? (info != null && positional < info.Fields.Count
                ? info.Fields[positional].Name : "f" + positional);
            if (init.Name == null) positional++;
            // an auto-property is a slot and is written directly; a computed one has no slot, so
            // the write is the setter call it would have been on a heap object
            PropertyInfo? property = null;
            if (info != null) info.PropertyByName.TryGetValue(name, out property);
            var fieldType = property?.Type
                ?? (info != null && info.FieldByName.TryGetValue(name, out var field)
                    ? field.Type : TypeOfNode(init.Value));
            bool setter = property != null && !property.IsAuto && property.Setter != null;
            string member = setter ? Mangle(property!.Setter!.Name) : Mangle(name);
            string value = ExprInto(init.Value, fieldType);
            Line(setter ? $"{storage}.{member}({value});" : $"{storage}.{member} = {value};");
        }
    }
    private string DeclareLocal(string knotName) {
        string name = SafeLocal(Mangle(knotName));
        Bind(knotName, name);
        return name;
    }

    /// <summary>
    /// Declares a local that holds <paramref name="value"/>. A variable a closure captures goes
    /// into a cell instead, so that the closure and this function share one slot.
    /// </summary>
    private string DeclareLocalValue(string knotName, KnType type, string value) {
        string name = SafeLocal(Mangle(knotName));
        ForgetNotNull(name);
        if (_captured.Contains(knotName)) {
            Line($"KnCell<{Cpp(type)}>* {name} = kn_cell<{Cpp(type)}>({value});");
            Bind(knotName, name, isCell: true, type);
            RootLocal(name, $"KnCell<{Cpp(type)}>*");
            return name;
        }
        Line($"{Cpp(type)} {name} = {value};");
        Bind(knotName, name, type: type);
        RootLocal(name, Cpp(type));
        return name;
    }

    /// <summary>
    /// A local name that cannot collide with the names this emitter makes up: temporaries are
    /// <c>t0</c>, <c>t1</c>, ..., loop counters <c>__i3</c>, narrowed bindings <c>__narrow4</c>,
    /// labels <c>L_break_0</c>, the defer scope <c>kn_df</c>, the closure environment <c>__env</c>
    /// and parameters <c>a0</c>. A Knot program is free to use those names itself, so the clash is
    /// settled here instead of hoped away.
    /// </summary>
    private static string SafeLocal(string mangled) {
        if (mangled.Length >= 2 && (mangled[0] == 't' || mangled[0] == 'a') && char.IsDigit(mangled[1])) {
            return "v_" + mangled;
        }
        if (mangled.StartsWith("__", StringComparison.Ordinal)) return "v" + mangled;
        if (mangled.StartsWith("L_", StringComparison.Ordinal)) return "v_" + mangled;
        if (mangled == "kn_df") return "v_kn_df";
        if (mangled == "kn_env") return "v_kn_env";
        return mangled;
    }

    // ------------------------------------------------------------ capture analysis

    /// <summary>
    /// The names a closure body uses but does not declare itself - its free variables. Whether
    /// one of them is actually a local of the surrounding function is decided by the caller, the
    /// only place that knows what is in scope where the literal is written; the rest are globals
    /// and functions, which need no capture at all.
    /// </summary>
    private static HashSet<string> FreeNames(FuncLitExpr literal) {
        var bound = new HashSet<string>(StringComparer.Ordinal) { "this" };
        var free = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in literal.Params) bound.Add(parameter.Name);
        ScanStmt(literal.Body, bound, free);
        return free;
    }

    /// <summary>
    /// Every local of this function that a closure written inside it refers to. Those are the
    /// variables that have to live in a cell rather than on the stack.
    /// </summary>
    /// <summary>
    /// Locals that can live on the stack instead of in the collected heap.
    ///
    /// The rules are deliberately narrow, because everything except "yes" has to be safe:
    ///   - the local is a class instance built by a literal (not a nil, not a copy of something),
    ///   - the class holds no pointer at all, so there is nothing in it for the collector to mark,
    ///   - the name is declared once in the function, so that "every use" means one variable,
    ///   - no use of it lets the address out: only 'x.field' (read or write) and 'x == nil'.
    ///
    /// A use that is not on that list - an argument, a return, an assignment to another variable,
    /// a container or field initialiser, a closure capture, a method call, an 'is' test - puts the
    /// *address* somewhere this function cannot see, and then the object has to be a heap block
    /// like any other. With the address on the stack, the collector could never tell its fields
    /// were still reachable.
    /// </summary>
    private HashSet<string> FindStackLocals(BlockStmt body) {
        _currentBody = body;
        var found = new HashSet<string>(StringComparer.Ordinal);
        var declared = new Dictionary<string, int>(StringComparer.Ordinal);
        var candidates = new List<(string Name, ClassInfo Cls)>();
        CollectStackCandidates(body, declared, candidates);
        foreach (var (name, cls) in candidates) {
            string why = "";
            if (declared.TryGetValue(name, out int count) && count > 1) why = "declared " + count + " times";
            else if (_captured.Contains(name)) why = "captured";
            else if (cls.Fields.Any(f => !IsScalarCpp(Cpp(f.Type)))) why = "has pointer field";
            else if (Leaks(body, name, cls)) why = "leaks";
            else if (LiteralUsesUnsafeSetter(name, cls)) why = "literal calls a setter that keeps this";
            if (Environment.GetEnvironmentVariable("KNOT_ESCAPE_TRACE") == "1")
                Console.Error.WriteLine($"[escape] {name}: {(why.Length == 0 ? "stack" : why)}");
            if (why.Length == 0) found.Add(name);
        }
        return found;
    }

    /// <summary>Every local name declared in the function, and the class literals among them.</summary>
    private void CollectStackCandidates(Stmt? stmt, Dictionary<string, int> declared,
                                        List<(string Name, ClassInfo Cls)> candidates) {
        switch (stmt) {
            case null: return;
            case BlockStmt block:
                foreach (var inner in block.Stmts) CollectStackCandidates(inner, declared, candidates);
                return;
            case LocalVarDecl decl: {
                Count(declared, decl.Name);
                if (decl.Init is ClassLitExpr lit && TypeOfNode(decl) is { Kind: TypeKind.Class } t
                    && _info.Classes.TryGetValue(t.ClassName ?? "", out var cls)) {
                    candidates.Add((decl.Name, cls));
                }
                CollectStackCandidates(decl.Init, declared, candidates);
                return;
            }
            case ShortDeclStmt shortDecl: {
                Count(declared, shortDecl.Name);
                if (shortDecl.Init is ClassLitExpr lit && TypeOfNode(shortDecl) is { Kind: TypeKind.Class } t
                    && _info.Classes.TryGetValue(t.ClassName ?? "", out var cls)) {
                    candidates.Add((shortDecl.Name, cls));
                }
                CollectStackCandidates(shortDecl.Init, declared, candidates);
                return;
            }
            case MultiAssignStmt multi:
                if (multi.IsDefine) foreach (string name in multi.Names) Count(declared, name);
                CollectStackCandidates(multi.Value, declared, candidates);
                return;
            case AssignStmt assign:
                CollectStackCandidates(assign.Target, declared, candidates);
                CollectStackCandidates(assign.Value, declared, candidates);
                return;
            case IncDecStmt incDec: CollectStackCandidates(incDec.Target, declared, candidates); return;
            case ExprStmt exprStmt: CollectStackCandidates(exprStmt.Value, declared, candidates); return;
            case IfStmt ifStmt:
                CollectStackCandidates(ifStmt.Cond, declared, candidates);
                CollectStackCandidates(ifStmt.Then, declared, candidates);
                CollectStackCandidates(ifStmt.Else, declared, candidates);
                return;
            case ForStmt forStmt:
                CollectStackCandidates(forStmt.Init, declared, candidates);
                CollectStackCandidates(forStmt.Cond, declared, candidates);
                CollectStackCandidates(forStmt.Post, declared, candidates);
                CollectStackCandidates(forStmt.Body, declared, candidates);
                return;
            case ForRangeStmt range:
                Count(declared, range.KeyName);
                Count(declared, range.ValueName);
                CollectStackCandidates(range.Subject, declared, candidates);
                CollectStackCandidates(range.Body, declared, candidates);
                return;
            case DeferStmt defer: CollectStackCandidates(defer.Call, declared, candidates); return;
            case ReturnStmt ret:
                foreach (var value in ret.Values) CollectStackCandidates(value, declared, candidates);
                return;
        }
    }

    /// <summary>An expression cannot declare a local of this function, so there is nothing to find
    /// in one - only declarations make candidates.</summary>
    private void CollectStackCandidates(Expr? expr, Dictionary<string, int> declared,
                                       List<(string Name, ClassInfo Cls)> candidates) { }

    /// <summary>
    /// Does this local's literal initialiser fill a computed property whose setter could keep the
    /// receiver? (The setter runs on the object being built, so it sees the address before the
    /// variable is even bound.)
    /// </summary>
    private bool LiteralUsesUnsafeSetter(string name, ClassInfo cls) {
        ClassLitExpr? lit = FindLiteralInit(_currentBody, name);
        if (lit == null) return false;
        foreach (var init in lit.Inits) {
            if (init.Name == null) continue;
            if (!cls.PropertyByName.TryGetValue(init.Name, out var property)) continue;
            if (property.IsAuto) continue;
            if (!SetterKeepsReceiver(cls, property)) return true;
        }
        return false;
    }

    private ClassLitExpr? FindLiteralInit(Stmt? stmt, string name) {
        switch (stmt) {
            case null: return null;
            case BlockStmt block:
                foreach (var inner in block.Stmts) {
                    var found = FindLiteralInit(inner, name);
                    if (found != null) return found;
                }
                return null;
            case LocalVarDecl decl:
                if (decl.Name == name && decl.Init is ClassLitExpr l1) return l1;
                return FindLiteralInit(decl.Init, name);
            case ShortDeclStmt shortDecl:
                if (shortDecl.Name == name && shortDecl.Init is ClassLitExpr l2) return l2;
                return FindLiteralInit(shortDecl.Init, name);
            case IfStmt ifStmt:
                return FindLiteralInit(ifStmt.Then, name) ?? FindLiteralInit(ifStmt.Else, name);
            case ForStmt forStmt:
                return FindLiteralInit(forStmt.Init, name) ?? FindLiteralInit(forStmt.Body, name);
            case ForRangeStmt range: return FindLiteralInit(range.Body, name);
            default: return null;
        }
    }

    private ClassLitExpr? FindLiteralInit(Expr? expr, string name) => null;

    private static void Count(Dictionary<string, int> declared, string name) {
        if (string.IsNullOrEmpty(name)) return;
        declared.TryGetValue(name, out int count);
        declared[name] = count + 1;
    }

    /// <summary>
    /// Does this use of the name let the address out of the frame? Only 'x.field' (read or write)
    /// and 'x == nil' / 'x != nil' are allowed; everything else leaks.
    /// </summary>
    private bool Leaks(Stmt? stmt, string name, ClassInfo cls) {
        switch (stmt) {
            case null: return false;
            case BlockStmt block:
                foreach (var inner in block.Stmts) if (Leaks(inner, name, cls)) return true;
                return false;
            case LocalVarDecl decl: return Leaks(decl.Init, name, cls);
            case ShortDeclStmt shortDecl: return Leaks(shortDecl.Init, name, cls);
            case MultiAssignStmt multi:
                if (!multi.IsDefine && multi.Names.Contains(name)) return true;
                return Leaks(multi.Value, name, cls);
            case AssignStmt assign:
                if (assign.Target is SelectorExpr sel && sel.Target is IdentExpr owner && owner.Name == name)
                    return !IsFieldOf(cls, sel.Name) || Leaks(assign.Value, name, cls);
                return Leaks(assign.Target, name, cls) || Leaks(assign.Value, name, cls);
            case IncDecStmt incDec:
                if (incDec.Target is SelectorExpr inc && inc.Target is IdentExpr incOwner && incOwner.Name == name)
                    return !IsFieldOf(cls, inc.Name);
                return Leaks(incDec.Target, name, cls);
            case ExprStmt exprStmt: return Leaks(exprStmt.Value, name, cls);
            case IfStmt ifStmt:
                return Leaks(ifStmt.Cond, name, cls) || Leaks(ifStmt.Then, name, cls) || Leaks(ifStmt.Else, name, cls);
            case ForStmt forStmt:
                return Leaks(forStmt.Init, name, cls) || Leaks(forStmt.Cond, name, cls)
                    || Leaks(forStmt.Post, name, cls) || Leaks(forStmt.Body, name, cls);
            case ForRangeStmt range:
                return Leaks(range.Subject, name, cls) || Leaks(range.Body, name, cls);
            case DeferStmt defer: return Leaks(defer.Call, name, cls);
            case ReturnStmt ret:
                foreach (var value in ret.Values) if (Leaks(value, name, cls)) return true;
                return false;
            default: return false;
        }
    }

    private bool Leaks(Expr? expr, string name, ClassInfo cls) {
        switch (expr) {
            case null: return false;
            case IdentExpr ident: return ident.Name == name;
            case SelectorExpr selector:
                // 'x.field' is a use that stays inside the object
                if (selector.Target is IdentExpr owner && owner.Name == name) return !IsFieldOf(cls, selector.Name);
                return Leaks(selector.Target, name, cls);
            case BinaryExpr binary:
                // 'x == nil' / 'x != nil' asks nothing of the address
                if (binary.Op is "==" or "!=" &&
                    ((binary.Left is IdentExpr l && l.Name == name && binary.Right is NilLit) ||
                     (binary.Right is IdentExpr r && r.Name == name && binary.Left is NilLit))) return false;
                return Leaks(binary.Left, name, cls) || Leaks(binary.Right, name, cls);
            case UnaryExpr unary: return Leaks(unary.Operand, name, cls);
            case CallExpr call:
                // a method call hands 'this' to code this function cannot see
                if (call.Callee is SelectorExpr csel && csel.Target is IdentExpr cowner && cowner.Name == name)
                    return true;
                if (Leaks(call.Callee, name, cls)) return true;
                foreach (var arg in call.Args) if (Leaks(arg, name, cls)) return true;
                return false;
            case IsExpr isExpr: return Leaks(isExpr.Target, name, cls);
            case IndexExpr index:
                if (Leaks(index.Target, name, cls)) return true;
                foreach (var part in index.Indices) if (Leaks(part, name, cls)) return true;
                return false;
            case SliceExpr slice:
                return Leaks(slice.Target, name, cls) || Leaks(slice.From, name, cls) || Leaks(slice.To, name, cls);
            case ListLitExpr listLit:
                foreach (var item in listLit.Items) if (Leaks(item, name, cls)) return true;
                return false;
            case MapLitExpr mapLit:
                foreach (var entry in mapLit.Entries)
                    if (Leaks(entry.Key, name, cls) || Leaks(entry.Value, name, cls)) return true;
                return false;
            case TupleLitExpr tupleLit:
                foreach (var item in tupleLit.Items) if (Leaks(item.Value, name, cls)) return true;
                return false;
            case ClassLitExpr classLit:
                foreach (var init in classLit.Inits) if (Leaks(init.Value, name, cls)) return true;
                return false;
            case FuncLitExpr literal: {
                // a closure is a value that can outlive the frame: any use inside one leaks
                var bound = new HashSet<string>(StringComparer.Ordinal) { "this" };
                foreach (var parameter in literal.Params) bound.Add(parameter.Name);
                var free = new HashSet<string>(StringComparer.Ordinal);
                ScanStmt(literal.Body, bound, free);
                return free.Contains(name);
            }
            default: return false;
        }
    }

    private static bool IsFieldOf(ClassInfo cls, string member) => cls.FieldByName.ContainsKey(member);

    /// <summary>
    /// The nil check in front of one access. Emitted the first time a variable is dereferenced in
    /// a straight line of code, skipped after that: if the check would fail it has already failed,
    /// so the later uses cannot see a different answer.
    /// </summary>
    private void NeedCheck(string target, string message, Node node) {

        if (_notNull.Contains(target)) return;
        Line($"kn_need({target}, \"{message}\", {Here(node)});");
        if (IsPlainName(target)) _notNull.Add(target);
    }

    private static bool IsPlainName(string text) {
        if (text.Length == 0) return false;
        for (int i = 0; i < text.Length; i++) {
            char c = text[i];
            if (c == '_' || char.IsLetterOrDigit(c)) continue;
            return false;
        }
        return true;
    }

    /// <summary>Entering a branch: what it learns about a variable is not known afterwards.</summary>
    private void PushNotNull() => _notNullUndo.Push(new HashSet<string>(_notNull, StringComparer.Ordinal));

    private void PopNotNull() {
        if (_notNullUndo.Count == 0) return;
        _notNull.Clear();
        foreach (string name in _notNullUndo.Pop()) _notNull.Add(name);
    }

    /// <summary>A variable was assigned: whatever was known about it is gone, inside and outside
    /// the branches being emitted.</summary>
    private void ForgetNotNull(string name) {
        if (name.Length == 0) return;
        _notNull.Remove(name);
        foreach (var snapshot in _notNullUndo) snapshot.Remove(name);
    }

    /// <summary>
    /// Can the setter of a computed property run against an object on the stack? It receives
    /// 'this', so it is only safe when its body keeps the receiver to itself - the same rule that
    /// decides whether a local may live on the stack at all.
    /// </summary>
    private bool SetterKeepsReceiver(ClassInfo cls, PropertyInfo property) {
        if (property.Setter == null) return true;
        var body = property.Setter.Decl.Body;
        if (body == null) return false;
        if (Leaks(body, "this", cls)) return false;
        string? receiver = property.Setter.ReceiverName;
        if (!string.IsNullOrEmpty(receiver) && receiver != "this" && Leaks(body, receiver!, cls)) return false;
        return true;
    }
    private static HashSet<string> CapturedNames(BlockStmt body) {
        var captured = new HashSet<string>(StringComparer.Ordinal);
        var literals = new List<FuncLitExpr>();
        CollectLiterals(body, literals);
        foreach (var literal in literals) {
            foreach (string name in FreeNames(literal)) captured.Add(name);
        }
        return captured;
    }

    private static void CollectLiterals(Stmt? stmt, List<FuncLitExpr> into) {
        switch (stmt) {
            case null: return;
            case BlockStmt block:
                foreach (var inner in block.Stmts) CollectLiterals(inner, into);
                return;
            case LocalVarDecl decl: CollectLiterals(decl.Init, into); return;
            case ShortDeclStmt shortDecl: CollectLiterals(shortDecl.Init, into); return;
            case MultiAssignStmt multi: CollectLiterals(multi.Value, into); return;
            case AssignStmt assign:
                CollectLiterals(assign.Target, into);
                CollectLiterals(assign.Value, into);
                return;
            case IncDecStmt incDec: CollectLiterals(incDec.Target, into); return;
            case ExprStmt exprStmt: CollectLiterals(exprStmt.Value, into); return;
            case IfStmt ifStmt:
                CollectLiterals(ifStmt.Cond, into);
                CollectLiterals(ifStmt.Then, into);
                CollectLiterals(ifStmt.Else, into);
                return;
            case ForStmt forStmt:
                CollectLiterals(forStmt.Init, into);
                CollectLiterals(forStmt.Cond, into);
                CollectLiterals(forStmt.Post, into);
                CollectLiterals(forStmt.Body, into);
                return;
            case ForRangeStmt range:
                CollectLiterals(range.Subject, into);
                CollectLiterals(range.Body, into);
                return;
            case DeferStmt defer: CollectLiterals(defer.Call, into); return;
            case ReturnStmt ret:
                foreach (var value in ret.Values) CollectLiterals(value, into);
                return;
        }
    }

    private static void CollectLiterals(Expr? expr, List<FuncLitExpr> into) {
        switch (expr) {
            case null: return;
            case FuncLitExpr literal:
                into.Add(literal);
                CollectLiterals(literal.Body, into);
                return;
            case UnaryExpr unary: CollectLiterals(unary.Operand, into); return;
            case BinaryExpr binary:
                CollectLiterals(binary.Left, into);
                CollectLiterals(binary.Right, into);
                return;
            case CallExpr call:
                CollectLiterals(call.Callee, into);
                foreach (var arg in call.Args) CollectLiterals(arg, into);
                return;
            case SelectorExpr selector: CollectLiterals(selector.Target, into); return;
            case IsExpr isExpr: CollectLiterals(isExpr.Target, into); return;
            case IndexExpr index:
                CollectLiterals(index.Target, into);
                foreach (var part in index.Indices) CollectLiterals(part, into);
                return;
            case SliceExpr slice:
                CollectLiterals(slice.Target, into);
                CollectLiterals(slice.From, into);
                CollectLiterals(slice.To, into);
                return;
            case ListLitExpr listLit:
                foreach (var item in listLit.Items) CollectLiterals(item, into);
                return;
            case MapLitExpr mapLit:
                foreach (var entry in mapLit.Entries) {
                    CollectLiterals(entry.Key, into);
                    CollectLiterals(entry.Value, into);
                }
                return;
            case TupleLitExpr tupleLit:
                foreach (var item in tupleLit.Items) CollectLiterals(item.Value, into);
                return;
            case ClassLitExpr classLit:
                foreach (var init in classLit.Inits) CollectLiterals(init.Value, into);
                return;
        }
    }

    /// <summary>Walks a statement collecting free names, adding what it declares to `bound`.</summary>
    private static void ScanStmt(Stmt? stmt, HashSet<string> bound, HashSet<string> free) {
        switch (stmt) {
            case null: return;
            case BlockStmt block: {
                var inner = new HashSet<string>(bound, StringComparer.Ordinal);
                foreach (var child in block.Stmts) ScanStmt(child, inner, free);
                return;
            }
            case LocalVarDecl decl:
                ScanExpr(decl.Init, bound, free);
                bound.Add(decl.Name);
                return;
            case ShortDeclStmt shortDecl:
                ScanExpr(shortDecl.Init, bound, free);
                bound.Add(shortDecl.Name);
                return;
            case MultiAssignStmt multi:
                ScanExpr(multi.Value, bound, free);
                if (multi.IsDefine) foreach (string name in multi.Names) bound.Add(name);
                return;
            case AssignStmt assign:
                ScanExpr(assign.Target, bound, free);
                ScanExpr(assign.Value, bound, free);
                return;
            case IncDecStmt incDec: ScanExpr(incDec.Target, bound, free); return;
            case ExprStmt exprStmt: ScanExpr(exprStmt.Value, bound, free); return;
            case IfStmt ifStmt:
                ScanExpr(ifStmt.Cond, bound, free);
                ScanStmt(ifStmt.Then, bound, free);
                ScanStmt(ifStmt.Else, bound, free);
                return;
            case ForStmt forStmt: {
                var inner = new HashSet<string>(bound, StringComparer.Ordinal);
                ScanStmt(forStmt.Init, inner, free);
                ScanExpr(forStmt.Cond, inner, free);
                ScanStmt(forStmt.Post, inner, free);
                ScanStmt(forStmt.Body, inner, free);
                return;
            }
            case ForRangeStmt range:
                ScanExpr(range.Subject, bound, free);
                ScanStmt(range.Body, bound, free);
                return;
            case DeferStmt defer: ScanExpr(defer.Call, bound, free); return;
            case ReturnStmt ret:
                foreach (var value in ret.Values) ScanExpr(value, bound, free);
                return;
        }
    }

    private static void ScanExpr(Expr? expr, HashSet<string> bound, HashSet<string> free) {
        switch (expr) {
            case null: return;
            case IdentExpr ident:
                if (!bound.Contains(ident.Name)) free.Add(ident.Name);
                return;
            case FuncLitExpr literal: {
                // a literal inside this one captures from the same outer scope, so its free names
                // are free here too, but what it declares is its own
                var inner = new HashSet<string>(bound, StringComparer.Ordinal) { "this" };
                foreach (var parameter in literal.Params) inner.Add(parameter.Name);
                ScanStmt(literal.Body, inner, free);
                return;
            }
            case UnaryExpr unary: ScanExpr(unary.Operand, bound, free); return;
            case BinaryExpr binary:
                ScanExpr(binary.Left, bound, free);
                ScanExpr(binary.Right, bound, free);
                return;
            case CallExpr call:
                ScanExpr(call.Callee, bound, free);
                foreach (var arg in call.Args) ScanExpr(arg, bound, free);
                return;
            case SelectorExpr selector: ScanExpr(selector.Target, bound, free); return;
            case IsExpr isExpr: ScanExpr(isExpr.Target, bound, free); return;
            case IndexExpr index:
                ScanExpr(index.Target, bound, free);
                foreach (var part in index.Indices) ScanExpr(part, bound, free);
                return;
            case SliceExpr slice:
                ScanExpr(slice.Target, bound, free);
                ScanExpr(slice.From, bound, free);
                ScanExpr(slice.To, bound, free);
                return;
            case ListLitExpr listLit:
                foreach (var item in listLit.Items) ScanExpr(item, bound, free);
                return;
            case MapLitExpr mapLit:
                foreach (var entry in mapLit.Entries) {
                    ScanExpr(entry.Key, bound, free);
                    ScanExpr(entry.Value, bound, free);
                }
                return;
            case TupleLitExpr tupleLit:
                foreach (var item in tupleLit.Items) ScanExpr(item.Value, bound, free);
                return;
            case ClassLitExpr classLit:
                foreach (var init in classLit.Inits) ScanExpr(init.Value, bound, free);
                return;
        }
    }

    private void Bind(string knotName, string cppName, bool isCell = false, KnType? type = null) =>
        _scopes.Peek()[knotName] = new Binding(cppName, isCell, type ?? KnType.Error);

    private void PushScope() => _scopes.Push(new Dictionary<string, Binding>(StringComparer.Ordinal));
    private void PopScope() => _scopes.Pop();

    private static string Here(Node node) =>
        $"{{\"{Escape(Path.GetFileName(node.Pos.File))}\", {node.Pos.Line}, {node.Pos.Column}}}";

    private void Line(string text) => _fn.Append(' ', _indent * 4).Append(text).Append('\n');

    private KnType TypeOfNode(Node node) =>
        _info.TypeOf(node) is { } type ? Normalize(type) : KnType.Error;

    private static KnType Normalize(KnType type) => type.Kind switch {
        TypeKind.UntypedInt => KnType.Int,
        TypeKind.UntypedFloat => KnType.Float,
        _ => type,
    };

    private string TypeNameOf(Expr expr) {
        var type = TypeOfNode(expr);
        return type.Kind == TypeKind.Error ? "value" : type.Display;
    }

    private string ResolvedName(string resolved) {
        if (_info.Functions.TryGetValue(resolved, out var fn)) return FunctionValue(fn);
        if (_info.Globals.TryGetValue(resolved, out var global) && _globalId.TryGetValue(global.Name, out string? id)) return id;
        return "0";
    }

    // ---------------------------------------------------------------------- main

    private string MainFunction() {
        var entry = _info.Functions.TryGetValue("main", out var direct)
            ? direct
            : _info.Functions.Values.FirstOrDefault(f => f.Name == "main");
        var sb = new StringBuilder();
        sb.Append("int main() {\n");
        sb.Append("    try {\n");
        sb.Append("        kn_stdout_binary();   /* '\\n' stays one byte, as it is in the interpreter */\n");
        sb.Append("        kn_gc_init();\n");
        sb.Append("        kn_gc_register_globals(kn_global_roots, kn_global_root_count_generated);\n");
        sb.Append("        kn_globals_init();\n");
        if (entry != null) sb.Append($"        {FuncName(entry)}();\n");
        sb.Append("    } catch (const KnPanic& e) {\n");
        sb.Append("        kn_report_panic(e);\n");
        sb.Append("    } catch (const KnRuntimeError& e) {\n");
        sb.Append("        kn_report_fail(e);\n");
        sb.Append("    }\n");
        sb.Append("    return 0;\n");
        sb.Append("}\n");
        return sb.ToString();
    }
}
