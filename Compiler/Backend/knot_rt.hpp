// knot_rt.hpp - the runtime a generated Knot program includes.
//
// C++20, one header, no dependency beyond the standard library (plus bdwgc with --gc). Everything
// the language needs at run time lives here: the four scalars, the containers, panic, defer, and
// the printer that makes 'str' and 'println' agree with the interpreter byte for byte.
//
// Two rules shape it:
//   - a value whose type the program knows is a plain C++ value, not a boxed one: there is no
//     tagged union anywhere in this file, and the operators are C++'s own (a + b, a < b);
//   - a block that can hold a pointer must be one the collector can see. A block that provably
//     holds no pointer may be an atomic one, which the collector does not scan at all.
#ifndef KNOT_RT_HPP
#define KNOT_RT_HPP

#include <cerrno>
#include <chrono>
#include <cstdint>
#include <thread>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <new>
#include <compare>
#include <string>
#include <string_view>
#include <utility>
#include <vector>
#include <algorithm>

#ifdef _WIN32
#include <fcntl.h>   /* _O_BINARY */
#include <io.h>      /* _setmode */
#endif

/* ===================================================================== scalars */

/* The basic types of the language are plain C types behind a name, so int64 arithmetic in the
   generated code is int64 arithmetic. */
using kn_int64 = int64_t;
using kn_int32 = int32_t;   /* also what a rune literal ('a') is */
using kn_float64 = double;
using kn_bool = bool;

/* ======================================================================== time */

/* The two calls the standard library's std/time is built on: the wall clock and sleeping.
   <chrono> and <thread> are the standard library, so neither needs a platform header or a
   library to link - on Windows they are the same code the interpreter's C# answers.

   They are the only functions in this header with C linkage: an 'extern func' in Knot becomes an
   extern "C" declaration in the generated file, and the definition has to be the same symbol.
   std/time is what declares them, so a program that does not import it emits neither. */
extern "C" kn_int64 kn_time_now_ms() {
    using namespace std::chrono;
    return (kn_int64)duration_cast<milliseconds>(system_clock::now().time_since_epoch()).count();
}

extern "C" void kn_time_sleep_ms(kn_int64 ms) {
    if (ms > 0) std::this_thread::sleep_for(std::chrono::milliseconds((long long)ms));
}


/* ========================================================== stopping a program */

/* Where a runtime error came from. Written `{"file.knot", 12, 5}` at the call site. */
struct KnPos {
    const char* file = "";
    int line = 0;
    int column = 0;
};

/* Two different things stop a program, and they are not the same thing:
     - panic(value)      the program saying "stop"                        -> exit code 2
     - a runtime error   indexing past a list, a nil dereference, ...    -> exit code 1
   Both are C++ exceptions, so both unwind the stack - which is what runs the defers of every
   frame on the way out. The message is copied into malloc'd memory at the moment it is thrown:
   a C++ exception object lives in the C++ runtime's own heap, which the collector does not
   scan, so it must never point at a collected object. */

struct KnPanic        { char* message; KnPos pos; };
struct KnRuntimeError { char* message; KnPos pos; };

static char* kn_copy_message(const char* message) {
    size_t n = std::strlen(message) + 1;
    char* copy = (char*)std::malloc(n);
    if (copy) std::memcpy(copy, message, n);
    return copy;
}

[[noreturn]] static void kn_panic(KnPos pos, const char* message) {
    throw KnPanic{kn_copy_message(message), pos};
}

[[noreturn]] static void kn_fail(KnPos pos, const char* message) {
    throw KnRuntimeError{kn_copy_message(message), pos};
}

/* The one message every checked index shares, so a list, a string and a byte all say the same
   thing when the index is out of range. */
[[noreturn]] static void kn_index_fail(kn_int64 index, kn_int64 length, KnPos pos) {
    char msg[128];
    std::snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld",
                  (long long)index, (long long)length);
    kn_fail(pos, msg);
}

/* The only two places that write to stderr: whatever was buffered on stdout goes out first, so
   the printed output of the program ends where the program ended. */
