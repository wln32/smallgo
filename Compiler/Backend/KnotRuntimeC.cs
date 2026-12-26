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
           model here needs - values live in sg_value structs that mirror the interpreter's. */
        #ifdef KNOT_GC
        #include <gc.h>
        #endif

        typedef enum {
            SG_NIL = 0, SG_INT, SG_FLOAT, SG_BOOL, SG_STRING, SG_OBJECT, SG_LIST, SG_MAP, SG_TUPLE,
            SG_FUNCTION
        } sg_kind;

        typedef struct sg_value sg_value;
        typedef struct sg_object sg_object;
        typedef struct sg_list sg_list;
        typedef struct sg_map sg_map;
        typedef struct sg_tuple sg_tuple;
        typedef struct sg_class sg_class;

        typedef sg_value (*sg_fn)(sg_object*, sg_value*);

        /* A function value: one uniform call signature, so a call through the value does not need
           to know which function it is. A named function keeps no cells (C1); a closure keeps one
           cell per captured variable (C2/C3) - the cells are the variables themselves, which is
           what makes capture by reference work. */
        typedef sg_value (*sg_thunk)(sg_value** env, sg_value* args);

        typedef struct sg_function {
            sg_thunk thunk;
            const char* name;
            int env_count;
            sg_value** env;
        } sg_function;

        typedef struct {
            const char* name;
            sg_fn fn;
        } sg_method;

        struct sg_value {
            sg_kind kind;
            union {
                int64_t i;
                double f;
                int b;
                struct { char* data; int64_t len; } s;
                sg_object* obj;
                sg_list* list;
                sg_map* map;
                sg_tuple* tuple;
                sg_function* fn;
            } u;
        };

        struct sg_class {
            const char* name;
            int field_count;
            const char* const* field_names;
            const sg_method* methods;
            int method_count;
            const char* const* traits;      /* the traits this class implements, for 'x is Trait' */
            int trait_count;
        };

        struct sg_object {
            const sg_class* cls;
            sg_value* fields;
        };

        struct sg_list {
            int64_t len;
            int64_t cap;
            sg_value* items;
        };

        struct sg_tuple {
            int64_t len;
            sg_value* items;
        };

        typedef struct {
            sg_kind kind;      /* SG_INT, SG_BOOL or SG_STRING: a map key */
            int64_t i;
            int b;
            char* s;
            int64_t slen;
            sg_value value;
        } sg_entry;

        struct sg_map {
            int64_t len;
            int64_t cap;
            sg_entry* entries;
        };

        /* ---- forward declarations: helpers used before their definition ---- */
        static double sg_as_double(sg_value v, const char* file, int line);
        static sg_value sg_concat(sg_value a, sg_value b);
        static int sg_compare(sg_value a, sg_value b, const char* file, int line);
        static int sg_equal(sg_value a, sg_value b);
        static char* sg_display(sg_value v);
        static const char* sg_field_name(const sg_class* cls, int i);
        static sg_value sg_entry_key(const sg_entry e);
        static sg_list* sg_map_sorted(sg_map* m);
        static sg_list* sg_list_new(void);
        static sg_list* sg_list_push(sg_list* l, sg_value v);
        static sg_value sg_nil(void);

        /* ---- errors and the step budget ---- */
        extern int64_t sg_steps;
        extern int64_t sg_max_steps;

        /* The call stack, for a panic's trace. Only a debug build keeps one (-DKNOT_DEBUG, which is
           what 'knot build --debug' passes): SG_ENTER/SG_LEAVE then compile to nothing, so a release
           binary has neither the array nor the calls in it. */
        #ifdef KNOT_DEBUG
        #define SG_MAX_FRAMES 512
        static struct {
            const char* cls;      /* owning class for a dynamically dispatched method, else NULL */
            const char* name;
            const char* file;
            int line;
        } sg_frames[SG_MAX_FRAMES];
        static int sg_frame_count = 0;

        static void sg_frame_push(const char* cls, const char* name, const char* file, int line) {
            if (sg_frame_count >= SG_MAX_FRAMES) return;
            sg_frames[sg_frame_count].cls = cls;
            sg_frames[sg_frame_count].name = name;
            sg_frames[sg_frame_count].file = file;
            sg_frames[sg_frame_count].line = line;
            sg_frame_count++;
        }

        static void sg_print_trace(void) {
            if (sg_frame_count == 0) return;
            fprintf(stderr, "stack trace (most recent call first):\n");
            for (int i = sg_frame_count - 1; i >= 0; i--) {
                if (sg_frames[i].cls != NULL) {
                    fprintf(stderr, "  at %s.%s (%s:%d)\n", sg_frames[i].cls, sg_frames[i].name,
                            sg_frames[i].file, sg_frames[i].line);
                } else {
                    fprintf(stderr, "  at %s (%s:%d)\n", sg_frames[i].name,
                            sg_frames[i].file, sg_frames[i].line);
                }
            }
        }

        #define SG_ENTER(cls, name, file, line) sg_frame_push((cls), (name), (file), (line))
        #define SG_LEAVE() do { if (sg_frame_count > 0) sg_frame_count--; } while (0)
        #define SG_DYNAMIC_ENTER(cls, name, file, line) sg_frame_push((cls), (name), (file), (line))
        #else
        #define SG_ENTER(cls, name, file, line) ((void)0)
        #define SG_LEAVE() ((void)0)
        #define SG_DYNAMIC_ENTER(cls, name, file, line) ((void)0)
        #define sg_print_trace() ((void)0)
        #endif

        static void sg_panic(const char* file, int line, const char* message) {
            fflush(stdout);
            fprintf(stderr, "%s:%d: runtime error: %s\n", file, line, message);
            sg_print_trace();
            exit(1);
        }

        static void sg_check_steps(const char* file, int line) {
            if (sg_steps > sg_max_steps) {
                fflush(stdout);
                fprintf(stderr, "%s:%d: runtime error: execution step limit of %lld exceeded (infinite loop?)\n",
                        file, line, (long long)sg_max_steps);
                sg_print_trace();
                exit(1);
            }
        }

        /* panic(value): the program stopping on purpose, which is not a runtime error - it has its
           own word ("panic:") and its own exit code (2) */
        static void sg_panic_value(sg_value v, const char* file, int line) {
            fflush(stdout);
            fprintf(stderr, "%s:%d: panic: %s\n", file, line, sg_display(v));
            sg_print_trace();
            exit(2);
        }

        /* ---- allocation ---- */
        #ifdef KNOT_GC
        /* GC_MALLOC hands back cleared memory, so it is calloc's drop-in replacement here.
           GC_REALLOC keeps the old block reachable for the collector while it copies. */
        static void* sg_alloc(size_t n) {
            void* p = GC_MALLOC(n);
            if (p == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return p;
        }

        static void* sg_grow(void* p, size_t n) {
            void* q = GC_REALLOC(p, n);
            if (q == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return q;
        }
        #else
        static void* sg_alloc(size_t n) {
            void* p = calloc(1, n);
            if (p == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return p;
        }

        static void* sg_grow(void* p, size_t n) {
            void* q = realloc(p, n);
            if (q == NULL) { fprintf(stderr, "runtime error: out of memory\n"); exit(1); }
            return q;
        }
        #endif

        /* ---- value constructors ---- */
        static sg_value sg_nil(void) { sg_value v; memset(&v, 0, sizeof v); v.kind = SG_NIL; return v; }
        static sg_value sg_int(int64_t x) { sg_value v = sg_nil(); v.kind = SG_INT; v.u.i = x; return v; }
        static sg_value sg_float(double x) { sg_value v = sg_nil(); v.kind = SG_FLOAT; v.u.f = x; return v; }
        static sg_value sg_bool(int x) { sg_value v = sg_nil(); v.kind = SG_BOOL; v.u.b = x ? 1 : 0; return v; }
        static sg_value sg_obj(sg_object* o) { sg_value v = sg_nil(); v.kind = SG_OBJECT; v.u.obj = o; return v; }
        static sg_value sg_lst(sg_list* l) { sg_value v = sg_nil(); v.kind = SG_LIST; v.u.list = l; return v; }
        static sg_value sg_mp(sg_map* m) { sg_value v = sg_nil(); v.kind = SG_MAP; v.u.map = m; return v; }
        static sg_value sg_tpl(sg_tuple* t) { sg_value v = sg_nil(); v.kind = SG_TUPLE; v.u.tuple = t; return v; }

        static sg_value sg_string(const char* data, int64_t len) {
            sg_value v = sg_nil();
            v.kind = SG_STRING;
            v.u.s.data = (char*)sg_alloc((size_t)len + 1);
            if (len > 0) memcpy(v.u.s.data, data, (size_t)len);
            v.u.s.data[len] = '\0';
            v.u.s.len = len;
            return v;
        }

        static sg_value sg_str_copy(const char* text) {
            return sg_string(text, (int64_t)strlen(text));
        }

        /* ---- truthiness, numbers ---- */
        static int sg_truthy(sg_value v) { return v.kind == SG_BOOL ? v.u.b : 0; }

        static double sg_as_double(sg_value v, const char* file, int line) {
            if (v.kind == SG_INT) return (double)v.u.i;
            if (v.kind == SG_FLOAT) return v.u.f;
            sg_panic(file, line, "numeric operand expected");
            return 0;
        }

        /* the checked conversions: a pinned int64 <-> float64 (C# implicit lifting) */
        static sg_value sg_to_float(sg_value v) {
            return v.kind == SG_INT ? sg_float((double)v.u.i) : v;
        }

        static sg_value sg_to_int(sg_value v) {
            return v.kind == SG_FLOAT ? sg_int((int64_t)v.u.f) : v;
        }

        /* ---- the unboxed fast path ----
           An int64 local, parameter or arithmetic result is a plain C int64_t; these four are the
           boundary between that and a boxed sg_value. sg_as_i64 accepts a float the way sg_to_int
           does, so a value the checker pinned still converts the same way. */
        static inline int64_t sg_as_i64(sg_value v) {
            if (v.kind == SG_INT) return v.u.i;
            if (v.kind == SG_FLOAT) return (int64_t)v.u.f;
            sg_panic("(generated)", 0, "internal error: an int64 value was expected");
            return 0;
        }

        static inline double sg_as_f64(sg_value v) {
            if (v.kind == SG_FLOAT) return v.u.f;
            if (v.kind == SG_INT) return (double)v.u.i;
            sg_panic("(generated)", 0, "internal error: a float64 value was expected");
            return 0;
        }

        static inline int64_t sg_idiv(int64_t a, int64_t b, const char* file, int line) {
            if (b == 0) sg_panic(file, line, "integer division by zero");
            return a / b;
        }

        static inline int64_t sg_imod(int64_t a, int64_t b, const char* file, int line) {
            if (b == 0) sg_panic(file, line, "integer division by zero");
            return a % b;
        }

        /* ---- printing ---- */
        /* .NET prints a double with the shortest text that round-trips ("R"). Try 15, 16 then 17
           significant digits: the first one that parses back to the same double is that text. */
        static void sg_format_double(char* buf, int cap, double d) {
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

        static void sg_print_buf(char* out, int64_t* at, int64_t cap, const char* text) {
            int64_t n = (int64_t)strlen(text);
            if (*at + n >= cap) n = cap - *at - 1;
            if (n > 0) memcpy(out + *at, text, (size_t)n);
            *at += n;
            out[*at] = '\0';
        }

        static char* sg_display(sg_value v);
        static const char* sg_field_name(const sg_class* cls, int i);
        static sg_value sg_entry_key(const sg_entry e);
        static sg_list* sg_map_sorted(sg_map* m);

        static void sg_display_into(char* out, int64_t* at, int64_t cap, sg_value v, int depth) {
            char buf[64];
            switch (v.kind) {
                case SG_NIL: sg_print_buf(out, at, cap, "nil"); break;
                case SG_FUNCTION:
                    sg_print_buf(out, at, cap, "<func ");
                    sg_print_buf(out, at, cap, v.u.fn->name);
                    sg_print_buf(out, at, cap, ">");
                    break;
                case SG_INT:
                    snprintf(buf, sizeof buf, "%lld", (long long)v.u.i);
                    sg_print_buf(out, at, cap, buf);
                    break;
                case SG_FLOAT:
                    sg_format_double(buf, (int)sizeof buf, v.u.f);
                    sg_print_buf(out, at, cap, buf);
                    break;
                case SG_BOOL: sg_print_buf(out, at, cap, v.u.b ? "true" : "false"); break;
                case SG_STRING:
                    if (v.u.s.len > 0) {
                        int64_t n = v.u.s.len;
                        if (*at + n >= cap) n = cap - *at - 1;
                        if (n > 0) memcpy(out + *at, v.u.s.data, (size_t)n);
                        *at += n;
                        out[*at] = '\0';
                    }
                    break;
                case SG_OBJECT: {
                    /* Class{name: value, ...} - exactly what RuntimeValue.Display prints */
                    sg_object* o = v.u.obj;
                    sg_print_buf(out, at, cap, o->cls->name);
                    if (depth > 8) { sg_print_buf(out, at, cap, "{...}"); break; }
                    sg_print_buf(out, at, cap, "{");
                    for (int i = 0; i < o->cls->field_count; i++) {
                        if (i > 0) sg_print_buf(out, at, cap, ", ");
                        sg_print_buf(out, at, cap, sg_field_name(o->cls, i));
                        sg_print_buf(out, at, cap, ": ");
                        sg_display_into(out, at, cap, o->fields[i], depth + 1);
                    }
                    sg_print_buf(out, at, cap, "}");
                    break;
                }
                case SG_LIST: {
                    if (depth > 8) { sg_print_buf(out, at, cap, "[...]"); break; }
                    sg_print_buf(out, at, cap, "[");
                    for (int64_t i = 0; i < v.u.list->len; i++) {
                        if (i > 0) sg_print_buf(out, at, cap, ", ");
                        sg_display_into(out, at, cap, v.u.list->items[i], depth + 1);
                    }
                    sg_print_buf(out, at, cap, "]");
                    break;
                }
                case SG_MAP: {
                    if (depth > 8) { sg_print_buf(out, at, cap, "{...}"); break; }
                    sg_print_buf(out, at, cap, "{");
                    sg_list* order = sg_map_sorted(v.u.map);
                    for (int64_t i = 0; i < order->len; i++) {
                        if (i > 0) sg_print_buf(out, at, cap, ", ");
                        sg_entry e = v.u.map->entries[order->items[i].u.i];
                        sg_display_into(out, at, cap, sg_entry_key(e), depth + 1);
                        sg_print_buf(out, at, cap, ": ");
                        sg_display_into(out, at, cap, e.value, depth + 1);
                    }
                    sg_print_buf(out, at, cap, "}");
                    break;
                }
                case SG_TUPLE: {
                    if (depth > 8) { sg_print_buf(out, at, cap, "(...)"); break; }
                    sg_print_buf(out, at, cap, "(");
                    for (int64_t i = 0; i < v.u.tuple->len; i++) {
                        if (i > 0) sg_print_buf(out, at, cap, ", ");
                        sg_display_into(out, at, cap, v.u.tuple->items[i], depth + 1);
                    }
                    sg_print_buf(out, at, cap, ")");
                    break;
                }
            }
        }

        static char* sg_display(sg_value v) {
            int64_t cap = 256;
            while (1) {
                char* buf = (char*)sg_alloc((size_t)cap);
                int64_t at = 0;
                buf[0] = '\0';
                sg_display_into(buf, &at, cap, v, 0);
                if (at < cap - 1) return buf;
                cap *= 2;
            }
        }

        static void sg_print_value(sg_value v) {
            char* text = sg_display(v);
            fputs(text, stdout);
        }

        static sg_value sg_str_of(sg_value v) {
            return sg_str_copy(sg_display(v));
        }

        /* ---- arithmetic ---- */
        /* Lifted operators: an operand without a value turns arithmetic into "no value" and a
           relational comparison into false - the same rules EvalBinary applies. */
        static sg_value sg_add(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_nil();
            if (a.kind == SG_STRING) return sg_concat(a, b);
            if (a.kind == SG_INT && b.kind == SG_INT) return sg_int((int64_t)((uint64_t)a.u.i + (uint64_t)b.u.i));
            return sg_float(sg_as_double(a, file, line) + sg_as_double(b, file, line));
        }

        static sg_value sg_sub(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_nil();
            if (a.kind == SG_INT && b.kind == SG_INT) return sg_int((int64_t)((uint64_t)a.u.i - (uint64_t)b.u.i));
            return sg_float(sg_as_double(a, file, line) - sg_as_double(b, file, line));
        }

        static sg_value sg_mul(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_nil();
            if (a.kind == SG_INT && b.kind == SG_INT) return sg_int((int64_t)((uint64_t)a.u.i * (uint64_t)b.u.i));
            return sg_float(sg_as_double(a, file, line) * sg_as_double(b, file, line));
        }

        static sg_value sg_div(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_nil();
            if (a.kind == SG_INT && b.kind == SG_INT) {
                if (b.u.i == 0) sg_panic(file, line, "integer division by zero");
                return sg_int(a.u.i / b.u.i);
            }
            return sg_float(sg_as_double(a, file, line) / sg_as_double(b, file, line));
        }

        static sg_value sg_mod(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_nil();
            if (b.kind != SG_INT || b.u.i == 0) sg_panic(file, line, "integer division by zero");
            return sg_int(a.u.i % b.u.i);
        }

        static sg_value sg_lt(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_bool(0);
            return sg_bool(sg_compare(a, b, file, line) < 0);
        }

        static sg_value sg_le(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_bool(0);
            return sg_bool(sg_compare(a, b, file, line) <= 0);
        }

        static sg_value sg_gt(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_bool(0);
            return sg_bool(sg_compare(a, b, file, line) > 0);
        }

        static sg_value sg_ge(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return sg_bool(0);
            return sg_bool(sg_compare(a, b, file, line) >= 0);
        }

        static sg_value sg_neg(sg_value a, const char* file, int line) {
            if (a.kind == SG_NIL) return a;                 /* lifted negation of an empty Nullable */
            if (a.kind == SG_INT) return sg_int(-a.u.i);
            return sg_float(-sg_as_double(a, file, line));
        }

        static sg_value sg_not(sg_value a) { return sg_bool(!sg_truthy(a)); }

        static sg_value sg_concat(sg_value a, sg_value b) {
            char* x = sg_display(a);
            char* y = sg_display(b);
            int64_t lx = (int64_t)strlen(x), ly = (int64_t)strlen(y);
            char* buf = (char*)sg_alloc((size_t)(lx + ly + 1));
            memcpy(buf, x, (size_t)lx);
            memcpy(buf + lx, y, (size_t)ly);
            buf[lx + ly] = '\0';
            sg_value v = sg_nil();
            v.kind = SG_STRING;
            v.u.s.data = buf;
            v.u.s.len = lx + ly;
            return v;
        }

        /* ---- comparison (Compare in the interpreter) ---- */
        static int sg_compare(sg_value a, sg_value b, const char* file, int line) {
            if (a.kind == SG_STRING && b.kind == SG_STRING) {
                int64_t n = a.u.s.len < b.u.s.len ? a.u.s.len : b.u.s.len;
                int c = n > 0 ? memcmp(a.u.s.data, b.u.s.data, (size_t)n) : 0;
                if (c != 0) return c < 0 ? -1 : 1;
                if (a.u.s.len == b.u.s.len) return 0;
                return a.u.s.len < b.u.s.len ? -1 : 1;
            }
            double x = sg_as_double(a, file, line), y = sg_as_double(b, file, line);
            if (x < y) return -1;
            if (x > y) return 1;
            return 0;
        }

        static int sg_equal(sg_value a, sg_value b) {
            if (a.kind == SG_NIL || b.kind == SG_NIL) return a.kind == b.kind;
            if (a.kind != b.kind) {
                /* int and float compare by value; anything else of a different kind is not equal */
                if ((a.kind == SG_INT && b.kind == SG_FLOAT) || (a.kind == SG_FLOAT && b.kind == SG_INT)) {
                    return sg_as_double(a, "", 0) == sg_as_double(b, "", 0);
                }
                return 0;
            }
            switch (a.kind) {
                case SG_INT: return a.u.i == b.u.i;
                case SG_FLOAT: return a.u.f == b.u.f;
                case SG_BOOL: return a.u.b == b.u.b;
                case SG_STRING:
                    return a.u.s.len == b.u.s.len &&
                           (a.u.s.len == 0 || memcmp(a.u.s.data, b.u.s.data, (size_t)a.u.s.len) == 0);
                case SG_OBJECT: return a.u.obj == b.u.obj;
                case SG_FUNCTION: {
                    /* the same code over the same cells: the same function, or a closure over the
                       same variables (two evaluations of one literal in one scope are equal) */
                    const sg_function* x = a.u.fn;
                    const sg_function* y = b.u.fn;
                    if (x->thunk != y->thunk || x->env_count != y->env_count) return 0;
                    for (int i = 0; i < x->env_count; i++) {
                        if (x->env[i] != y->env[i]) return 0;
                    }
                    return 1;
                }
                case SG_LIST: return a.u.list == b.u.list;
                case SG_MAP: return a.u.map == b.u.map;
                case SG_TUPLE: {
                    if (a.u.tuple->len != b.u.tuple->len) return 0;
                    for (int64_t i = 0; i < a.u.tuple->len; i++) {
                        if (!sg_equal(a.u.tuple->items[i], b.u.tuple->items[i])) return 0;
                    }
                    return 1;
                }
            }
            return 0;
        }

        /* ---- lists ---- */
        static sg_list* sg_list_new(void) {
            sg_list* l = (sg_list*)sg_alloc(sizeof(sg_list));
            l->len = 0; l->cap = 0; l->items = NULL;
            return l;
        }

        static sg_list* sg_list_push(sg_list* l, sg_value v) {
            if (l->len == l->cap) {
                l->cap = l->cap == 0 ? 8 : l->cap * 2;
                l->items = (sg_value*)sg_grow(l->items, sizeof(sg_value) * (size_t)l->cap);
            }
            l->items[l->len++] = v;
            return l;
        }

        static sg_value sg_list_get(sg_value container, sg_value index, const char* file, int line) {
            sg_list* l = container.u.list;
            if (index.kind != SG_INT) sg_panic(file, line, "list index must be int64");
            int64_t i = index.u.i;
            if (i < 0 || i >= l->len) {
                char msg[128];
                snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)l->len);
                sg_panic(file, line, msg);
            }
            return l->items[i];
        }

        static void sg_list_set(sg_value container, sg_value index, sg_value value, const char* file, int line) {
            sg_list* l = container.u.list;
            if (index.kind != SG_INT) sg_panic(file, line, "list index must be int64");
            int64_t i = index.u.i;
            if (i < 0 || i >= l->len) {
                char msg[128];
                snprintf(msg, sizeof msg, "index out of range [%lld] with length %lld", (long long)i, (long long)l->len);
                sg_panic(file, line, msg);
            }
            l->items[i] = value;
        }

        /* ---- maps ---- */
        static sg_map* sg_map_new(void) {
            sg_map* m = (sg_map*)sg_alloc(sizeof(sg_map));
            m->len = 0; m->cap = 0; m->entries = NULL;
            return m;
        }

        static int sg_key_of(sg_value v, sg_entry* out, const char* file, int line) {
            memset(out, 0, sizeof *out);
            if (v.kind == SG_INT) { out->kind = SG_INT; out->i = v.u.i; return 1; }
            if (v.kind == SG_BOOL) { out->kind = SG_BOOL; out->b = v.u.b; return 1; }
            if (v.kind == SG_STRING) {
                out->kind = SG_STRING;
                out->s = v.u.s.data;
                out->slen = v.u.s.len;
                return 1;
            }
            sg_panic(file, line, "map keys must be int64, string or bool");
            return 0;
        }

        static int sg_key_equal(const sg_entry* a, const sg_entry* b) {
            if (a->kind != b->kind) return 0;
            switch (a->kind) {
                case SG_INT: return a->i == b->i;
                case SG_BOOL: return a->b == b->b;
                case SG_STRING:
                    return a->slen == b->slen && (a->slen == 0 || memcmp(a->s, b->s, (size_t)a->slen) == 0);
            }
            return 0;
        }

        static int sg_key_compare(const sg_entry* a, const sg_entry* b) {
            if (a->kind != b->kind) return (int)a->kind - (int)b->kind;
            switch (a->kind) {
                case SG_INT: return a->i < b->i ? -1 : (a->i > b->i ? 1 : 0);
                case SG_BOOL: return a->b - b->b;
                case SG_STRING: {
                    int64_t n = a->slen < b->slen ? a->slen : b->slen;
                    int c = n > 0 ? memcmp(a->s, b->s, (size_t)n) : 0;
                    if (c != 0) return c < 0 ? -1 : 1;
                    if (a->slen == b->slen) return 0;
                    return a->slen < b->slen ? -1 : 1;
                }
            }
            return 0;
        }

        static sg_value sg_entry_key(const sg_entry e) {
            if (e.kind == SG_INT) return sg_int(e.i);
            if (e.kind == SG_BOOL) return sg_bool(e.b);
            return sg_string(e.s, e.slen);
        }

        static int64_t sg_map_find(sg_map* m, const sg_entry* key) {
            for (int64_t i = 0; i < m->len; i++) {
                if (sg_key_equal(&m->entries[i], key)) return i;
            }
            return -1;
        }

        static void sg_map_set(sg_value container, sg_value key, sg_value value, const char* file, int line) {
            if (container.kind == SG_NIL) {
                sg_panic(file, line, "assignment to entry in a nil map (create one with Map[K, V]{})");
            }
            sg_map* m = container.u.map;
            sg_entry k;
            sg_key_of(key, &k, file, line);
            int64_t at = sg_map_find(m, &k);
            if (at >= 0) { m->entries[at].value = value; return; }
            if (m->len == m->cap) {
                m->cap = m->cap == 0 ? 8 : m->cap * 2;
                m->entries = (sg_entry*)sg_grow(m->entries, sizeof(sg_entry) * (size_t)m->cap);
            }
            m->entries[m->len] = k;
            m->entries[m->len].value = value;
            m->len++;
        }

        static sg_value sg_map_get(sg_value container, sg_value key, sg_value zero, const char* file, int line) {
            if (container.kind == SG_NIL) return zero;
            sg_map* m = container.u.map;
            sg_entry k;
            sg_key_of(key, &k, file, line);
            int64_t at = sg_map_find(m, &k);
            return at >= 0 ? m->entries[at].value : zero;
        }

        static sg_value sg_map_has(sg_value container, sg_value key, const char* file, int line) {
            if (container.kind == SG_NIL) return sg_bool(0);
            sg_entry k;
            sg_key_of(key, &k, file, line);
            return sg_bool(sg_map_find(container.u.map, &k) >= 0);
        }

        static sg_value sg_map_delete(sg_value container, sg_value key, const char* file, int line) {
            if (container.kind == SG_NIL) return sg_nil();
            sg_map* m = container.u.map;
            sg_entry k;
            sg_key_of(key, &k, file, line);
            int64_t at = sg_map_find(m, &k);
            if (at >= 0) {
                for (int64_t i = at; i + 1 < m->len; i++) m->entries[i] = m->entries[i + 1];
                m->len--;
            }
            return sg_nil();
        }

        /* the map's entry indexes in key order: what keys(), values() and 'for range' see */
        static sg_list* sg_map_sorted(sg_map* m) {
            sg_list* l = sg_list_new();
            for (int64_t i = 0; i < m->len; i++) sg_list_push(l, sg_int(i));
            /* insertion sort: maps in Knot programs are small, and this is stable and obvious */
            for (int64_t i = 1; i < m->len; i++) {
                int64_t cur = l->items[i].u.i;
                int64_t j = i - 1;
                while (j >= 0 && sg_key_compare(&m->entries[l->items[j].u.i], &m->entries[cur]) > 0) {
                    l->items[j + 1] = l->items[j];
                    j--;
                }
                l->items[j + 1] = sg_int(cur);
            }
            return l;
        }

        static sg_value sg_map_keys(sg_value container) {
            sg_list* out = sg_list_new();
            if (container.kind != SG_MAP) return sg_lst(out);
            sg_map* m = container.u.map;
            sg_list* order = sg_map_sorted(m);
            for (int64_t i = 0; i < order->len; i++) {
                sg_list_push(out, sg_entry_key(m->entries[order->items[i].u.i]));
            }
            return sg_lst(out);
        }

        static sg_value sg_map_values(sg_value container) {
            sg_list* out = sg_list_new();
            if (container.kind != SG_MAP) return sg_lst(out);
            sg_map* m = container.u.map;
            sg_list* order = sg_map_sorted(m);
            for (int64_t i = 0; i < order->len; i++) {
                sg_list_push(out, m->entries[order->items[i].u.i].value);
            }
            return sg_lst(out);
        }

        /* ---- tuples ---- */
        static sg_tuple* sg_tuple_new(int64_t n) {
            sg_tuple* t = (sg_tuple*)sg_alloc(sizeof(sg_tuple));
            t->len = n;
            t->items = (sg_value*)sg_alloc(sizeof(sg_value) * (size_t)(n > 0 ? n : 1));
            for (int64_t i = 0; i < n; i++) t->items[i] = sg_nil();
            return t;
        }

        static sg_value sg_tuple_item(sg_value v, int i) {
            return v.u.tuple->items[i];
        }

        static void sg_tuple_set(sg_value v, int i, sg_value value) {
            v.u.tuple->items[i] = value;
        }

        /* the value of the entry at a sorted position: what 'for _, v := range someMap' reads */
        static sg_value sg_map_value_at(sg_value container, int64_t entry) {
            return container.u.map->entries[entry].value;
        }

        /* the key of that entry: what 'for k, _ := range someMap' reads */
        static sg_value sg_map_key_at(sg_value container, int64_t entry) {
            return sg_entry_key(container.u.map->entries[entry]);
        }

        /* ---- objects ---- */
        static const char* sg_field_name(const sg_class* cls, int i) {
            return (cls->field_names != NULL && i >= 0 && i < cls->field_count) ? cls->field_names[i] : "";
        }

        static sg_value sg_object_new(const sg_class* cls) {
            sg_object* o = (sg_object*)sg_alloc(sizeof(sg_object));
            o->cls = cls;
            o->fields = (sg_value*)sg_alloc(sizeof(sg_value) * (size_t)(cls->field_count > 0 ? cls->field_count : 1));
            for (int i = 0; i < cls->field_count; i++) o->fields[i] = sg_nil();
            return sg_obj(o);
        }

        static sg_value sg_field_get(sg_value object, int index) {
            return object.u.obj->fields[index];
        }

        static void sg_field_set(sg_value object, int index, sg_value value) {
            object.u.obj->fields[index] = value;
        }

        static sg_value sg_call_method(sg_value object, const char* name, sg_value* args,
                                       const char* file, int line) {
            if (object.kind == SG_NIL) {
                char msg[256];
                snprintf(msg, sizeof msg, "nil pointer dereference: cannot call method '%s' on a nil value", name);
                sg_panic(file, line, msg);
            }
            sg_object* o = object.u.obj;
            for (int i = 0; i < o->cls->method_count; i++) {
                if (strcmp(o->cls->methods[i].name, name) == 0) {
                    /* the class is only known here, so the trace frame is named here too */
                    sg_value result;
                    SG_DYNAMIC_ENTER(o->cls->name, o->cls->methods[i].name, file, line);
                    result = o->cls->methods[i].fn(o, args);
                    SG_LEAVE();
                    return result;
                }
            }
            {
                char msg[256];
                snprintf(msg, sizeof msg, "internal error: class '%s' has no method '%s'", o->cls->name, name);
                sg_panic(file, line, msg);
            }
            return sg_nil();
        }

        /* ---- function values (C1: named functions, C2/C3: closures) ----
           A function value is a thunk with one uniform signature, so a call through it does not
           need to know which function it is. The thunks are generated by the emitter; the typed
           direct call of a named function is untouched.

           A captured variable lives in a *cell* - an sg_value on the heap that the closure and the
           enclosing function both point at. Reading or writing the variable goes through the
           cell, so the two always see the same value. */
        static sg_value* sg_cell(sg_value initial) {
            sg_value* cell = (sg_value*)sg_alloc(sizeof(sg_value));
            *cell = initial;
            return cell;
        }

        static sg_value sg_closure_value(sg_thunk thunk, const char* name, int count, sg_value** cells) {
            sg_function* g = (sg_function*)sg_alloc(sizeof(sg_function));
            g->thunk = thunk;
            g->name = name;
            g->env_count = count;
            g->env = (sg_value**)sg_alloc(sizeof(sg_value*) * (size_t)(count > 0 ? count : 1));
            for (int i = 0; i < count; i++) g->env[i] = cells[i];
            sg_value v = sg_nil();
            v.kind = SG_FUNCTION;
            v.u.fn = g;
            return v;
        }

        static sg_value sg_func_value(sg_thunk thunk, const char* name) {
            return sg_closure_value(thunk, name, 0, NULL);
        }

        static sg_value sg_call_value(sg_value f, sg_value* args, const char* file, int line) {
            sg_value result;
            if (f.kind == SG_NIL) sg_panic(file, line, "nil function value: cannot call a nil function");
            if (f.kind != SG_FUNCTION) sg_panic(file, line, "internal error: this value is not callable");
            /* the value knows its own name ('double', 'closure@12'), so the trace frame does too */
            SG_DYNAMIC_ENTER(NULL, f.u.fn->name, file, line);
            result = f.u.fn->thunk(f.u.fn->env, args);
            SG_LEAVE();
            return result;
        }
        /* ---- 'x is T' ---- */
        static inline sg_value sg_is_kind(sg_value v, sg_kind kind) {
            return sg_bool(v.kind == kind);
        }

        static inline sg_value sg_is_class(sg_value v, const char* name) {
            return sg_bool(v.kind == SG_OBJECT && strcmp(v.u.obj->cls->name, name) == 0);
        }

        static inline sg_value sg_is_trait(sg_value v, const char* trait) {
            if (v.kind != SG_OBJECT) return sg_bool(0);
            const sg_class* cls = v.u.obj->cls;
            for (int i = 0; i < cls->trait_count; i++) {
                if (strcmp(cls->traits[i], trait) == 0) return sg_bool(1);
            }
            return sg_bool(0);
        }
        /* ---- builtins ---- */
        static sg_value sg_len(sg_value v, const char* file, int line) {
            switch (v.kind) {
                case SG_STRING: return sg_int(v.u.s.len);
                case SG_LIST: return sg_int(v.u.list->len);
                case SG_MAP: return sg_int(v.u.map->len);
                case SG_NIL: return sg_int(0);
            }
            sg_panic(file, line, "len needs a string, List or Map");
            return sg_int(0);
        }

        static sg_value sg_append(sg_value list, sg_value value, const char* file, int line) {
            if (list.kind == SG_NIL) {
                sg_list* l = sg_list_new();
                sg_list_push(l, value);
                return sg_lst(l);
            }
            if (list.kind != SG_LIST) sg_panic(file, line, "append expects a List");
            sg_list_push(list.u.list, value);
            return list;
        }

        #endif /* KNOT_RT_H */
        """;
}
