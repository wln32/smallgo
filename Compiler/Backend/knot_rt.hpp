// knot_rt.hpp - the runtime a generated Knot program includes.
//
// One header, no dependency beyond the C++ standard library (plus bdwgc when the program is
// built with --gc). Everything the language needs at run time lives here: the four scalars, the
// containers, panic, defer, and the printer that makes 'str' and 'println' agree with the
// interpreter byte for byte.
//
// Two rules the generated code depends on, and that everything below is shaped by:
//   - a value whose type the program knows is a plain C++ value, not a boxed one: there is no
//     tagged union anywhere in this file;
//   - a block that can hold a pointer must be allocated the way the collector can see (or, with
//     --gc, must be a block the collector scans). A block that provably holds no pointer may be
//     allocated as an atomic one, which the collector does not scan at all.
#ifndef KNOT_RT_HPP
#define KNOT_RT_HPP

#include <cstdint>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <new>
#include <string>
#include <utility>
#include <vector>
#include <algorithm>

/* ===================================================================== scalars */

/* The basic types of the language are plain C types behind a typedef, so int64 arithmetic in the
   generated code is int64 arithmetic - not a call, and not a boxed value. */
typedef int64_t kn_int64;
typedef double  kn_float64;
typedef bool    kn_bool;

/* ========================================================== stopping a program */

/* Two different things stop a program, and they are not the same thing:
     - panic(value)      the program saying "stop"                        -> exit code 2
     - a runtime error   indexing past a list, a nil dereference, ...    -> exit code 1
   Both are C++ exceptions, so both unwind the stack - which is what runs the defers of every
   frame on the way out. The message is copied into malloc'd memory at the moment it is thrown:
   a C++ exception object lives in the C++ runtime's own heap, which the collector does not
   scan, so it must never point at a collected object. */

struct KnPanic        { char* message; const char* file; int line; int column; };
struct KnRuntimeError { char* message; const char* file; int line; int column; };

static char* kn_copy_message(const char* message) {
    size_t n = std::strlen(message) + 1;
    char* copy = (char*)std::malloc(n);
    if (copy) std::memcpy(copy, message, n);
    return copy;
}

[[noreturn]] static void kn_panic(const char* file, int line, int column, const char* message) {
    KnPanic e;
    e.message = kn_copy_message(message);
    e.file = file;
    e.line = line;
    e.column = column;
    throw e;
}

[[noreturn]] static void kn_fail(const char* file, int line, int column, const char* message) {
    KnRuntimeError e;
    e.message = kn_copy_message(message);
    e.file = file;
    e.line = line;
    e.column = column;
    throw e;
}

/* The only two places that write to stderr: whatever was buffered on stdout goes out first, so
   the printed output of the program ends where the program ended. */
[[noreturn]] static void kn_report_panic(const KnPanic& e) {
    std::fflush(stdout);
    std::fprintf(stderr, "%s:%d:%d: panic: %s\n", e.file ? e.file : "", e.line, e.column,
                 e.message ? e.message : "");
    /* a --debug build prints the Knot call stack here (see CppEmitter.DebugHooks) */
    std::fflush(stderr);
    std::exit(2);
}