[[noreturn]] static void kn_report_panic(const KnPanic& e) {
    std::fflush(stdout);
    std::fprintf(stderr, "%s:%d:%d: panic: %s\n", e.pos.file, e.pos.line, e.pos.column,
                 e.message ? e.message : "");
    /* a --debug build prints the Knot call stack here (see CppEmitter.DebugHooks) */
    std::fflush(stderr);
    std::exit(2);
}

[[noreturn]] static void kn_report_fail(const KnRuntimeError& e) {
    std::fflush(stdout);
    std::fprintf(stderr, "%s:%d:%d: runtime error: %s\n", e.pos.file, e.pos.line, e.pos.column,
                 e.message ? e.message : "");
    std::fflush(stderr);
    std::exit(1);
}

[[noreturn]] static void kn_oom() {
    std::fflush(stdout);
    std::fputs("panic: out of memory\n", stderr);
    std::exit(2);
}

/* ================================================================== allocation */

#ifdef KNOT_GC
#include <gc.h>
/* The Boehm collector is conservative: every word on the stack, in a register or in the data
   segment that looks like a pointer to a collected block keeps that block alive. That matches
   the value model here exactly - a Knot program keeps its values in locals and in the containers
   it put them into - so no root has to be registered by hand.
   GC_MALLOC hands back cleared memory, so kn_alloc is calloc's drop-in replacement. */
static void* kn_alloc(size_t n) {
    void* p = GC_MALLOC(n);
    if (!p) kn_oom();
    return p;
}
static void* kn_alloc_atomic(size_t n) {
    void* p = GC_MALLOC_ATOMIC(n);
    if (!p) kn_oom();
    return p;
}
#else
/* Without the collector nothing is ever freed: a Knot program allocates and exits, and a
   leaking arena is both simpler and impossible to get wrong. '--gc' is what turns collection
   on, and it changes nothing about the code that is generated - only these two functions. */
static void* kn_alloc(size_t n) {
    void* p = std::calloc(1, n);
    if (!p) kn_oom();
    return p;
}
static void* kn_alloc_atomic(size_t n) { return kn_alloc(n); }
#endif

/* An object is placed, never destroyed: whatever its constructor sets up is there for as long as
   anything can still reach the object, and then the block is simply reclaimed. */
template <class T, class... A>
static T* kn_new(A&&... args) {
    return new (kn_alloc(sizeof(T))) T(std::forward<A>(args)...);
}

/* ====================================================== what the collector sees */

/* A block handed to the collector carries a description of which of its words are pointers. The
   three shapes below are all of them:
     - Atomic   no pointer inside: a string's bytes, a List[int64] buffer. Never walked.
     - Fixed    a fixed set of pointer slots at known offsets: a class instance, a closure's
                environment, a KnCell. The offsets come from offsetof, i.e. from the C++ compiler
                that laid the object out - never from the compiler that generated the code.
     - Array    a run of elements, each described by another GcDesc ('elem'). How many is not part
                of the description: it is whatever the block's size says, so one static descriptor
                serves every List[T] buffer of every length. */
enum class GcKind : uint8_t { Atomic, Fixed, Array };

struct GcDesc {
    GcKind         kind;
    uint16_t       stride;    /* Array: bytes per element */
    uint16_t       nslots;    /* Fixed: how many pointer slots */
    const GcDesc*  elem;      /* Array: what one element looks like */
    const uint16_t* slots;    /* Fixed: their offsets */
};

static const GcDesc kGcAtomic{ GcKind::Atomic, 0, 0, nullptr, nullptr };

/* KnTrace<T> says how a T is scanned. The primary template is 'no pointers' - true for every
   scalar - and the specialisations below cover the types that do hold pointers. A program adds one
   specialisation per class and per closure environment (see the generated code). */
template <class T> struct KnTrace {
    static constexpr kn_bool has_ptrs = false;
    static const GcDesc* desc() { return &kGcAtomic; }
    /* The descriptor of a *buffer* of T: one array of them. */
    static const GcDesc* array_desc() {
        static const GcDesc a{ GcKind::Array, (uint16_t)sizeof(T), 0, desc(), nullptr };
        return &a;
    }
};

/* A buffer: n bytes, made of elements described by 'elem'. Without the collector the description
   is only carried along and never read. */
