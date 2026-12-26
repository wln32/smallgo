namespace Knot.Backend;

/// <summary>
/// The C runtime every program compiled by the C backend links against. It is written out next to
/// the generated source as <c>knot_rt.h</c> and included once, so the generated file stays readable
/// (one C function per Knot function) and the runtime is ordinary, inspectable C.
///
/// The value model mirrors <c>Compiler/Runtime/RuntimeValue.cs</c> exactly - nine kinds, the same
/// arithmetic rules, the same printing - because the golden outputs in <c>tests/cases/*.out</c>
/// are what this backend is judged by. By default memory is never freed: a Knot program runs and
/// exits, so an arena that leaks on purpose is simpler than reference counting and cannot be wrong.
/// Build with <c>--gc</c> (<c>-DKNOT_GC</c>, links <c>-lgc</c>) to allocate through the Boehm
/// collector instead, which reclaims garbage while a long-running program is still going.
/// </summary>
internal static class KnotRuntimeC {
    public const string Source = """
        /* knot_rt.h - runtime for programs compiled by the Knot C backend. */
        #ifndef KNOT_RT_H
        #define KNOT_RT_H

        #include <stdio.h>
        #include <stdlib.h>
        #include <stdint.h>
        #include <string.h>
        #include <math.h>

        /* With -DKNOT_GC the program allocates through the Boehm collector (bdwgc) and links
           with -lgc, so garbage is reclaimed while the program runs instead of piling up until
           exit. The collector is conservative: every pointer on the stack, in registers and in
           the program's data segment is treated as a root, which is exactly what the value
           model here needs - values live in kn_value structs that mirror the interpreter's. */
        #ifdef KNOT_GC
        #include <gc.h>
        #endif

        typedef enum {
            KN_NIL = 0, KN_INT, KN_FLOAT, KN_BOOL, KN_STRING, KN_OBJECT, KN_LIST, KN_MAP, KN_TUPLE,
            KN_FUNCTION
        } kn_kind;

        typedef struct kn_value kn_value;
        typedef struct kn_object kn_object;
        typedef struct kn_list kn_list;
        typedef struct kn_map kn_map;
        typedef struct kn_tuple kn_tuple;
        typedef struct kn_class kn_class;

        typedef kn_value (*kn_fn)(kn_object*, kn_value*);

        /* A function value: one uniform call signature, so a call through the value does not need
           to know which function it is. A named function keeps no cells (C1); a closure keeps one
           cell per captured variable (C2/C3) - the cells are the variables themselves, which is
           what makes capture by reference work. */
        typedef kn_value (*kn_thunk)(kn_value** env, kn_value* args);

        typedef struct kn_function {
            kn_thunk thunk;
            const char* name;
            int env_count;
            kn_value** env;
        } kn_function;

        typedef struct {
            const char* name;
            kn_fn fn;
        } kn_method;

        struct kn_value {
            kn_kind kind;
            union {
                int64_t i;
                double f;
                int b;
                struct { char* data; int64_t len; } s;
                kn_object* obj;
                kn_list* list;
                kn_map* map;
                kn_tuple* tuple;
                kn_function* fn;
            } u;
        };

        struct kn_class {
            const char* name;
            int field_count;
            const char* const* field_names;
            const kn_method* methods;
            int method_count;
            const char* const* traits;      /* the traits this class implements, for 'x is Trait' */
            int trait_count;
        };

        struct kn_object {
            const kn_class* cls;
            kn_value* fields;
        };

        struct kn_list {
            int64_t len;
            int64_t cap;
            kn_value* items;
        };

        struct kn_tuple {
            int64_t len;
            kn_value* items;
        };

        typedef struct {
            kn_kind kind;      /* KN_INT, KN_BOOL or KN_STRING: a map key */
            int64_t i;
            int b;
            char* s;
            int64_t slen;
            kn_value value;
        } kn_entry;

        struct kn_map {
            int64_t len;
            int64_t cap;
            kn_entry* entries;
        };

        /* ---- forward declarations: helpers used before their definition ---- */
        static double kn_as_double(kn_value v, const char* file, int line);
        static kn_value kn_concat(kn_value a, kn_value b);
        static int kn_compare(kn_value a, kn_value b, const char* file, int line);
        static int kn_equal(kn_value a, kn_value b);
        static char* kn_display(kn_value v);
        static const char* kn_field_name(const kn_class* cls, int i);
        static kn_value kn_entry_key(const kn_entry e);
        static kn_list* kn_map_sorted(kn_map* m);
        static kn_list* kn_list_new(void);
        static kn_list* kn_list_push(kn_list* l, kn_value v);
        static kn_value kn_nil(void);
        /* a panic runs whatever defers are pending before it exits (see 'defer' below) */
        static void kn_defer_run(int64_t mark);

        /* ---- errors and the step budget ---- */
        extern int64_t kn_steps;
        extern int64_t kn_max_steps;

        /* The call stack, for a panic's trace. Only a debug build keeps one (-DKNOT_DEBUG, which is
           what 'knot build --debug' passes): KN_ENTER/KN_LEAVE then compile to nothing, so a release
           binary has neither the array nor the calls in it. */
        #ifdef KNOT_DEBUG
        #define KN_MAX_FRAMES 512
        static struct {
            const char* cls;      /* owning class for a dynamically dispatched method, else NULL */
            const char* name;
            const char* file;
            int line;
        } kn_frames[KN_MAX_FRAMES];
        static int kn_frame_count = 0;

        static void kn_frame_push(const char* cls, const char* name, const char* file, int line) {
            if (kn_frame_count >= KN_MAX_FRAMES) return;
            kn_frames[kn_frame_count].cls = cls;
            kn_frames[kn_frame_count].name = name;
            kn_frames[kn_frame_count].file = file;
            kn_frames[kn_frame_count].line = line;
            kn_frame_count++;
        }

        static void kn_print_trace(void) {
            if (kn_frame_count == 0) return;
            fprintf(stderr, "stack trace (most recent call first):\n");
            for (int i = kn_frame_count - 1; i >= 0; i--) {
                if (kn_frames[i].cls != NULL) {
                    fprintf(stderr, "  at %s.%s (%s:%d)\n", kn_frames[i].cls, kn_frames[i].name,
                            kn_frames[i].file, kn_frames[i].line);
                } else {
                    fprintf(stderr, "  at %s (%s:%d)\n", kn_frames[i].name,
                            kn_frames[i].file, kn_frames[i].line);
                }
            }
        }

        #define KN_ENTER(cls, name, file, line) kn_frame_push((cls), (name), (file), (line))
        #define KN_LEAVE() do { if (kn_frame_count > 0) kn_frame_count--; } while (0)
        #define KN_DYNAMIC_ENTER(cls, name, file, line) kn_frame_push((cls), (name), (file), (line))
        #else
        #define KN_ENTER(cls, name, file, line) ((void)0)
        #define KN_LEAVE() ((void)0)
        #define KN_DYNAMIC_ENTER(cls, name, file, line) ((void)0)
        #define kn_print_trace() ((void)0)
        #endif

        static void kn_panic(const char* file, int line, const char* message) {
            kn_defer_run(0);            /* the defers of every frame still pending, last in first out */
            fflush(stdout);
            fprintf(stderr, "%s:%d: runtime error: %s\n", file, line, message);
            kn_print_trace();
            exit(1);
        }

        static void kn_check_steps(const char* file, int line) {
            if (kn_steps > kn_max_steps) {
                kn_defer_run(0);
                fflush(stdout);
                fprintf(stderr, "%s:%d: runtime error: execution step limit of %lld exceeded (infinite loop?)\n",
                        file, line, (long long)kn_max_steps);
                kn_print_trace();
                exit(1);
            }
        }

        /* panic(value): the program stopping on purpose, which is not a runtime error - it has its
           own word ("panic:") and its own exit code (2). Whatever defers are pending run first, last
           in first out, which is the order the interpreter has too. */
        static void kn_panic_value(kn_value v, const char* file, int line) {
            char* text = kn_display(v);
            kn_defer_run(0);
            fflush(stdout);
            fprintf(stderr, "%s:%d: panic: %s\n", file, line, text);
            kn_print_trace();
            exit(2);
        }

        /* ---- allocation ---- */
        #ifdef KNOT_GC
        /* GC_MALLOC hands back cleared memory, so it is calloc's drop-in replacement here.
           GC_REALLOC keeps the old block reachable for the collector while it copies. */
        static void* kn_alloc(size_t n) {
            void* p = GC_MALLOC(n);
            if (p == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return p;
        }

        static void* kn_grow(void* p, size_t n) {
            void* q = GC_REALLOC(p, n);
            if (q == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return q;
        }
        #else
        static void* kn_alloc(size_t n) {
            void* p = calloc(1, n);
            if (p == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return p;
        }

        static void* kn_grow(void* p, size_t n) {
            void* q = realloc(p, n);
            if (q == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return q;
        }
        #endif

        /* ---- value constructors ---- */
        static kn_value kn_nil(void) { kn_value v; memset(&v, 0, sizeof v); v.kind = KN_NIL; return v; }
        static kn_value kn_int(int64_t x) { kn_value v = kn_nil(); v.kind = KN_INT; v.u.i = x; return v; }
        static kn_value kn_float(double x) { kn_value v = kn_nil(); v.kind = KN_FLOAT; v.u.f = x; return v; }
        static kn_value kn_bool(int x) { kn_value v = kn_nil(); v.kind = KN_BOOL; v.u.b = x ? 1 : 0; return v; }
        static kn_value kn_obj(kn_object* o) { kn_value v = kn_nil(); v.kind = KN_OBJECT; v.u.obj = o; return v; }
        static kn_value kn_lst(kn_list* l) { kn_value v = kn_nil(); v.kind = KN_LIST; v.u.list = l; return v; }
        static kn_value kn_mp(kn_map* m) { kn_value v = kn_nil(); v.kind = KN_MAP; v.u.map = m; return v; }
        static kn_value kn_tpl(kn_tuple* t) { kn_value v = kn_nil(); v.kind = KN_TUPLE; v.u.tuple = t; return v; }

        static kn_value kn_string(const char* data, int64_t len) {
            kn_value v = kn_nil();
            v.kind = KN_STRING;
            v.u.s.data = (char*)kn_alloc((size_t)len + 1);
            if (len > 0) memcpy(v.u.s.data, data, (size_t)len);
            v.u.s.data[len] = '\0';
            v.u.s.len = len;
            return v;
        }

        static kn_value kn_str_copy(const char* text) {
            return kn_string(text, (int64_t)strlen(text));
        }

        /* ---- the C boundary: what an 'extern func' hands over and takes back ----
           A Knot string is a length plus a buffer; C wants a NUL-terminated char*. Handing C the
           buffer itself costs nothing and it stays alive for the call (the value is on the stack
           the collector scans). A char* coming back is copied at once, and NULL reads as "". */
        static const char* kn_to_cstr(kn_value v) {
            if (v.kind == KN_STRING) return v.u.s.data;
            if (v.kind == KN_NIL) return "";
            return "";
        }

        static kn_value kn_from_cstr(const char* text) {
            if (text == NULL) return kn_string("", 0);
            return kn_string(text, (int64_t)strlen(text));
        }



        /* ---- truthiness, numbers ---- */
        static int kn_truthy(kn_value v) { return v.kind == KN_BOOL ? v.u.b : 0; }

        /* a bool crossing the C boundary: C's int (0 is false) in, and back */
        static int kn_to_cbool(kn_value v) { return kn_truthy(v) ? 1 : 0; }

        static double kn_as_double(kn_value v, const char* file, int line) {
            if (v.kind == KN_INT) return (double)v.u.i;
            if (v.kind == KN_FLOAT) return v.u.f;
            kn_panic(file, line, "numeric operand expected");
            return 0;
        }

        /* the checked conversions: a pinned int64 <-> float64 (C# implicit lifting) */
        static kn_value kn_to_float(kn_value v) {
            return v.kind == KN_INT ? kn_float((double)v.u.i) : v;
        }

        static kn_value kn_to_int(kn_value v) {
            return v.kind == KN_FLOAT ? kn_int((int64_t)v.u.f) : v;
        }

        /* ---- the unboxed fast path ----
           An int64 local, parameter or arithmetic result is a plain C int64_t; these four are the
           boundary between that and a boxed kn_value. kn_as_i64 accepts a float the way kn_to_int
           does, so a value the checker pinned still converts the same way. */
        static inline int64_t kn_as_i64(kn_value v) {
            if (v.kind == KN_INT) return v.u.i;
            if (v.kind == KN_FLOAT) return (int64_t)v.u.f;
            kn_panic("(generated)", 0, "internal error: an int64 value was expected");
            return 0;
        }

        static inline double kn_as_f64(kn_value v) {
            if (v.kind == KN_FLOAT) return v.u.f;
            if (v.kind == KN_INT) return (double)v.u.i;
            kn_panic("(generated)", 0, "internal error: a float64 value was expected");
            return 0;
        }

        static inline int64_t kn_idiv(int64_t a, int64_t b, const char* file, int line) {
            if (b == 0) kn_panic(file, line, "integer division by zero");
            return a / b;
        }

        static inline int64_t kn_imod(int64_t a, int64_t b, const char* file, int line) {
            if (b == 0) kn_panic(file, line, "integer division by zero");
            return a % b;
        }

        /* ---- printing ---- */
        /* .NET prints a double with the shortest text that round-trips ("R"). Try 15, 16 then 17
           significant digits: the first one that parses back to the same double is that text. */
        static void kn_format_double(char* buf, int cap, double d) {
            if (d != d) { snprintf(buf, (size_t)cap, "NaN"); return; }
            if (d == 1.0 / 0.0) { snprintf(buf, (size_t)cap, "Infinity"); return; }
            if (d == -1.0 / 0.0) { snprintf(buf, (size_t)cap, "-Infinity"); return; }
            for (int prec = 15; prec <= 17; prec++) {
                snprintf(buf, (size_t)cap, "%.*g", prec, d);
                if (strtod(buf, NULL) == d) break;
            }
            for (char* p = buf; *p != '\0'; p++) {
                if (*p == 'e') *p = 'E';           /* .NET writes E+21, not e+21 */
            }
        }

        static void kn_print_buf(char* out, int64_t* at, int64_t cap, const char* text) {
            int64_t n = (int64_t)strlen(text);
            if (*at + n >= cap) n = cap - *at - 1;
            if (n > 0) memcpy(out + *at, text, (size_t)n);
            *at += n;
            out[*at] = '\0';
        }

        static char* kn_display(kn_value v);
        static const char* kn_field_name(const kn_class* cls, int i);
        static kn_value kn_entry_key(const kn_entry e);
        static kn_list* kn_map_sorted(kn_map* m);

        static void kn_display_into(char* out, int64_t* at, int64_t cap, kn_value v, int depth) {
            char buf[64];
            switch (v.kind) {
                case KN_NIL: kn_print_buf(out, at, cap, "nil"); break;
                case KN_FUNCTION:
                    kn_print_buf(out, at, cap, "<func ");
                    kn_print_buf(out, at, cap, v.u.fn->name);
                    kn_print_buf(out, at, cap, ">");
                    break;
                case KN_INT:
                    snprintf(buf, sizeof buf, "%lld", (long long)v.u.i);
                    kn_print_buf(out, at, cap, buf);
                    break;
                case KN_FLOAT:
                    kn_format_double(buf, (int)sizeof buf, v.u.f);
                    kn_print_buf(out, at, cap, buf);
                    break;
                case KN_BOOL: kn_print_buf(out, at, cap, v.u.b ? "true" : "false"); break;
                case KN_STRING:
                    if (v.u.s.len > 0) {
                        int64_t n = v.u.s.len;
                        if (*at + n >= cap) n = cap - *at - 1;
                        if (n > 0) memcpy(out + *at, v.u.s.data, (size_t)n);
                        *at += n;
                        out[*at] = '\0';
                    }
                    break;
                case KN_OBJECT: {
                    /* Class{name: value, ...} - exactly what RuntimeValue.Display prints */
                    kn_object* o = v.u.obj;
                    kn_print_buf(out, at, cap, o->cls->name);
                    if (depth > 8) { kn_print_buf(out, at, cap, "{...}"); break; }
                    kn_print_buf(out, at, cap, "{");
                    for (int i = 0; i < o->cls->field_count; i++) {
                        if (i > 0) kn_print_buf(out, at, cap, ", ");
                        kn_print_buf(out, at, cap, kn_field_name(o->cls, i));
                        kn_print_buf(out, at, cap, ": ");
                        kn_display_into(out, at, cap, o->fields[i], depth + 1);
                    }
                    kn_print_buf(out, at, cap, "}");
                    break;
                }
                case KN_LIST: {
                    if (depth > 8) { kn_print_buf(out, at, cap, "[...]"); break; }
                    kn_print_buf(out, at, cap, "[");
                    for (int64_t i = 0; i < v.u.list->len; i++) {
                        if (i > 0) kn_print_buf(out, at, cap, ", ");
                        kn_display_into(out, at, cap, v.u.list->items[i], depth + 1);
                    }
                    kn_print_buf(out, at, cap, "]");
                    break;
                }
                case KN_MAP: {
                    if (depth > 8) { kn_print_buf(out, at, cap, "{...}"); break; }
                    kn_print_buf(out, at, cap, "{");
                    kn_list* order = kn_map_sorted(v.u.map);
                    for (int64_t i = 0; i < order->len; i++) {
                        if (i > 0) kn_print_buf(out, at, cap, ", ");
                        kn_entry e = v.u.map->entries[order->items[i].u.i];
                        kn_display_into(out, at, cap, kn_entry_key(e), depth + 1);
                        kn_print_buf(out, at, cap, ": ");
                        kn_display_into(out, at, cap, e.value, depth + 1);
                    }
                    kn_print_buf(out, at, cap, "}");
                    break;
                }
                case KN_TUPLE: {
                    if (depth > 8) { kn_print_buf(out, at, cap, "(...)"); break; }
                    kn_print_buf(out, at, cap, "(");
                    for (int64_t i = 0; i < v.u.tuple->len; i++) {
                        if (i > 0) kn_print_buf(out, at, cap, ", ");
                        kn_display_into(out, at, cap, v.u.tuple->items[i], depth + 1);
                    }
                    kn_print_buf(out, at, cap, ")");
                    break;
                }
            }
        }

        static char* kn_display(kn_value v) {
            int64_t cap = 256;
            while (1) {
                char* buf = (char*)kn_alloc((size_t)cap);
                int64_t at = 0;
                buf[0] = '\0';
                kn_display_into(buf, &at, cap, v, 0);
                if (at < cap - 1) return buf;
                cap *= 2;
            }
        }

        static void kn_print_value(kn_value v) {
            char* text = kn_display(v);
            fputs(text, stdout);
        }

        static kn_value kn_str_of(kn_value v) {
            return kn_str_copy(kn_display(v));
        }

        /* ---- arithmetic ---- */
        /* Lifted operators: an operand without a value turns arithmetic into "no value" and a
           relational comparison into false - the same rules EvalBinary applies. */
        static kn_value kn_add(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_nil();
            if (a.kind == KN_STRING) return kn_concat(a, b);
            if (a.kind == KN_INT && b.kind == KN_INT) return kn_int((int64_t)((uint64_t)a.u.i + (uint64_t)b.u.i));
            return kn_float(kn_as_double(a, file, line) + kn_as_double(b, file, line));
        }

        static kn_value kn_sub(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_nil();
            if (a.kind == KN_INT && b.kind == KN_INT) return kn_int((int64_t)((uint64_t)a.u.i - (uint64_t)b.u.i));
            return kn_float(kn_as_double(a, file, line) - kn_as_double(b, file, line));
        }

        static kn_value kn_mul(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_nil();
            if (a.kind == KN_INT && b.kind == KN_INT) return kn_int((int64_t)((uint64_t)a.u.i * (uint64_t)b.u.i));
            return kn_float(kn_as_double(a, file, line) * kn_as_double(b, file, line));
        }

        static kn_value kn_div(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_nil();
            if (a.kind == KN_INT && b.kind == KN_INT) {
                if (b.u.i == 0) kn_panic(file, line, "integer division by zero");
                return kn_int(a.u.i / b.u.i);
            }
            return kn_float(kn_as_double(a, file, line) / kn_as_double(b, file, line));
        }

        static kn_value kn_mod(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_nil();
            if (b.kind != KN_INT || b.u.i == 0) kn_panic(file, line, "integer division by zero");
            return kn_int(a.u.i % b.u.i);
        }

        static kn_value kn_lt(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_bool(0);
            return kn_bool(kn_compare(a, b, file, line) < 0);
        }

        static kn_value kn_le(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_bool(0);
            return kn_bool(kn_compare(a, b, file, line) <= 0);
        }

        static kn_value kn_gt(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_bool(0);
            return kn_bool(kn_compare(a, b, file, line) > 0);
        }

        static kn_value kn_ge(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return kn_bool(0);
            return kn_bool(kn_compare(a, b, file, line) >= 0);
        }

        static kn_value kn_neg(kn_value a, const char* file, int line) {
            if (a.kind == KN_NIL) return a;                 /* lifted negation of an empty Nullable */
            if (a.kind == KN_INT) return kn_int(-a.u.i);
            return kn_float(-kn_as_double(a, file, line));
        }

        static kn_value kn_not(kn_value a) { return kn_bool(!kn_truthy(a)); }

        static kn_value kn_concat(kn_value a, kn_value b) {
            char* x = kn_display(a);
            char* y = kn_display(b);
            int64_t lx = (int64_t)strlen(x), ly = (int64_t)strlen(y);
            char* buf = (char*)kn_alloc((size_t)(lx + ly + 1));
            memcpy(buf, x, (size_t)lx);
            memcpy(buf + lx, y, (size_t)ly);
            buf[lx + ly] = '\0';
            kn_value v = kn_nil();
            v.kind = KN_STRING;
            v.u.s.data = buf;
            v.u.s.len = lx + ly;
            return v;
        }

        /* ---- comparison (Compare in the interpreter) ---- */
        static int kn_compare(kn_value a, kn_value b, const char* file, int line) {
            if (a.kind == KN_STRING && b.kind == KN_STRING) {
                int64_t n = a.u.s.len < b.u.s.len ? a.u.s.len : b.u.s.len;
                int c = n > 0 ? memcmp(a.u.s.data, b.u.s.data, (size_t)n) : 0;
                if (c != 0) return c < 0 ? -1 : 1;
                if (a.u.s.len == b.u.s.len) return 0;
                return a.u.s.len < b.u.s.len ? -1 : 1;
            }
            double x = kn_as_double(a, file, line), y = kn_as_double(b, file, line);
            if (x < y) return -1;
            if (x > y) return 1;
            return 0;
        }

        static int kn_equal(kn_value a, kn_value b) {
            if (a.kind == KN_NIL || b.kind == KN_NIL) return a.kind == b.kind;
            if (a.kind != b.kind) {
                /* int and float compare by value; anything else of a different kind is not equal */
                if ((a.kind == KN_INT && b.kind == KN_FLOAT) || (a.kind == KN_FLOAT && b.kind == KN_INT)) {
                    return kn_as_double(a, "", 0) == kn_as_double(b, "", 0);
                }
                return 0;
            }
            switch (a.kind) {
                case KN_INT: return a.u.i == b.u.i;
                case KN_FLOAT: return a.u.f == b.u.f;
                case KN_BOOL: return a.u.b == b.u.b;
                case KN_STRING:
                    return a.u.s.len == b.u.s.len &&
                           (a.u.s.len == 0 || memcmp(a.u.s.data, b.u.s.data, (size_t)a.u.s.len) == 0);
                case KN_OBJECT: return a.u.obj == b.u.obj;
                case KN_FUNCTION: {
                    /* the same code over the same cells: the same function, or a closure over the
                       same variables (two evaluations of one literal in one scope are equal) */
                    const kn_function* x = a.u.fn;
                    const kn_function* y = b.u.fn;
                    if (x->thunk != y->thunk || x->env_count != y->env_count) return 0;
                    for (int i = 0; i < x->env_count; i++) {
                        if (x->env[i] != y->env[i]) return 0;
                    }
                    return 1;
                }
                case KN_LIST: return a.u.list == b.u.list;
                case KN_MAP: return a.u.map == b.u.map;
                case KN_TUPLE: {
                    if (a.u.tuple->len != b.u.tuple->len) return 0;
                    for (int64_t i = 0; i < a.u.tuple->len; i++) {
                        if (!kn_equal(a.u.tuple->items[i], b.u.tuple->items[i])) return 0;
                    }
                    return 1;
                }
            }
            return 0;
        }

        /* ---- lists ---- */
        static kn_list* kn_list_new(void) {
            kn_list* l = (kn_list*)kn_alloc(sizeof(kn_list));
            l->len = 0; l->cap = 0; l->items = NULL;
            return l;
        }

        static kn_list* kn_list_push(kn_list* l, kn_value v) {
            if (l->len == l->cap) {
                l->cap = l->cap == 0 ? 8 : l->cap * 2;
                l->items = (kn_value*)kn_grow(l->items, sizeof(kn_value) * (size_t)l->cap);
            }
            l->items[l->len++] = v;
            return l;
        }

        static kn_value kn_list_get(kn_value container, kn_value index, const char* file, int line) {
            kn_list* l = container.u.list;
            if (index.kind != KN_INT) kn_panic(file, line, "list index must be int64");
            int64_t i = index.u.i;
            if (i < 0 || i >= l->len) {
                char msg[128];
                snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)l->len);
                kn_panic(file, line, msg);
            }
            return l->items[i];
        }

        static void kn_list_set(kn_value container, kn_value index, kn_value value, const char* file, int line) {
            kn_list* l = container.u.list;
            if (index.kind != KN_INT) kn_panic(file, line, "list index must be int64");
            int64_t i = index.u.i;
            if (i < 0 || i >= l->len) {
                char msg[128];
                snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)l->len);
                kn_panic(file, line, msg);
            }
            l->items[i] = value;
        }

        /* ---- maps ---- */
        static kn_map* kn_map_new(void) {
            kn_map* m = (kn_map*)kn_alloc(sizeof(kn_map));
            m->len = 0; m->cap = 0; m->entries = NULL;
            return m;
        }

        static int kn_key_of(kn_value v, kn_entry* out, const char* file, int line) {
            memset(out, 0, sizeof *out);
            if (v.kind == KN_INT) { out->kind = KN_INT; out->i = v.u.i; return 1; }
            if (v.kind == KN_BOOL) { out->kind = KN_BOOL; out->b = v.u.b; return 1; }
            if (v.kind == KN_STRING) {
                out->kind = KN_STRING;
                out->s = v.u.s.data;
                out->slen = v.u.s.len;
                return 1;
            }
            kn_panic(file, line, "map keys must be int64, string or bool");
            return 0;
        }

        static int kn_key_equal(const kn_entry* a, const kn_entry* b) {
            if (a->kind != b->kind) return 0;
            switch (a->kind) {
                case KN_INT: return a->i == b->i;
                case KN_BOOL: return a->b == b->b;
                case KN_STRING:
                    return a->slen == b->slen && (a->slen == 0 || memcmp(a->s, b->s, (size_t)a->slen) == 0);
            }
            return 0;
        }

        static int kn_key_compare(const kn_entry* a, const kn_entry* b) {
            if (a->kind != b->kind) return (int)a->kind - (int)b->kind;
            switch (a->kind) {
                case KN_INT: return a->i < b->i ? -1 : (a->i > b->i ? 1 : 0);
                case KN_BOOL: return a->b - b->b;
                case KN_STRING: {
                    int64_t n = a->slen < b->slen ? a->slen : b->slen;
                    int c = n > 0 ? memcmp(a->s, b->s, (size_t)n) : 0;
                    if (c != 0) return c < 0 ? -1 : 1;
                    if (a->slen == b->slen) return 0;
                    return a->slen < b->slen ? -1 : 1;
                }
            }
            return 0;
        }

        static kn_value kn_entry_key(const kn_entry e) {
            if (e.kind == KN_INT) return kn_int(e.i);
            if (e.kind == KN_BOOL) return kn_bool(e.b);
            return kn_string(e.s, e.slen);
        }

        static int64_t kn_map_find(kn_map* m, const kn_entry* key) {
            for (int64_t i = 0; i < m->len; i++) {
                if (kn_key_equal(&m->entries[i], key)) return i;
            }
            return -1;
        }

        static void kn_map_set(kn_value container, kn_value key, kn_value value, const char* file, int line) {
            if (container.kind == KN_NIL) {
                kn_panic(file, line, "assignment to entry in a nil map (create one with Map[K, V]{})");
            }
            kn_map* m = container.u.map;
            kn_entry k;
            kn_key_of(key, &k, file, line);
            int64_t at = kn_map_find(m, &k);
            if (at >= 0) { m->entries[at].value = value; return; }
            if (m->len == m->cap) {
                m->cap = m->cap == 0 ? 8 : m->cap * 2;
                m->entries = (kn_entry*)kn_grow(m->entries, sizeof(kn_entry) * (size_t)m->cap);
            }
            m->entries[m->len] = k;
            m->entries[m->len].value = value;
            m->len++;
        }

        static kn_value kn_map_get(kn_value container, kn_value key, kn_value zero, const char* file, int line) {
            if (container.kind == KN_NIL) return zero;
            kn_map* m = container.u.map;
            kn_entry k;
            kn_key_of(key, &k, file, line);
            int64_t at = kn_map_find(m, &k);
            return at >= 0 ? m->entries[at].value : zero;
        }

        static kn_value kn_map_has(kn_value container, kn_value key, const char* file, int line) {
            if (container.kind == KN_NIL) return kn_bool(0);
            kn_entry k;
            kn_key_of(key, &k, file, line);
            return kn_bool(kn_map_find(container.u.map, &k) >= 0);
        }

        static kn_value kn_map_delete(kn_value container, kn_value key, const char* file, int line) {
            if (container.kind == KN_NIL) return kn_nil();
            kn_map* m = container.u.map;
            kn_entry k;
            kn_key_of(key, &k, file, line);
            int64_t at = kn_map_find(m, &k);
            if (at >= 0) {
                for (int64_t i = at; i + 1 < m->len; i++) m->entries[i] = m->entries[i + 1];
                m->len--;
            }
            return kn_nil();
        }

        /* the map's entry indexes in key order: what keys(), values() and 'for range' see */
        static kn_list* kn_map_sorted(kn_map* m) {
            kn_list* l = kn_list_new();
            for (int64_t i = 0; i < m->len; i++) kn_list_push(l, kn_int(i));
            /* insertion sort: maps in Knot programs are small, and this is stable and obvious */
            for (int64_t i = 1; i < m->len; i++) {
                int64_t cur = l->items[i].u.i;
                int64_t j = i - 1;
                while (j >= 0 && kn_key_compare(&m->entries[l->items[j].u.i], &m->entries[cur]) > 0) {
                    l->items[j + 1] = l->items[j];
                    j--;
                }
                l->items[j + 1] = kn_int(cur);
            }
            return l;
        }

        static kn_value kn_map_keys(kn_value container) {
            kn_list* out = kn_list_new();
            if (container.kind != KN_MAP) return kn_lst(out);
            kn_map* m = container.u.map;
            kn_list* order = kn_map_sorted(m);
            for (int64_t i = 0; i < order->len; i++) {
                kn_list_push(out, kn_entry_key(m->entries[order->items[i].u.i]));
            }
            return kn_lst(out);
        }

        static kn_value kn_map_values(kn_value container) {
            kn_list* out = kn_list_new();
            if (container.kind != KN_MAP) return kn_lst(out);
            kn_map* m = container.u.map;
            kn_list* order = kn_map_sorted(m);
            for (int64_t i = 0; i < order->len; i++) {
                kn_list_push(out, m->entries[order->items[i].u.i].value);
            }
            return kn_lst(out);
        }

        /* ---- tuples ---- */
        static kn_tuple* kn_tuple_new(int64_t n) {
            kn_tuple* t = (kn_tuple*)kn_alloc(sizeof(kn_tuple));
            t->len = n;
            t->items = (kn_value*)kn_alloc(sizeof(kn_value) * (size_t)(n > 0 ? n : 1));
            for (int64_t i = 0; i < n; i++) t->items[i] = kn_nil();
            return t;
        }

        static kn_value kn_tuple_item(kn_value v, int i) {
            return v.u.tuple->items[i];
        }

        static void kn_tuple_set(kn_value v, int i, kn_value value) {
            v.u.tuple->items[i] = value;
        }

        /* the value of the entry at a sorted position: what 'for _, v := range someMap' reads */
        static kn_value kn_map_value_at(kn_value container, int64_t entry) {
            return container.u.map->entries[entry].value;
        }

        /* the key of that entry: what 'for k, _ := range someMap' reads */
        static kn_value kn_map_key_at(kn_value container, int64_t entry) {
            return kn_entry_key(container.u.map->entries[entry]);
        }

        /* ---- objects ---- */
        static const char* kn_field_name(const kn_class* cls, int i) {
            return (cls->field_names != NULL && i >= 0 && i < cls->field_count) ? cls->field_names[i] : "";
        }

        static kn_value kn_object_new(const kn_class* cls) {
            kn_object* o = (kn_object*)kn_alloc(sizeof(kn_object));
            o->cls = cls;
            o->fields = (kn_value*)kn_alloc(sizeof(kn_value) * (size_t)(cls->field_count > 0 ? cls->field_count : 1));
            for (int i = 0; i < cls->field_count; i++) o->fields[i] = kn_nil();
            return kn_obj(o);
        }

        static kn_value kn_field_get(kn_value object, int index) {
            return object.u.obj->fields[index];
        }

        static void kn_field_set(kn_value object, int index, kn_value value) {
            object.u.obj->fields[index] = value;
        }

        static kn_value kn_call_method(kn_value object, const char* name, kn_value* args,
                                       const char* file, int line) {
            if (object.kind == KN_NIL) {
                char msg[256];
                snprintf(msg, sizeof msg, "nil pointer dereference: cannot call method '%s' on a nil value", name);
                kn_panic(file, line, msg);
            }
            kn_object* o = object.u.obj;
            for (int i = 0; i < o->cls->method_count; i++) {
                if (strcmp(o->cls->methods[i].name, name) == 0) {
                    /* the class is only known here, so the trace frame is named here too */
                    kn_value result;
                    KN_DYNAMIC_ENTER(o->cls->name, o->cls->methods[i].name, file, line);
                    result = o->cls->methods[i].fn(o, args);
                    KN_LEAVE();
                    return result;
                }
            }
            {
                char msg[256];
                snprintf(msg, sizeof msg, "internal error: class '%s' has no method '%s'", o->cls->name, name);
                kn_panic(file, line, msg);
            }
            return kn_nil();
        }

        /* ---- function values (C1: named functions, C2/C3: closures) ----
           A function value is a thunk with one uniform signature, so a call through it does not
           need to know which function it is. The thunks are generated by the emitter; the typed
           direct call of a named function is untouched.

           A captured variable lives in a *cell* - an kn_value on the heap that the closure and the
           enclosing function both point at. Reading or writing the variable goes through the
           cell, so the two always see the same value. */
        static kn_value* kn_cell(kn_value initial) {
            kn_value* cell = (kn_value*)kn_alloc(sizeof(kn_value));
            *cell = initial;
            return cell;
        }

        static kn_value kn_closure_value(kn_thunk thunk, const char* name, int count, kn_value** cells) {
            kn_function* g = (kn_function*)kn_alloc(sizeof(kn_function));
            g->thunk = thunk;
            g->name = name;
            g->env_count = count;
            g->env = (kn_value**)kn_alloc(sizeof(kn_value*) * (size_t)(count > 0 ? count : 1));
            for (int i = 0; i < count; i++) g->env[i] = cells[i];
            kn_value v = kn_nil();
            v.kind = KN_FUNCTION;
            v.u.fn = g;
            return v;
        }

        static kn_value kn_func_value(kn_thunk thunk, const char* name) {
            return kn_closure_value(thunk, name, 0, NULL);
        }

        static kn_value kn_call_value(kn_value f, kn_value* args, const char* file, int line) {
            kn_value result;
            if (f.kind == KN_NIL) kn_panic(file, line, "nil function value: cannot call a nil function");
            if (f.kind != KN_FUNCTION) kn_panic(file, line, "internal error: this value is not callable");
            /* the value knows its own name ('double', 'closure@12'), so the trace frame does too */
            KN_DYNAMIC_ENTER(NULL, f.u.fn->name, file, line);
            result = f.u.fn->thunk(f.u.fn->env, args);
            KN_LEAVE();
            return result;
        }

        /* ---- defer ----
           A deferred call keeps a callee that is already known (a function value, so a closure keeps
           its cells) and arguments that are already computed, and runs when the frame that
           registered it returns - or while a panic unwinds. Last in, first out. The emitter records
           the frame's position with kn_defer_mark() and calls kn_defer_run(mark) on every return. */
        #define KN_MAX_DEFERS 1024
        typedef struct {
            kn_value callee;
            kn_value* args;
            int argc;
            const char* file;
            int line;
        } kn_defer;
        static kn_defer kn_defers[KN_MAX_DEFERS];
        static int kn_defer_count = 0;

        static int64_t kn_defer_mark(void) { return (int64_t)kn_defer_count; }

        static void kn_defer_push(kn_value callee, kn_value* args, int argc, const char* file, int line) {
            kn_value* copy;
            int i;
            if (kn_defer_count >= KN_MAX_DEFERS) {
                kn_panic(file, line, "too many deferred calls pending (limit 1024)");
            }
            copy = (kn_value*)kn_alloc(sizeof(kn_value) * (size_t)(argc > 0 ? argc : 1));
            for (i = 0; i < argc; i++) copy[i] = args[i];
            kn_defers[kn_defer_count].callee = callee;
            kn_defers[kn_defer_count].args = copy;
            kn_defers[kn_defer_count].argc = argc;
            kn_defers[kn_defer_count].file = file;
            kn_defers[kn_defer_count].line = line;
            kn_defer_count++;
        }

        static void kn_defer_run(int64_t mark) {
            while (kn_defer_count > mark) {
                kn_defer d = kn_defers[--kn_defer_count];
                kn_call_value(d.callee, d.args, d.file, d.line);
            }
        }
        /* ---- 'x is T' ---- */
        static inline kn_value kn_is_kind(kn_value v, kn_kind kind) {
            return kn_bool(v.kind == kind);
        }

        static inline kn_value kn_is_class(kn_value v, const char* name) {
            return kn_bool(v.kind == KN_OBJECT && strcmp(v.u.obj->cls->name, name) == 0);
        }

        static inline kn_value kn_is_trait(kn_value v, const char* trait) {
            if (v.kind != KN_OBJECT) return kn_bool(0);
            const kn_class* cls = v.u.obj->cls;
            for (int i = 0; i < cls->trait_count; i++) {
                if (strcmp(cls->traits[i], trait) == 0) return kn_bool(1);
            }
            return kn_bool(0);
        }
        /* ---- builtins ---- */
        static kn_value kn_len(kn_value v, const char* file, int line) {
            switch (v.kind) {
                case KN_STRING: return kn_int(v.u.s.len);
                case KN_LIST: return kn_int(v.u.list->len);
                case KN_MAP: return kn_int(v.u.map->len);
                case KN_NIL: return kn_int(0);
            }
            kn_panic(file, line, "len needs a string, List or Map");
            return kn_int(0);
        }

        static kn_value kn_append(kn_value list, kn_value value, const char* file, int line) {
            if (list.kind == KN_NIL) {
                kn_list* l = kn_list_new();
                kn_list_push(l, value);
                return kn_lst(l);
            }
            if (list.kind != KN_LIST) kn_panic(file, line, "append expects a List");
            kn_list_push(list.u.list, value);
            return list;
        }

        #endif /* KNOT_RT_H */
        """;
}