[[noreturn]] static void kn_report_fail(const KnRuntimeError& e) {
    std::fflush(stdout);
    std::fprintf(stderr, "%s:%d:%d: runtime error: %s\n", e.file ? e.file : "", e.line, e.column,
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

/* A block that provably holds no pointer may be handed to the collector as atomic: it is not
   scanned, which is what makes a long string or a List[int64] cost nothing at collection time.
   The rule only works one way round - a block that DOES hold pointers must never be called
   atomic, or the collector would skip the only reference keeping its contents alive. So the
   default is "scanned", and only the scalars are marked. */
template <class T> struct KnIsAtomic            { static const kn_bool value = false; };
template <> struct KnIsAtomic<kn_int64>         { static const kn_bool value = true; };
template <> struct KnIsAtomic<kn_float64>       { static const kn_bool value = true; };
template <> struct KnIsAtomic<kn_bool>          { static const kn_bool value = true; };

/* The allocator std::vector needs so that a container's buffer lives in the same heap as
   everything else. Without it the buffer would be invisible to the collector, and every element
   in it could be reclaimed while the container still pointed at it. */
template <class T> struct KnAllocator {
    typedef T value_type;
    template <class U> struct rebind { typedef KnAllocator<U> other; };

    KnAllocator() noexcept {}
    template <class U> KnAllocator(const KnAllocator<U>&) noexcept {}

    T* allocate(std::size_t n) {
        void* p = KnIsAtomic<T>::value ? kn_alloc_atomic(n * sizeof(T)) : kn_alloc(n * sizeof(T));
        return (T*)p;
    }
    void deallocate(T* p, std::size_t) noexcept {
#ifdef KNOT_GC
        (void)p;        /* the collector's business, not ours */
#else
        std::free(p);
#endif
    }
};

template <class T, class U> static kn_bool operator==(const KnAllocator<T>&, const KnAllocator<U>&) { return true; }
template <class T, class U> static kn_bool operator!=(const KnAllocator<T>&, const KnAllocator<U>&) { return false; }

/* ======================================================================= defer */

/* 'defer call(...)' evaluates the callee and its arguments where it is written and runs the call
   when the enclosing function returns - on every return path, and while a panic unwinds, last in
   first out. Each function holds one KnDeferScope. The actions are closures placed in the
   collected heap (so what they captured stays reachable), and it is the destructor - not a call
   next to the return - that runs them: that is the one place reached both on a normal return and
   while the stack is unwinding, which is exactly Go's rule. */

struct KnDeferEntry { void (*run)(void* env); void* env; };

class KnDeferScope {
public:
    std::vector<KnDeferEntry, KnAllocator<KnDeferEntry>> pending;

    KnDeferScope() {}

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
    KnDeferScope(const KnDeferScope&);
    KnDeferScope& operator=(const KnDeferScope&);
};

template <class F> static void kn_defer_call(void* env) { (*(F*)env)(); }

template <class F> static void kn_defer(KnDeferScope& scope, F action) {
    F* env = (F*)kn_alloc(sizeof(F));
    new (env) F(action);
    KnDeferEntry entry;
    entry.run = &kn_defer_call<F>;
    entry.env = env;
    scope.pending.push_back(entry);
}

/* ===================================================================== strings */

/* A string is an immutable run of UTF-8 bytes with its length in front of it: len(s) is O(1)
   and the bytes are never re-scanned. The whole block holds no pointer, so it is allocated as an
   atomic (unscanned) block and costs the collector nothing however long it is. */

class KnString {
public:
    kn_int64 len;
    const char* data;
};

static KnString* kn_str_new(const char* bytes, kn_int64 len) {
    KnString* s = (KnString*)kn_alloc_atomic(sizeof(KnString) + (size_t)len + 1);
    char* data = (char*)(s + 1);          /* the bytes live in the same block, after the header */
    if (len > 0) std::memcpy(data, bytes, (size_t)len);
    data[len] = 0;
    s->len = len;
    s->data = data;
    return s;
}

static KnString* kn_str_empty() {
    static KnString empty = { 0, "" };
    return &empty;
}

static KnString* kn_str_concat(KnString* a, KnString* b) {
    if (!a) a = kn_str_empty();
    if (!b) b = kn_str_empty();
    KnString* s = (KnString*)kn_alloc_atomic(sizeof(KnString) + (size_t)(a->len + b->len) + 1);
    char* data = (char*)(s + 1);
    if (a->len > 0) std::memcpy(data, a->data, (size_t)a->len);
    if (b->len > 0) std::memcpy(data + a->len, b->data, (size_t)b->len);
    data[a->len + b->len] = 0;
    s->len = a->len + b->len;
    s->data = data;
    return s;
}

static kn_bool kn_str_eq(KnString* a, KnString* b) {
    if (a == b) return true;
    if (!a || !b) return false;
    if (a->len != b->len) return false;
    if (a->len == 0) return true;
    return std::memcmp(a->data, b->data, (size_t)a->len) == 0;
}

/* Ordinal comparison of the UTF-8 bytes, i.e. code point order. (.NET compares UTF-16 code
   units instead, which differs only for characters above U+FFFF - never for text that is
   actually used, and UTF-8 order is the one that survives a round trip through C.) */
static kn_int64 kn_str_cmp(KnString* a, KnString* b) {
    if (a == b) return 0;
    if (!a) return -1;
    if (!b) return 1;
    kn_int64 n = a->len < b->len ? a->len : b->len;
    if (n > 0) {
        int c = std::memcmp(a->data, b->data, (size_t)n);
        if (c != 0) return c < 0 ? -1 : 1;
    }
    if (a->len == b->len) return 0;
    return a->len < b->len ? -1 : 1;
}

/* ============================================================== building text */

struct KnBuf {
    std::string s;
    void add(const char* p) { s.append(p); }
    void add(const char* p, std::size_t n) { s.append(p, n); }
    KnString* finish() { return kn_str_new(s.data(), (kn_int64)s.size()); }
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
static const char* kn_c_str(KnString* s) { return s && s->data ? s->data : ""; }

static KnString* kn_str_from_c(const char* text) {
    if (!text) return kn_str_empty();
    return kn_str_new(text, (kn_int64)std::strlen(text));
}

/* 'int64("123")' / 'float64("1.5")': the whole text has to be a number, or it is a panic. */
static kn_int64 kn_str_to_int(KnString* s, const char* file, int line, int column) {
    if (!s || s->len == 0) kn_panic(file, line, column, "cannot convert an empty string to int64");
    char* end = nullptr;
    long long value = std::strtoll(s->data, &end, 10);
    if (end != s->data + s->len) {
        char msg[256];
        std::snprintf(msg, sizeof msg, "cannot convert \"%s\" to int64", s->data);
        kn_panic(file, line, column, msg);
    }
    return (kn_int64)value;
}

static kn_float64 kn_str_to_float(KnString* s, const char* file, int line, int column) {
    if (!s || s->len == 0) kn_panic(file, line, column, "cannot convert an empty string to float64");
    char* end = nullptr;
    double value = std::strtod(s->data, &end);
    if (end != s->data + s->len) {
        char msg[256];
        std::snprintf(msg, sizeof msg, "cannot convert \"%s\" to float64", s->data);
        kn_panic(file, line, column, msg);
    }
    return (kn_float64)value;
}

/* A receiver that is not there. Every method call, property read and index on a class or a trait
   goes through this first: a virtual call through a null pointer would be undefined behaviour,
   while Knot says it is a runtime error - and with a message that names the member. */
template <class T>
static void kn_receiver(const T* o, const char* file, int line, int column, const char* what) {
    if (o) return;
    char msg[256];
    std::snprintf(msg, sizeof msg, "nil pointer dereference: %s", what);
    kn_fail(file, line, column, msg);
}

/* Every class the program declares derives from KnObj. It is the only thing the runtime asks of a
   user class, and it is what lets a value whose static type is a trait print as the class it
   really is. */
struct KnObj {
    virtual void kn_print(KnBuf& b, int depth) const = 0;
};

/* ==================================================================== containers */

/* Nullable[T]: a value type that may be absent. Two words, and 'has' is the whole tag - there is
   nothing to unbox. */
template <class T> struct KnOpt {
    kn_bool has;
    T value;
    KnOpt() : has(false), value() {}
};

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

template <class T> class KnList {
public:
    std::vector<T, KnAllocator<T>> items;
};

template <class K, class V> struct KnEntry { K key; V value; };

/* How a map key is compared. Knot's keys are int64, bool or string and nothing else, so these
   three specialisations are the whole story - which is also why a map needs no key variant. */
template <class K> struct KnKey;
template <> struct KnKey<kn_int64> {
    static kn_bool eq(kn_int64 a, kn_int64 b) { return a == b; }
    static kn_bool lt(kn_int64 a, kn_int64 b) { return a < b; }
};
template <> struct KnKey<kn_bool> {
    static kn_bool eq(kn_bool a, kn_bool b) { return a == b; }
    static kn_bool lt(kn_bool a, kn_bool b) { return (int)a < (int)b; }
};
template <> struct KnKey<KnString*> {
    static kn_bool eq(KnString* a, KnString* b) { return kn_str_eq(a, b); }
    static kn_bool lt(KnString* a, KnString* b) { return kn_str_cmp(a, b) < 0; }
};

/* A map is a flat vector of entries searched linearly, which is the right shape for the maps a
   Knot program actually writes (a handful of keys) and it keeps 'keys' and 'for range' in the
   one order the language promises: by sorted key. */
template <class K, class V> class KnMap {
public:
    std::vector<KnEntry<K, V>, KnAllocator<KnEntry<K, V>>> entries;
};

/* Indices into a map's entries, in sorted key order - the one place that order is worked out. */
template <class K, class V> static std::vector<std::size_t> kn_map_order(const KnMap<K, V>* m) {
    std::vector<std::size_t> order;
    if (!m) return order;
    order.reserve(m->entries.size());
    for (std::size_t i = 0; i < m->entries.size(); i++) order.push_back(i);
    std::sort(order.begin(), order.end(), [m](std::size_t x, std::size_t y) {
        return KnKey<K>::lt(m->entries[x].key, m->entries[y].key);
    });
    return order;
}

/* ======================================================================= printing */

static void kn_print_into(KnBuf& b, kn_int64 v, int depth) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%lld", (long long)v);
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

static void kn_print_into(KnBuf& b, KnString* s, int depth) {
    if (!s) { b.add("nil"); return; }
    b.add(s->data, (std::size_t)s->len);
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
        kn_print_into(b, l->items[i], depth + 1);
    }
    b.add("]");
}

template <class K, class V> static void kn_print_into(KnBuf& b, const KnMap<K, V>* m, int depth) {
    if (!m) { b.add("nil"); return; }
    if (depth > 8) { b.add("{...}"); return; }
    std::vector<std::size_t> order = kn_map_order(m);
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
template <class T> static KnString* kn_str_of(const T& v) {
    KnBuf b;
    kn_print_into(b, v, 0);
    return b.finish();
}
static KnString* kn_str_of(KnString* s) { return s ? s : kn_str_empty(); }

/* ================================================================= container ops */

static kn_int64 kn_len(KnString* s) { return s ? s->len : 0; }
template <class T> static kn_int64 kn_len(const KnList<T>* l) { return l ? (kn_int64)l->items.size() : 0; }
template <class K, class V> static kn_int64 kn_len(const KnMap<K, V>* m) {
    return m ? (kn_int64)m->entries.size() : 0;
}

template <class T> static KnList<T>* kn_list_new() { return kn_new<KnList<T>>(); }

/* append(list, v): a nil list becomes a new one, and the (possibly new) list is the result -
   which is why the caller writes 'xs = append(xs, v)' and why a nil variable stays nil. */
template <class T> static KnList<T>* kn_list_push(KnList<T>* l, const T& v) {
    if (!l) l = kn_list_new<T>();
    l->items.push_back(v);
    return l;
}

template <class T> static T kn_list_get(const KnList<T>* l, kn_int64 i, const char* file, int line, int column) {
    if (!l) kn_fail(file, line, column, "index out of range: cannot index a nil List");
    kn_int64 n = (kn_int64)l->items.size();
    if (i < 0 || i >= n) {
        char msg[128];
        std::snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)n);
        kn_fail(file, line, column, msg);
    }
    return l->items[(std::size_t)i];
}

template <class T> static void kn_list_set(KnList<T>* l, kn_int64 i, const T& v, const char* file, int line, int column) {
    if (!l) kn_fail(file, line, column, "index out of range: cannot assign into a nil list");
    kn_int64 n = (kn_int64)l->items.size();
    if (i < 0 || i >= n) {
        char msg[128];
        std::snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)n);
        kn_fail(file, line, column, msg);
    }
    l->items[(std::size_t)i] = v;
}