static void* kn_alloc_array(std::size_t bytes, const GcDesc* elem) {
    (void)elem;
    return kn_alloc(bytes);
}

/* ============================================================ growable array */

/* A growable array of T, owned by Knot rather than by the standard library. Three fields and one
   buffer - and the buffer is an ordinary block of the heap everything else lives on, handed to the
   collector with the element descriptor. That is the whole reason it exists: std::vector keeps its
   buffer behind three implementation-defined pointers (begin/end/cap), two of which point *inside*
   the buffer, so a collector could neither find the buffer's start nor walk its elements.
   'KnTrace<T>::array_desc()' tells the collector what the elements are - which is how a List[Point]
   has its KnPoint* slots scanned while a List[int64] is an atomic block that is never walked. */
template <class T> struct KnVec {
    T*       data = nullptr;
    kn_int64 len  = 0;
    kn_int64 cap  = 0;

    kn_int64 size() const { return len; }
    T& operator[](std::size_t i) { return data[i]; }
    const T& operator[](std::size_t i) const { return data[i]; }

    void reserve(kn_int64 want) {
        if (want <= cap) return;
        kn_int64 ncap = cap ? cap * 2 : 8;
        while (ncap < want) ncap *= 2;
        T* next = (T*)kn_alloc_array((std::size_t)ncap * sizeof(T), KnTrace<T>::array_desc());
        for (kn_int64 i = 0; i < len; i++) next[i] = data[i];
        data = next;             /* the old buffer is garbage; the collector reclaims it */
        cap = ncap;
    }
    void push_back(const T& value) {
        reserve(len + 1);
        data[len++] = value;
    }
    /* Removes one element, keeping the order of the rest (the map relies on it). */
    void erase_at(kn_int64 at) {
        for (kn_int64 i = at; i + 1 < len; i++) data[i] = data[i + 1];
        len--;
    }
};

/* ============================================================ captured variables */

/* A variable a closure captures lives in a cell: one slot in the collected heap that the function
   and every closure over it point at. That is what capture by reference means - both sides read
   and write the same slot - and it is also why a loop that makes a closure per iteration has to
   make a fresh cell for each one. */
template <class T> struct KnCell {
    T value;
};

template <class T> static KnCell<T>* kn_cell(const T& v) {
    KnCell<T>* cell = kn_new<KnCell<T>>();
    cell->value = v;
    return cell;
}


/* ======================================================================= defer */

/* 'defer call(...)' evaluates the callee and its arguments where it is written and runs the call
   when the enclosing function returns - on every return path, and while a panic unwinds, last in
   first out. Each function that defers anything holds one KnDeferScope. The actions are closures
   placed in the collected heap (so what they captured stays reachable), and it is the destructor
   - not a call next to the return - that runs them: that is the one place reached both on a
   normal return and while the stack is unwinding, which is exactly Go's rule. */

struct KnDeferEntry { void (*run)(void* env); void* env; };

class KnDeferScope {
public:
    KnVec<KnDeferEntry> pending;

    KnDeferScope() = default;

    ~KnDeferScope() {
        for (std::size_t i = pending.size(); i > 0; i--) {
            /* Nothing may escape a destructor: the C++ runtime would call std::terminate. A defer
               that stops the program while another one is unwinding stops it right here. */
            try {
                pending[i - 1].run(pending[i - 1].env);
            } catch (const KnPanic& e) {
                kn_report_panic(e);
            } catch (const KnRuntimeError& e) {
                kn_report_fail(e);
            } catch (...) {
                std::fputs("panic: a deferred call failed\n", stderr);
                std::exit(2);
            }
        }
    }

private:
    KnDeferScope(const KnDeferScope&) = delete;
    KnDeferScope& operator=(const KnDeferScope&) = delete;
};

template <class F> static void kn_defer_call(void* env) { (*(F*)env)(); }

template <class F> static void kn_defer(KnDeferScope& scope, F action) {
    F* env = (F*)kn_alloc(sizeof(F));
    new (env) F(action);
    scope.pending.push_back(KnDeferEntry{&kn_defer_call<F>, env});
}

/* ===================================================================== strings */

/* A string is an immutable run of UTF-8 bytes with its length in front of it: len(s) is O(1) and
   the bytes are never re-scanned. The two words ARE the value - copying a string copies the pair,
   not the bytes - so `a + b`, `a == b` and `a < b` are ordinary operators and there is nothing to
   dereference. The bytes live in one atomic (unscanned) block, which costs the collector nothing
   however long the string is. */
class KnString {
public:
    const char* data = "";
    kn_int64 len = 0;

    constexpr KnString() = default;
    constexpr KnString(const char* bytes, kn_int64 length) : data(bytes), len(length) {}

    kn_int64 Len() const { return len; }
    const char* CStr() const { return data ? data : ""; }
    std::string_view View() const { return std::string_view(CStr(), (std::size_t)len); }

    /* Copies the bytes into the collected heap. */
    static KnString New(const char* bytes, kn_int64 length) {
        char* copy = (char*)kn_alloc_atomic((std::size_t)length + 1);
        if (length > 0) std::memcpy(copy, bytes, (std::size_t)length);
        copy[length] = 0;
        return KnString(copy, length);
    }

    /* Contents, not addresses. Ordering is the ordinal order of the UTF-8 bytes, i.e. code point
       order. (.NET compares UTF-16 code units instead, which differs only for characters above
       U+FFFF - never for text that is actually used.) */
    kn_bool operator==(const KnString& other) const { return View() == other.View(); }
    std::strong_ordering operator<=>(const KnString& other) const {
        int c = View().compare(other.View());
        return c < 0 ? std::strong_ordering::less
             : c > 0 ? std::strong_ordering::greater
                     : std::strong_ordering::equal;
    }
};

/* 'a + b' concatenates: one block, the bytes of both, in order. */
static KnString operator+(const KnString& a, const KnString& b) {
    kn_int64 n = a.len + b.len;
    char* bytes = (char*)kn_alloc_atomic((std::size_t)n + 1);
    if (a.len > 0) std::memcpy(bytes, a.data, (std::size_t)a.len);
    if (b.len > 0) std::memcpy(bytes + a.len, b.data, (std::size_t)b.len);
    bytes[n] = 0;
    return KnString(bytes, n);
}

/* The byte length of the UTF-8 code point that starts at p: 1 for ASCII, 2/3/4 by the leading
   byte. A byte that starts nothing valid counts as one, so a walk over malformed text still
   terminates - which is what 'for i, ch := range s' needs. */
static kn_int64 kn_utf8_len(const char* p) {
    unsigned char c = (unsigned char)*p;
    if (c < 0x80) return 1;
    if ((c >> 5) == 0x06) return 2;
    if ((c >> 4) == 0x0E) return 3;
    if ((c >> 3) == 0x1E) return 4;
    return 1;
}

/* s[i]: the byte at offset i, as a number. A string is a sequence of UTF-8 bytes and its length is
   a byte length, so the index is a byte offset - the same one a range loop hands out. */
static kn_int64 kn_str_at(const KnString& s, kn_int64 i, KnPos pos) {
    if (i < 0 || i >= s.len) kn_index_fail(i, s.len, pos);
    return (kn_int64)(unsigned char)s.data[i];
}

/* s[from:to]: the bytes in [from, to) as a string of its own. Both ends have to fall between two
   characters - a substring that cut one in half would not be text - and the two ends may be given
   as a byte offset from a range loop or from kn_str_index. */
static KnString kn_str_slice(const KnString& s, kn_int64 from, kn_int64 to, KnPos pos) {
    if (from < 0 || to > s.len || from > to) {
        char msg[128];
        std::snprintf(msg, sizeof msg, "slice bounds out of range [%lld:%lld] with length %lld",
                      (long long)from, (long long)to, (long long)s.len);
        kn_fail(pos, msg);
    }
    for (kn_int64 i = 0; i < from; ) {
        kn_int64 width = kn_utf8_len(s.data + i);
        if (i + width > from) {
            char msg[128];
            std::snprintf(msg, sizeof msg,
                          "slice bounds are not on a character boundary: offset %lld of a %lld-byte string",
                          (long long)from, (long long)s.len);
            kn_fail(pos, msg);
        }
        i += width;
    }
    for (kn_int64 i = 0; i < to; ) {
        kn_int64 width = kn_utf8_len(s.data + i);
        if (i + width > to) {
            char msg[128];
            std::snprintf(msg, sizeof msg,
                          "slice bounds are not on a character boundary: offset %lld of a %lld-byte string",
                          (long long)to, (long long)s.len);
            kn_fail(pos, msg);
        }
        i += width;
    }
    /* the bytes are already there and never change: a substring is a view, not a copy */
    return KnString(s.data + from, to - from);
}