template <class K, class V> static kn_int64 kn_map_find(const KnMap<K, V>* m, K key) {
    if (!m) return -1;
    for (std::size_t i = 0; i < m->entries.size(); i++) {
        if (KnKey<K>::eq(m->entries[i].key, key)) return (kn_int64)i;
    }
    return -1;
}

/* Reading a missing key of a nil map is not an error: both give the zero value of V, which the
   caller passes in. The zero is a separate template parameter so that 'nullptr' (the zero of a
   reference value) and a KnOpt() (the zero of a Nullable) deduce without a cast. */
template <class K, class V, class Z> static V kn_map_get(const KnMap<K, V>* m, K key, const Z& zero) {
    kn_int64 i = kn_map_find(m, key);
    return i < 0 ? (V)zero : m->entries[(std::size_t)i].value;
}

template <class K, class V> static void kn_map_set(KnMap<K, V>* m, K key, const V& value,
                                                  const char* file, int line, int column) {
    if (!m) kn_fail(file, line, column, "assignment to entry in a nil map (create one with Map[K, V]{})");
    kn_int64 i = kn_map_find(m, key);
    if (i >= 0) { m->entries[(std::size_t)i].value = value; return; }
    KnEntry<K, V> e;
    e.key = key;
    e.value = value;
    m->entries.push_back(e);
}