/* ============================================================== building text */

struct KnBuf {
    std::string text;
    void add(const char* p) { text.append(p); }
    void add(const char* p, std::size_t n) { text.append(p, n); }
    KnString Finish() const { return KnString::New(text.data(), (kn_int64)text.size()); }
};

/* A float64 prints as the shortest text that reads back as the same value (what .NET calls
   "R"): try 15, 16 then 17 significant digits and keep the first that round-trips. */
static void kn_format_float(char* buf, std::size_t cap, kn_float64 d) {
    if (d != d) { std::snprintf(buf, cap, "NaN"); return; }
    if (d == 1.0 / 0.0) { std::snprintf(buf, cap, "Infinity"); return; }
    if (d == -1.0 / 0.0) { std::snprintf(buf, cap, "-Infinity"); return; }
    for (int prec = 15; prec <= 17; prec++) {
        std::snprintf(buf, cap, "%.*g", prec, d);
        if (std::strtod(buf, nullptr) == d) break;
    }
    for (char* p = buf; *p; p++) {
        if (*p == 'e') *p = 'E';           /* .NET writes 1E+21, not 1e+21 */
    }
}

/* ============================================================== the C boundary */

/* An 'extern func' crosses into C: a string is a KnString here and a const char* there, and all
   either side needs is a way across. */
static const char* kn_c_str(const KnString& s) { return s.CStr(); }

static KnString kn_str_from_c(const char* text) {
    if (!text) return KnString();
    return KnString::New(text, (kn_int64)std::strlen(text));
}

/* 'int64("123")' / 'float64("1.5")': the whole text has to be a number, or it is a panic. */
static kn_int64 kn_str_to_int(const KnString& s, KnPos pos) {
    if (s.len == 0) kn_panic(pos, "cannot convert an empty string to int64");
    const char* text = s.CStr();
    char* end = nullptr;
    long long value = std::strtoll(text, &end, 10);
    if (end != text + s.len) {
        char msg[256];
        std::snprintf(msg, sizeof msg, "cannot convert \"%s\" to int64", text);
        kn_panic(pos, msg);
    }
    return (kn_int64)value;
}

static kn_float64 kn_str_to_float(const KnString& s, KnPos pos) {
    if (s.len == 0) kn_panic(pos, "cannot convert an empty string to float64");
    const char* text = s.CStr();
    char* end = nullptr;
    double value = std::strtod(text, &end);
    if (end != text + s.len) {
        char msg[256];
        std::snprintf(msg, sizeof msg, "cannot convert \"%s\" to float64", text);
        kn_panic(pos, msg);
    }
    return (kn_float64)value;
}

/* parseFloat: the one native step of strconv.ParseFloat. The text has already been checked in
   Knot to be a plain decimal number, so this is an ordinary correctly rounded parse - the same
   value the interpreter gets from double.Parse. */
static kn_float64 kn_parse_float(const KnString& s) {
    return (kn_float64)std::strtod(s.CStr(), nullptr);
}

/* A receiver that is not there. Every method call, property read and index on a class or a trait
   goes through this first: a virtual call through a null pointer would be undefined behaviour,
   while Knot says it is a runtime error - and with a message that names the member. */
template <class T>
static void kn_need(const T* receiver, const char* what, KnPos pos) {
    if (receiver) return;
    char msg[256];
    std::snprintf(msg, sizeof msg, "nil pointer dereference: %s", what);
    kn_fail(pos, msg);
}

/* Every class the program declares derives from KnObj. It is the only thing the runtime asks of a
   user class, and it is what lets a value whose static type is a trait print as the class it
   really is. */
struct KnObj {
    virtual void kn_print(KnBuf& b, int depth) const = 0;
};

/* ==================================================================== containers */

/* Nullable[T]: a value type that may be absent. Two words, and 'has' is the whole tag - there is
   nothing to unbox. It is an aggregate, so KnOpt<kn_int64>{true, 7} is a value. */
template <class T> struct KnOpt {
    kn_bool has = false;
    T value{};
};

template <class T> static kn_bool operator==(const KnOpt<T>& a, const KnOpt<T>& b) {
    if (a.has != b.has) return false;
    return !a.has || a.value == b.value;
}

/* 'this value, present' - what a plain T becomes where a Nullable[T] is wanted. */
template <class T> static KnOpt<T> kn_some(const T& v) {
    KnOpt<T> o;
    o.has = true;
    o.value = v;
    return o;
}

/* Nullable[int64] where Nullable[float64] is wanted, and the other way round. */
template <class To, class From> static KnOpt<To> kn_opt_as(const KnOpt<From>& o) {
    KnOpt<To> out;
    if (!o.has) return out;
    out.has = true;
    out.value = (To)o.value;
    return out;
}

/* A list is a growable array with reference semantics: `KnList<T>*`, and every variable that
   holds one points at the same elements. `At`/`Set` are the checked access Knot's `xs[i]` means;
   `operator[]` is the unchecked one, for the code that has already checked. */
template <class T> class KnList {
public:
    KnVec<T> items;

    kn_int64 Len() const { return (kn_int64)items.size(); }

    /* These return T by value, not by reference. T can be bool, and std::vector<bool, AnyAllocator>
       is the bit-packed specialisation whatever the allocator is: its operator[] hands back a
       proxy object, so a `const T&` would be a reference to a temporary. Reading through a
       dangling one of those is how `xs[0]` on a List[bool] came to crash. A Knot value is a
       scalar or a couple of words, so the copy costs nothing. */
    T operator[](kn_int64 i) const { return items[(std::size_t)i]; }

    T At(kn_int64 i, KnPos pos) const {
        if (i < 0 || i >= Len()) kn_index_fail(i, Len(), pos);
        return items[(std::size_t)i];
    }
    void Set(kn_int64 i, const T& value, KnPos pos) {
        if (i < 0 || i >= Len()) kn_index_fail(i, Len(), pos);
        items[(std::size_t)i] = value;
    }
    KnList<T>* Push(const T& value) {
        items.push_back(value);
        return this;
    }
};

/* ---- the Knot-level container operations ----
   A List, a Map and a class value are references, and in Knot a nil one is a value like any other:
   len(nil) is 0, has(nil, k) is false, x[i] on nil is a runtime error rather than a crash. None of
   that can live in a member function - calling one through a null pointer is undefined behaviour,
   and the compiler is allowed to assume it never happens - so the checked operations are free
   functions here and the classes keep the plain, unchecked ones. */

template <class T> static KnList<T>* KnPush(KnList<T>* list, const T& value) {
    if (!list) list = kn_new<KnList<T>>();
    return list->Push(value);      /* append: a nil list becomes a new one, and it is the result */
}

static kn_int64 KnLen(const KnString& s) { return s.Len(); }
template <class T> static kn_int64 KnLen(const KnList<T>* list) { return list ? list->Len() : 0; }

template <class T> static T KnAt(const KnList<T>* list, kn_int64 i, KnPos pos) {
    if (!list) kn_fail(pos, "index out of range: cannot index a nil List");
    return list->At(i, pos);
}

template <class T> static void KnSet(KnList<T>* list, kn_int64 i, const T& value, KnPos pos) {
    if (!list) kn_fail(pos, "index out of range: cannot assign into a nil list");
    list->Set(i, value, pos);
}

template <class K, class V> struct KnEntry { K key; V value; };

/* How a map key is compared. Knot's keys are int64, bool or string and nothing else, so these
   three specialisations are the whole story - which is also why a map needs no key variant. */