template <class K, class V> static kn_bool kn_map_has(const KnMap<K, V>* m, K key) {
    return kn_map_find(m, key) >= 0;
}

template <class K, class V> static void kn_map_delete(KnMap<K, V>* m, K key) {
    kn_int64 i = kn_map_find(m, key);
    if (i >= 0) m->entries.erase(m->entries.begin() + i);
}

template <class K, class V> static KnList<K>* kn_map_keys(const KnMap<K, V>* m) {
    KnList<K>* out = kn_list_new<K>();
    if (!m) return out;
    std::vector<std::size_t> order = kn_map_order(m);
    for (std::size_t i = 0; i < order.size(); i++) kn_list_push(out, m->entries[order[i]].key);
    return out;
}

template <class K, class V> static KnList<V>* kn_map_values(const KnMap<K, V>* m) {
    KnList<V>* out = kn_list_new<V>();
    if (!m) return out;
    std::vector<std::size_t> order = kn_map_order(m);
    for (std::size_t i = 0; i < order.size(); i++) kn_list_push(out, m->entries[order[i]].value);
    return out;
}

/* ==================================================================== arithmetic */

/* int64 arithmetic wraps, like the interpreter's unchecked arithmetic. + - * go through uint64
   because signed overflow is undefined in C++: the compiler would be free to assume it never
   happens and optimise the wrap away. */
static kn_int64 kn_add(kn_int64 a, kn_int64 b) { return (kn_int64)((uint64_t)a + (uint64_t)b); }
static kn_int64 kn_sub(kn_int64 a, kn_int64 b) { return (kn_int64)((uint64_t)a - (uint64_t)b); }
static kn_int64 kn_mul(kn_int64 a, kn_int64 b) { return (kn_int64)((uint64_t)a * (uint64_t)b); }
static kn_int64 kn_neg(kn_int64 a)            { return (kn_int64)((uint64_t)0 - (uint64_t)a); }

static kn_int64 kn_idiv(kn_int64 a, kn_int64 b, const char* file, int line, int column) {
    if (b == 0) kn_fail(file, line, column, "integer division by zero");
    if (b == -1) return kn_neg(a);         /* INT64_MIN / -1 wraps instead of trapping */
    return a / b;
}

static kn_int64 kn_imod(kn_int64 a, kn_int64 b, const char* file, int line, int column) {
    if (b == 0) kn_fail(file, line, column, "integer division by zero");
    if (b == -1) return 0;
    return a % b;
}

/* ============================================================ equality and order */

/* Equality follows the interpreter: scalars and strings by value, everything with identity
   (classes, lists, maps, closures) by reference, tuples element by element. */
static kn_bool kn_eq(kn_int64 a, kn_int64 b)     { return a == b; }
static kn_bool kn_eq(kn_float64 a, kn_float64 b) { return a == b; }
static kn_bool kn_eq(kn_bool a, kn_bool b)       { return a == b; }
static kn_bool kn_eq(KnString* a, KnString* b)   { return kn_str_eq(a, b); }
static kn_bool kn_eq(const KnObj* a, const KnObj* b) { return a == b; }