template <class K> struct KnKey;
template <> struct KnKey<kn_int64> {
    static kn_bool eq(kn_int64 a, kn_int64 b) { return a == b; }
    static kn_bool lt(kn_int64 a, kn_int64 b) { return a < b; }
};
template <> struct KnKey<kn_int32> {
    static kn_bool eq(kn_int32 a, kn_int32 b) { return a == b; }
    static kn_bool lt(kn_int32 a, kn_int32 b) { return a < b; }
};
template <> struct KnKey<kn_bool> {
    static kn_bool eq(kn_bool a, kn_bool b) { return a == b; }
    static kn_bool lt(kn_bool a, kn_bool b) { return (int)a < (int)b; }
};
template <> struct KnKey<KnString> {
    static kn_bool eq(const KnString& a, const KnString& b) { return a == b; }
    static kn_bool lt(const KnString& a, const KnString& b) { return a < b; }
};

/* A map is a flat vector of entries searched linearly, which is the right shape for the maps a
   Knot program actually writes (a handful of keys) and it keeps 'keys' and 'for range' in the
   one order the language promises: by sorted key. */
template <class K, class V> class KnMap {
public:
    KnVec<KnEntry<K, V>> entries;

    kn_int64 Len() const { return (kn_int64)entries.size(); }

    kn_int64 Find(const K& key) const {
        for (std::size_t i = 0; i < entries.size(); i++) {
            if (KnKey<K>::eq(entries[i].key, key)) return (kn_int64)i;
        }
        return -1;
    }

    kn_bool Has(const K& key) const { return Find(key) >= 0; }

    /* Reading a missing key of a nil map is not an error: both give the value passed in, which
       is the zero value of V. */
    V Get(const K& key, const V& absent) const {
        kn_int64 i = Find(key);
        return i < 0 ? absent : entries[(std::size_t)i].value;
    }

    void Set(const K& key, const V& value, KnPos pos) {
        if (!this) kn_fail(pos, "assignment to entry in a nil map (create one with Map[K, V]{})");
        kn_int64 i = Find(key);
        if (i >= 0) { entries[(std::size_t)i].value = value; return; }
        entries.push_back(KnEntry<K, V>{key, value});
    }

    void Del(const K& key) {
        kn_int64 i = Find(key);
        if (i >= 0) entries.erase_at(i);
    }

    /* Indices into the entries, in sorted key order - the one place that order is worked out. */
    std::vector<std::size_t> Order() const {
        std::vector<std::size_t> order;
        order.reserve(entries.size());
        for (std::size_t i = 0; i < entries.size(); i++) order.push_back(i);
        std::sort(order.begin(), order.end(), [this](std::size_t x, std::size_t y) {
            return KnKey<K>::lt(entries[x].key, entries[y].key);
        });
        return order;
    }

    KnList<K>* Keys() const {
        KnList<K>* out = kn_new<KnList<K>>();
        if (!this) return out;
        for (std::size_t i : Order()) out->Push(entries[i].key);
        return out;
    }

    KnList<V>* Values() const {
        KnList<V>* out = kn_new<KnList<V>>();
        if (!this) return out;
        for (std::size_t i : Order()) out->Push(entries[i].value);
        return out;
    }
};

/* ---- the same for a Map: a nil map reads as empty and refuses to be written to ---- */

template <class K, class V> static kn_int64 KnLen(const KnMap<K, V>* map) { return map ? map->Len() : 0; }

template <class K, class V, class Z> static V KnGet(const KnMap<K, V>* map, const K& key, const Z& absent) {
    return map ? map->Get(key, (V)absent) : (V)absent;
}

template <class K, class V> static void KnSet(KnMap<K, V>* map, const K& key, const V& value, KnPos pos) {
    if (!map) kn_fail(pos, "assignment to entry in a nil map (create one with Map[K, V]{})");
    map->Set(key, value, pos);
}

template <class K, class V> static kn_bool KnHas(const KnMap<K, V>* map, const K& key) {
    return map && map->Has(key);
}

template <class K, class V> static void KnDel(KnMap<K, V>* map, const K& key) {
    if (map) map->Del(key);
}

template <class K, class V> static KnList<K>* KnKeys(const KnMap<K, V>* map) {
    return map ? map->Keys() : kn_new<KnList<K>>();
}

template <class K, class V> static KnList<V>* KnValues(const KnMap<K, V>* map) {
    return map ? map->Values() : kn_new<KnList<V>>();
}

/* ======================================================================= printing */

static void kn_print_into(KnBuf& b, kn_int64 v, int depth) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%lld", (long long)v);
    b.add(buf);
}

static void kn_print_into(KnBuf& b, kn_int32 v, int depth) {
    char buf[16];
    std::snprintf(buf, sizeof buf, "%d", (int)v);
    b.add(buf);
}

static void kn_print_into(KnBuf& b, kn_float64 v, int depth) {
    char buf[64];
    kn_format_float(buf, sizeof buf, v);
    b.add(buf);
}

static void kn_print_into(KnBuf& b, kn_bool v, int depth) {
    b.add(v ? "true" : "false");
}

static void kn_print_into(KnBuf& b, const KnString& s, int depth) {
    b.add(s.CStr(), (std::size_t)s.len);
}

static void kn_print_into(KnBuf& b, const KnObj* o, int depth) {
    if (!o) { b.add("nil"); return; }
    o->kn_print(b, depth);
}

/* a value whose type is 'nil' - it prints the way the interpreter prints it */
static void kn_print_into(KnBuf& b, std::nullptr_t, int depth) { b.add("nil"); }

template <class T> static void kn_print_into(KnBuf& b, const KnOpt<T>& o, int depth) {
    if (!o.has) { b.add("nil"); return; }
    kn_print_into(b, o.value, depth);
}

/* A container prints itself and recurses. The depth limit is the interpreter's, and it is what
   stops a list that contains itself from printing forever. */
template <class T> static void kn_print_into(KnBuf& b, const KnList<T>* l, int depth) {
    if (!l) { b.add("nil"); return; }
    if (depth > 8) { b.add("[...]"); return; }
    b.add("[");
    for (std::size_t i = 0; i < l->items.size(); i++) {
        if (i > 0) b.add(", ");
        kn_print_into(b, (T)l->items[i], depth + 1);
    }
    b.add("]");
}

template <class K, class V> static void kn_print_into(KnBuf& b, const KnMap<K, V>* m, int depth) {
    if (!m) { b.add("nil"); return; }
    if (depth > 8) { b.add("{...}"); return; }
    std::vector<std::size_t> order = m->Order();
    b.add("{");
    for (std::size_t i = 0; i < order.size(); i++) {
        if (i > 0) b.add(", ");
        kn_print_into(b, m->entries[order[i]].key, depth + 1);
        b.add(": ");
        kn_print_into(b, m->entries[order[i]].value, depth + 1);
    }
    b.add("}");
}

/* 'str(value)' - the printed form of any value. */
template <class T> static KnString kn_str_of(const T& v) {
    KnBuf b;
    kn_print_into(b, v, 0);
    return b.Finish();
}
static KnString kn_str_of(const KnString& s) { return s; }

/* ============================================================ printing to stdout */

/* A newline is one byte. Windows translates '\n' into "\r\n" for a stream left in text mode, which
   would make the same program print different bytes here and in the interpreter (Go does not
   translate on Windows either). stdout is a byte stream, so it is put into binary mode before the
   first write; nothing else about the streams changes. */
static void kn_stdout_binary() {
#ifdef _WIN32
    _setmode(_fileno(stdout), _O_BINARY);
#endif
}

static void kn_put(const KnString& s) {
    if (s.len > 0) std::fwrite(s.data, 1, (std::size_t)s.len, stdout);
}

template <class T> static void kn_put(const T& v) { kn_put(kn_str_of(v)); }

/* print(...): the arguments' printed forms, nothing between them, no newline.
   println(...): the same, separated by one space, then a newline. */
template <class... Ts> static void kn_print(const Ts&... vs) {
    (kn_put(vs), ...);
}

template <class... Ts> static void kn_println(const Ts&... vs) {
    kn_bool first = true;
    auto one = [&first](const auto& v) {
        if (!first) std::fputc(' ', stdout);
        first = false;
        kn_put(v);
    };
    (one(vs), ...);
    std::fputc('\n', stdout);
}

/* panic(value): the value's printed form is the message. */
template <class T> [[noreturn]] static void kn_panic_value(const T& v, KnPos pos) {
    kn_panic(pos, kn_str_of(v).CStr());
}

#endif /* KNOT_RT_HPP */