template <class T> static kn_bool kn_eq(const KnList<T>* a, const KnList<T>* b) { return a == b; }
template <class K, class V> static kn_bool kn_eq(const KnMap<K, V>* a, const KnMap<K, V>* b) { return a == b; }

template <class T> static kn_bool kn_eq(const KnOpt<T>& a, const KnOpt<T>& b) {
    if (a.has != b.has) return false;
    if (!a.has) return true;
    return kn_eq(a.value, b.value);
}

static kn_bool kn_lt(kn_int64 a, kn_int64 b)     { return a < b; }
static kn_bool kn_le(kn_int64 a, kn_int64 b)     { return a <= b; }
static kn_bool kn_gt(kn_int64 a, kn_int64 b)     { return a > b; }
static kn_bool kn_ge(kn_int64 a, kn_int64 b)     { return a >= b; }

static kn_bool kn_lt(kn_float64 a, kn_float64 b) { return a < b; }
static kn_bool kn_le(kn_float64 a, kn_float64 b) { return a <= b; }
static kn_bool kn_gt(kn_float64 a, kn_float64 b) { return a > b; }
static kn_bool kn_ge(kn_float64 a, kn_float64 b) { return a >= b; }

static kn_bool kn_lt(KnString* a, KnString* b)   { return kn_str_cmp(a, b) < 0; }
static kn_bool kn_le(KnString* a, KnString* b)   { return kn_str_cmp(a, b) <= 0; }
static kn_bool kn_gt(KnString* a, KnString* b)   { return kn_str_cmp(a, b) > 0; }
static kn_bool kn_ge(KnString* a, KnString* b)   { return kn_str_cmp(a, b) >= 0; }

/* ============================================================ printing to stdout */

static void kn_out(KnString* s) {
    if (s && s->len > 0) std::fwrite(s->data, 1, (std::size_t)s->len, stdout);
}

template <class T> static void kn_out_value(const T& v) { kn_out(kn_str_of(v)); }

/* print(...): the arguments' printed forms, with nothing between them and no newline.
   println(...): the same, separated by one space, then a newline. */
template <class... Ts> static void kn_print(const Ts&... vs) {
    (kn_out_value(vs), ...);
}

template <class T> static void kn_print_separated(kn_bool& first, const T& v) {
    if (!first) std::fputc(' ', stdout);
    first = false;
    kn_out_value(v);
}

template <class... Ts> static void kn_println(const Ts&... vs) {
    kn_bool first = true;
    (kn_print_separated(first, vs), ...);
    std::fputc('\n', stdout);
}

/* panic(value): the value's printed form is the message. */
template <class T> [[noreturn]] static void kn_panic_value(const T& v, const char* file, int line, int column) {
    KnString* s = kn_str_of(v);
    kn_panic(file, line, column, s->data);
}

#endif /* KNOT_RT_HPP */
