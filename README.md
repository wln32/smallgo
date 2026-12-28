# Knot — 带编译期 Lisp 求值的 Go 子集编译器

Knot 是一门 Go 风格的极小子集语言：4 个标量类型（`int64`、`float64`、`bool`、`string`）、`class`，
以及内置泛型类型 `List[T]` / `Map[K, V]` / `Nullable[T]` / `Tuple[...]`；并且内嵌了一个**零依赖的 Lisp 引擎**，用来做**编译期求值**（`comptime`）。

亮点是 `if comptime (...)`：条件在编译期求值，**未被选中的分支会在类型检查之前被整段删除**，
所以那段代码根本不需要合法、不需要类型正确、甚至可以引用不存在的类。

```go
if comptime (class? "Debugger") {
    d := Debugger{}      // 只有存在 Debugger 类时才会被编译
    println(d.enabled)
} else {
    println("这段永远不会被编译：" + 1 / "no")
}
```

零第三方依赖（只用 .NET BCL）。当前后端是树遍历解释器，语义先固定下来，字节码 VM 留在后面。

**为什么叫 Knot**：Go 子集和编译期 Lisp 打成了一个结——语法是 Go 的，编译期那把钥匙是 Lisp 的。
源文件后缀是 `.knot`。

```powershell
knot run examples\hello.knot          # CLI 就是 knot
```

---

## 快速开始

```powershell
dotnet build                               # 产物: bin\Debug\net10.0\knot.exe
                                           #       lsp\bin\Debug\net10.0\knot-lsp.exe
.\bin\Debug\net10.0\knot.exe run examples\hello.knot
.\bin\Debug\net10.0\knot.exe run examples\multifile\main.knot examples\multifile\shapes.knot
dotnet build tools\knot-tests -c Release   # 测试运行器：一个核跑一个用例
.\tools\knot-tests\bin\Release\net10.0\knot-tests.exe            # interp + c + stress + gc，约 50 秒
.\tools\knot-tests\bin\Release\net10.0\knot-tests.exe --suite c  # 只跑 C++ 后端（knot build -> g++ -> 原生 exe）
.\tools\knot-tests\bin\Release\net10.0\knot-tests.exe bench      # tests/bench 的峰值/耗时对比
.\tests\test-lsp.ps1                       # 语言服务器的脚本化会话测试
.\tests\test-panic.ps1                     # panic：退出码 2，release 不打堆栈 / --debug 打堆栈
.\tests\test-extern.ps1                    # extern func：C shim 走 --link-arg，类型跨界，解释器拒绝
.\tests\test-differential.ps1              # 随机程序（knot gen <seed>）：解释器 vs C++ 后端逐字节比对

# 原生单文件 exe（NativeAOT，不需要装 .NET 运行时）
dotnet publish knot.csproj         -c Release -r win-x64 -p:KnotNative=true   # -> knot.exe      2.41 MB
dotnet publish lsp\knot-lsp.csproj -c Release -r win-x64 -p:KnotNative=true   # -> knot-lsp.exe  2.61 MB
```

### 两个可执行文件

| 程序 | 是什么 | 为什么分开 |
|---|---|---|
| `knot.exe` | 编译器 CLI（`run`/`check`/`ast`/`types`/`symbols`/`tokens`/`lisp`） | 不需要 System.Text.Json、不需要正则引擎、不需要 LSP 循环 |
| `knot-lsp.exe` | 语言服务器（LSP over stdin/stdout） | 把同一份 `Compiler/` 源码编进另一个 exe |

以前是 `knot lsp` 一个程序干两件事，现在 `knot lsp` 会提示"语言服务器是 `knot-lsp.exe`"。
分开的直接好处是**裁剪**：NativeAOT 只能裁掉"从入口点不可达"的代码，而 CLI 一旦不链接 LSP，
System.Text.Json、System.Text.RegularExpressions、线程和整套 JSON-RPC 就都不进 CLI 的二进制了
（1.90 MB 而不是 2.90 MB）。

**编辑器只认 `knot-lsp.exe`**（`knot.exe` 是编译器，里面没有语言服务器）。选择规则（VS Code
客户端和 `tests/test-lsp.ps1` 一致）：**三个候选里挑最新的那个**——Release 原生发布 / Release
构建 / Debug 构建，同样新时原生优先（快一个数量级）。**按时间挑而不是按固定优先级**：一个比最近
一次 `dotnet build` 还旧的发布版，等于拿上个版本的服务器来诊断，报的错编译器早就没有了。
`knot.path` 可以覆盖这个选择。

改完编译器用一条命令刷新这两个产物（会先停掉正在跑的 `knot-lsp.exe`，它锁着 exe）：

```powershell
pwsh publish.ps1            # 两个都发；-LspOnly 只发语言服务器
```

### Release 比 Debug 快多少

`.\tests\bench-release-vs-debug.ps1`（本机实测，数字含 PowerShell 起进程约 28 ms 的底噪）：

| 工作负载 | Debug（框架依赖 + JIT） | Release（NativeAOT） | 快 |
|---|---|---|---|
| `knot version`（启动） | 68.8 ms | 37.5 ms | 1.8×（扣底噪后 ~4×） |
| `knot check traits.knot` | 221.8 ms | 38.3 ms | 5.8×（扣底噪后 ~19×） |
| `knot check generics.knot` | 211.4 ms | 35.5 ms | 6.0× |
| `knot check comptime_prelude.knot` | 187.2 ms | 33.2 ms | 5.6× |
| `knot run loops.knot`（含解释执行） | 180.1 ms | 35.9 ms | 5.0× |
| LSP：整个会话（spawn→exit） | 291.2 ms | 60.0 ms | 4.9× |
| LSP：服务器自报的首次编译（6 个文件） | 134.9 ms | **2 ms** | **67×** |

差别几乎全部来自**启动**：Debug 每次都要拉起 .NET 运行时并 JIT 编译整个编译器（这跟工作量无关，
是固定成本），所以文件越小差距越大——编辑器里"打开文件到出波浪线"那一跳就是 135 ms → 2 ms。
体积代价：`knot.exe` 478 KB → 1.94 MB，`knot-lsp.exe` 520 KB → 2.63 MB（都是单文件、免运行时）。

### 原生构建（NativeAOT）

`Directory.Build.props` 里 `<PublishAot>true</PublishAot>` 是常开的：`dotnet build` 仍产出普通的
框架依赖版本（上面的 `bin\...` 路径，测试脚本和 VS Code 扩展用的就是它），`dotnet publish` 产出
不依赖 .NET 运行时的原生 exe。加 `-p:KnotNative=true` 再打开一整套"按体积优化"的开关
（关调试器支持、BCL 资源字符串、堆栈元数据、`OptimizationPreference=Size` 等）。

| 构建 | 体积 | 依赖 | `knot version` | `knot check traits.knot` |
|---|---|---|---|---|
| `dotnet build`（Debug，框架依赖） | 529 KB / 5 个文件 | 需要 .NET 10 运行时 | 76 ms | 226 ms |
| `knot.exe` 原生 + `KnotNative` | **2.41 MB** / 1 个文件 | 无 | **44 ms** | **42 ms** |
| `knot-lsp.exe` 原生 + `KnotNative` | **2.61 MB** / 1 个文件 | 无 | — | 首次编译 **1 ms** |
| 参照：hello world 的 NativeAOT exe | 0.75 MB | 无 | — | — |

两边的数字都含 PowerShell 起进程约 31 ms 的底噪，所以真实开销是"启动 ~45 ms → ~12 ms"、
"编译 ~195 ms → ~11 ms"；语言服务器日志里的首次编译更直观：**109 ms → 1 ms**（JIT 预热没了）。

### 那两个可执行文件里到底装了什么

`.\tests\size-report.ps1` 解析 ILC 的 `--map` 输出（`obj\...\native\*.map.xml`，每个节点带长度），
按来源汇总——这是唯一能诚实回答"这 1.9 MB 是什么"的办法（`--mstat` 是二进制 blob，符号名混在
里面，没法按节点拆）。下表是拆出 LSP、去掉 Regex 那一版量的（1.90 MB / 2.57 MB）；之后加的
trait 动态分派、函数值和闭包把 `knot.exe` 推到 2.41 MB，比例没变：

| | `knot.exe` 1.90 MB | `knot-lsp.exe` 2.57 MB |
|---|---|---|
| 我们自己的编译器代码 | 400 KB | 426 KB |
| System.Private.CoreLib | 499 KB | 787 KB |
| 运行期数据/互操作（`__dehydrated_data`、冻结对象、元数据、分派表） | 595 KB | 913 KB |
| 其它（EEType、静态区、字符串等） | 361 KB | 547 KB |
| System.Text.Json | — | 84 KB（含连带依赖约 470 KB） |
| System.Text.RegularExpressions | — | 删掉之前 132 KB + 20 KB 冻结表 |

结论很直白：**真正的编译器只占 20%**，其余是运行时底座（0.75 MB 起步）+ 任何库的连带依赖。
所以"还能更小吗"的答案是：能动的只有两处——

1. **把 CLI 和 LSP 分开**（已做，-1.0 MB）。
2. **去掉最后一个 `Regex` 用法**（已做，LSP -267 KB）：CompletionProvider 里原本用
   `Regex.Match("^\\s*import\\s+(?:alias\\s+)?\"([^\"]*)$")` 判断光标是否在 import 路径里，
   手写 20 行扫描就顶掉了整个正则引擎。`System.Text.Json` 保留（用户决定）：它在 LSP 里 84 KB 本体
   + 连带约 470 KB，改成手写 JSON 能省这么多，但那是 7 个文件、几百处 JSON 构造的重写。
3. 再往下就只能动 `our compiler code` 那 400 KB 了（Checker 最大，`CollectFunctions` 12 KB、
   `CheckStmt` 11 KB 是单个最大的方法）——也就是砍功能，不值得。

两个只有 AOT 才会暴露的坑（都已经修好，留在 `Compiler/Lsp/*.cs` 里当注释）：

- **`JsonArray.Add<T>(T)` 是反射重载**。参数静态类型只要是 `JsonObject` / `string` / `int`
  这种"JsonNode 的派生类型或基元类型"，重载决议就会选到泛型版，它内部走 `JsonSerializer` 要
  `JsonTypeInfo` 元数据——AOT 把这套元数据裁掉了，运行时直接 `NotSupportedException`
  （`initialize` 和 `semanticTokens` 全挂）。修法是让每个 `Add(...)` 的实参静态类型就是
  `JsonNode`（`Item()` 之类改成返回 `JsonNode`，基元值加 `(JsonNode)` 转换）。
  **`<PublishAot>true</PublishAot>` 常开正是为了让这个分析器在普通 `dotnet build` 里就跑**：
  把 `Item()` 的返回类型改回 `JsonObject`，`dotnet build` 立刻报 IL2026/IL3050——这类 bug 不再
  只能等到发布后才发现。
- **`UseSystemResourceKeys=true` 的代价**是 BCL 异常消息变成资源 key（不再是英文原句），
  `ex.ToString()` 也没有栈帧。调编译器自身时把 `-p:KnotNative=true` 去掉就行。

CLI：

```
knot run    <files...> [options]      编译并运行（需要 func main()）
knot check  <files...> [options]      只编译
knot ast    <files...>                打印 comptime 展开后的 AST
knot parse-ast <files...>             打印刚解析出来的 AST（什么都没展开）
knot types  <files...>                打印 AST + 每个表达式的解析类型
knot symbols <files...>               打印符号表 + 所有名字出现（编辑器视图）
knot tokens <file>                    打印 token 流
knot lisp   <expr> [--program <files...>]   直接跑一段 lisp（可加载程序的编译期反射）
knot build  <files...> [-o out] [--cc g++] [--c-out file.cpp] [--keep-c dir] [--gc]
                                      编译成 C++，再交给 g++ 编出**原生 exe**（不需要 knot.exe/.NET）
                                      --gc：打开运行时自带的收集器回收内存（-DKNOT_GC）
knot version | help

语言服务器是另一个程序 knot-lsp：没有参数就直接在 stdin/stdout 上说 LSP
```

选项：
  --dump-ast / --dump-parse-ast / --dump-types / --dump-symbols / --dump-tokens
  --trace-comptime         显示 comptime 里 (print ...) 的输出
  --allow-file-read        允许 comptime 代码调用 (read-file "path")（默认禁用）
  --dump-packages          打印模块、包列表与加载顺序（依赖在前）
  --max-comptime-steps N   编译期步数预算（默认 2000000）
  --max-steps N            运行期步数预算（默认 50000000）

C 后端（knot build）专属：
  --gc                     打开运行时自带的收集器（-DKNOT_GC），运行期回收垃圾
```

示例：

```powershell
knot lisp "(string-append \"a\" (number->string (* 3 4)))"   # "a12"
knot lisp --program examples\comptime.knot "(fields \"Config\")" # ("name" "level")
knot types examples\config.knot      # 可以看到被删除的分支已经不在 AST 里
```

### C++ 后端：`knot build` → 原生 exe

`knot build app.knot -o app.exe` 把程序编译成 C++（一个 `.cpp` + 一个固定的 `knot_rt.hpp`），
交给 `g++ -O2 -std=c++20 -fwrapv` 编成原生可执行文件。**产物不需要 knot.exe、不需要 .NET**——这是这个
后端存在的理由：前面那些 NativeAOT 优化解决的是"编译器自己的分发"，这个解决的是"Knot 程序的分发"。

```powershell
knot build examples\hello.knot -o hello.exe        # 找 PATH 上的 g++（--cc 可指定）
knot build app.knot -o app.exe --c-out gen\app.cpp # 生成到指定路径（knot_rt.hpp 放它旁边）
knot build app.knot -o app.exe --keep-c out        # 整个放到目录里，文件名自动
```

默认生成到临时目录、编完就删，`--c-out` / `--keep-c` / `--cc` 三个开关和以前一样。

**它只做后端**：词法、语法、comptime、类型检查、单态化一行没改，所以语言特性和解释器完全一致
（`comptime` 和 lisp 是编译期的，压根不进生成的代码）。

`knot_rt.hpp` 是仓库里的**真文件**（`Compiler/Backend/knot_rt.hpp`，可读可 diff 可高亮），构建时用
`EmbeddedResource` 嵌进 knot.exe——这样 `knot build` 在什么都没装的机器上也能把它写到生成文件旁边。

#### 生成出来的代码长什么样

目标是"看起来像人写的 C++"，所以**标量运算就是运算符**、字符串就是值、容器和对象就是指针：

```cpp
static KnString knf_describe(KnC_Point* p) {
    if (p == nullptr) return kn_lit_1;                      // "nil point"
    kn_need(p, "cannot read property 'x' of a nil Point", {"hello.knot", 21, 28});
    kn_int64 t0 = p->x;
    KnString t1 = kn_str_of(t0);
    return ((((kn_lit_2 + t1) + kn_lit_3) + t3) + kn_lit_4);  // "point(" + x + ", " + y + ")"
}
```

- `a + b` / `a - b` / `a * b` / `a / b` / `a % b`、`a == b`、`a < b` 都是**直接的 C++ 运算符**，
  不是 `kn_add(a, b)` 这种调用。整数除法和取模唯一的例外是除零检查——它前面多一条语句
  （`if (b == 0) kn_fail({"f.knot", 12, 5}, "integer division by zero");`），表达式本身仍是 `a / b`。
- 整数按 Knot 的语义**回绕**：靠 `-fwrapv`（否则 C++ 认为有符号溢出是 UB，编译器可以把它优化掉）。
- 字符串是**值类型** `KnString`（两个机器字：`data` + `len`），复制它复制的是这对词，所以
  `a + b`、`a == b`、`a < b` 都是运算符；字面量是 `static constexpr KnString kn_lit_1("...", 9)`，
  直接指向编译器已经在的那串字节，一次分配都没有。
- 元组是聚合体 → `KnTuple2_i64_str{1, s}`；`a, b := f()` 编译成 **structured binding**
  （`auto [a, b] = knf_divmod(17, 5);`）；元组比较是生成的一行 `operator==`，逐元素。
- 迭代器的 `(T, bool)`、`Nullable[T]`（`KnOpt<T>`）都有 `operator==`，所以 `if (x == y)` 是一行。
- 位置信息用一个 `{"file", line, column}` 的 `KnPos` 传，空指针检查写成
  `kn_need(p, "…", pos)`。
- **容器的空值语义**（`len(nil)` 是 0、`has(nil,k)` 是 false、`xs[i]` 在 nil 上是运行时错误）
  不能放进成员函数——通过空指针调成员是 UB，编译器还会把检查直接删掉——所以它们是运行时提供的
  自由函数（`KnLen` / `KnAt` / `KnSet` / `KnGet` / `KnHas` / `KnKeys` / `KnPush`），类自己保留
  不带检查的那些（`Len` / `At` / `operator[]`）。

#### 为什么是 C++，不是 C99；为什么到 C++20

三件事 C 做不了，或者做起来会出错：

1. **panic 与 defer**：`panic` 要穿过整条调用栈、`defer` 要在展开时按后进先出跑。C 只有
   `longjmp`——它跳过局部变量清理，在 `-O2` 下不可靠。C++ 的 `throw` 加上"每个函数一个
   `KnDeferScope`"，析构函数是唯一"正常返回和异常展开都会到达"的地方，正好就是 Go 的语义。
2. **trait 动态分派**：trait 变成抽象基类，调用就是一次虚调用，`x is T` 就是一次 `dynamic_cast`。
   C 里这些得自己造 vtable、描述符和名字表。
3. **容器**：`std::vector` 顶掉了手写动态数组——但它有个必须写对的地方，见下面第 1 条。

**C++20 是被用得上的，不是图新**：`operator<=>` 让 `KnString` 一次写全六种比较、`= default`
让生成的元组/函数值 struct 一行就有 `==`，structured binding 让多返回值直接解构。真正会带来
更多好处的是 `std::format`，但它 GCC 13 才有（本机 11.5），这里用不上。

代价：产物依赖 libstdc++（MinGW 下多一两百 KB），`-fno-rtti`/`-fno-exceptions` 都不能开。

#### 类型怎么落下去：没有 tag union

检查器已经给了每个表达式一个类型，所以**没有任何值需要装箱**，运行时里没有 tag union：

| Knot | 生成代码 | 说明 |
|---|---|---|
| `int64` `float64` `bool` | `kn_int64` `kn_float64` `kn_bool` | 就是 `int64_t` / `double` / `bool` 的名字，运算直接是 C++ 运算符 |
| `string` | `KnString` | **值类型**（`data` + `len` 两个机器字）：不可变原生 UTF-8，字节放在一块「不含指针」的块里（收集器不扫它）；没有 hash 缓存 |
| `List[T]` | `KnList<T>*` | `std::vector<T, KnAllocator<T>>`，**元素不装箱**：`List[int64]` 就是 `vector<kn_int64>` |
| `Map[K,V]` | `KnMap<K,V>*` | 扁平 `vector<KnEntry<K,V>>` + 线性查找；键只有 `int64`/`bool`/`string`，所以 `KnKey<K>` 三个特化就是全部，不需要 variant 键 |
| `class C` | `struct KnC_C` | 字段即数据成员、方法即成员函数、`static func` 即 static 成员函数 |
| `Tuple[A,B]` | `KnTuple2_A_B` | 值类型 struct，逐字段打印、逐字段比较 |
| `Nullable[T]` | `KnOpt<T>` | `{kn_bool has; T value{}}` 聚合体，`has` 就是全部标签 |
| `trait T` | `KnT_T` 抽象基类 | 虚方法；`KnObj` 是虚基类，所以 trait 指针本身就是对象指针 |
| `func(P...) R` | `KnFn1_P_R` | `{thunk, env, name}`；**不捕获任何东西时 `env == nullptr`** |

`class C : virtual KnObj, <它实现的 trait...>`（`KnC_` / `KnT_` 这两个前缀让程序声明的类型和运行时、生成器的名字永不相撞：那些是 `Kn` 后跟大写字母，从不下划线），而 `KnObj` 只要求一个 `kn_print`——这就是
"一个静态类型是 trait 的值也能打印成它真正的那个类"的全部机制。`x == y`、`println(x)` 因此在
trait 值上不需要任何额外分支。

#### 三个必须写对的细节

1. **容器的 buffer 必须走 `KnAllocator<T>`**（在收集器堆上），不能用默认 allocator：默认
   allocator 的 buffer 在 `malloc` 堆上，收集器看不见它 → 装在里面的对象会被回收，容器还指着它。
   这是"保守 GC + STL"唯一的致命错误，`deallocate` 在 GC 下是空实现（不跑析构、不真 free）。
2. **字符串的零值是 `""` 而不是空指针**：`KnString` 默认构造就是空串，所以类的字符串字段不用任何初始化器，`Holder{}.s == ""` 自然成立。
3. **每次方法调用 / 属性读写前插一次空指针检查**（`kn_need`）：虚调用经过空指针是 UB，而
   Knot 要求它是一条运行时错误、消息还得逐字节对得上
   （`nil pointer dereference: cannot call method 'show' on a nil Show`）。

#### panic、defer、运行时错误

- `panic(x)` → `throw KnPanic{...}`，退出码 **2**；运行时错误（越界、nil 解引用、除零）→
  `throw KnRuntimeError{...}`，退出码 **1**。两者都是异常，所以都会展开栈、都会跑沿途的 defer。
- 每个函数第一行是 `KnDeferScope kn_df;`，函数体包在 `try { ... } catch (...) { throw; }` 里；
  `defer call(...)` 编成 `kn_defer(kn_df, [=]{ ... })`——**参数在 defer 处求值**（lambda 捕获的
  是已经算好的临时变量），调用本身在析构函数里跑。旧实现那个 1024 条上限的全局 defer 栈没了：
  现在 defer 列表跟着帧走，递归多深都行。
- 异常对象里的消息是 `malloc` 出来的：抛出的对象活在 C++ 运行时自己的堆上、收集器不扫它，
  所以它**绝不能指向被收集的对象**。
- **没有 `#line`，也没有堆栈跟踪**：文件/行/列作为参数传给 `kn_panic` / `kn_fail`（`--debug` 下
  有用），两个调试钩子（`#line` 指令、`--debug` 的影子调用栈）都留在 `CppEmitter` 里、由
  `--debug` 开关控制，**暂不生成**。所以 `tests/test-panic.ps1` 现在是 7/11：panic 消息、退出码、
  "release 不打堆栈"都过，四条堆栈断言等这两个钩子打开。

#### 闭包：cell + env

按引用捕获要造出来：被捕获的变量不再是栈上的局部变量，而是堆上的 `KnCell<T>`，外层函数和闭包
指着同一个 cell，两边都通过它读写。

```cpp
KnCell<kn_int64>* n = kn_cell<kn_int64>(0LL);      // n 被捕获 → 改成一个 cell
KnEnv_1* t0 = kn_new<KnEnv_1>(); t0->c0 = n;       // env 里只装 cell 指针
KnFn0_R_i64 t1 = {}; t1.thunk = &knf_closure_10; t1.env = t0; t1.name = "closure@10";
```

- 捕获分析是**发射前的一次扫描**（`FreeNames` / `CapturedNames`）：每个字面量的自由变量里，在外层
  作用域能查到的那些就是要捕获的；它们在外层因此都变成 cell。字面量**不捕获任何东西时一个 env
  都不分配**，非捕获字面量和具名函数一样是直译出来的 C 函数。
- 字面量编成 `static R knf_closure_N(void* __env, 参数...)`，函数头把 `__env` 拆成一个个 cell
  再绑名字；具名函数没有这个参数。
- **循环变量每轮一个新 cell**（Go 1.22）：`for i := 0; …` 的变量被捕获时，在 post 语句**之前**
  换 cell（`i = kn_cell<kn_int64>(i->value);`），于是上一轮的闭包留在旧 cell 上、循环本身继续数。
  `for ... range` 的键/值本来就在循环体里声明，天生每轮一份。
- 函数值相等是"同一个 thunk + 同一个 env"，所以同一作用域里两次求值同一个字面量相等、
  两个不同字面量不等——和解释器逐条对齐。

#### 垃圾回收（`--gc`）

收集器是运行时自己的，就在 `knot_rt.hpp` 里：**单线程、精确的 mark-sweep**。`--gc` 现在只加一个
`-DKNOT_GC`，不再链接 bdwgc（`--gc-include` / `--gc-lib` 随库一起删了）。不加 `--gc` 时分配器
只是从不收集，语义一模一样——帧和描述符永远生成。

**根只有三处**，所以收集器不用猜：

- **栈**：所有帧的根放在一个数组里（`GcRoots`，0..游标 是活的）。函数进门时 `GcFrame` 向前挪一段
  槽位、出门时 RAII 回退；槽里存的是**变量的地址**（`GcRef{ base, desc }`），下标由生成器静态给出，
  所以循环体是重写同一格而不是每次 push。地址就是根，赋值不需要任何指令，也永远不会漏。
- **全局**：生成的 `kn_global_roots[]`，`main` 里 `kn_gc_register_globals(...)` 注册一次。
- **堆**：每个对象带一个描述符，说清哪些字是指针。

没有根的函数一行帧都不发；结构里没有指针的量（`(int64, bool)`、`Nullable[int64]`）在登记处被
`if constexpr (KnTrace<T>::has_ptrs)` 直接折掉。

**描述符**由 `KnTrace<T>` 给出，见下一节。

##### `KnTrace<T>`：一个类型的指针布局说明书

它就是「这个类型里哪几个字是指针」这件事，一个模板回答四个问题：

```cpp
template <class T> struct KnTrace {          // 主模板 = 没有指针（兜住全部标量）
    static constexpr kn_bool has_ptrs = false;                  // 里面有没有指针字
    static constexpr int nslots = 0;                            // 有几个
    static void collect(uint16_t* out, int& n, uint16_t base);  // 把它们相对 base 的偏移写出来
    static const GcDesc* desc();                                // 「一个 T」的描述符（算一次，之后 O(1)）
    static const GcDesc* array_desc();                          // 「T 的数组」的描述符（KnVec 的 buffer 用）
};
```

`collect` 是**递归**的：每一层只把「自己这层的偏移」交给字段自己的 `KnTrace`，偏移由 C++ 编译器
算（`offsetof`），生成器从不自己算布局（对齐、vtable 指针、字段重排都是编译器的事）：

```cpp
/* how the collector reads a KnLog */
template <> struct KnTrace<KnLog> : KnTraceObject<KnLog> {
    using Self = KnLog;
    static constexpr int nslots = KnTrace<KnString>::nslots;       // 1
    static constexpr kn_bool has_ptrs = nslots > 0;
    static void collect(uint16_t* out, int& n, uint16_t base) {
        KnTrace<KnString>::collect(out, n, (uint16_t)(base + offsetof(Self, name)));
    }
};
```

`KnTrace<KnString>` 的 `collect` 只登记**偏移 16 的 `block`**，不登记 `data`（`data` 可能是字面量
的静态区地址，也可能是子串视图的中间位置）。所以 `KnTrace<KnLog>` 根本不需要知道 `KnString` 里面
长什么样：`offsetof` 一层层加起来，最后落到 `slots[]` 里的就是「相对对象头」的绝对偏移，`nslots`
自然也等于各字段 `nslots` 之和。

**`desc()` 是从 `collect` 变出来的**，在运行时基类里，一次算好、缓存住：

```cpp
template <class T> struct KnTraceObject {
    static const GcDesc* desc() {
        static uint16_t slots[KnTrace<T>::nslots > 0 ? KnTrace<T>::nslots : 1];
        static const GcDesc d = [] {
            int n = 0;
            KnTrace<T>::collect(slots, n, 0);        // 第一次用到时跑一遍，把偏移填进 slots
            return GcDesc{ GcKind::Fixed, 0, (uint16_t)n, nullptr, slots };
        }();
        return &d;
    }
};
```

于是标记一个对象就是三步：指针 → `payload`（`kn_payload_of` 校验它是不是块起点，并顺便给出块头）
→ 块头里的 `desc` 和 `size` → 照着 `slots[]` 读指针字。**生成器只需要发 `collect`（外加
`nslots`/`has_ptrs`），描述符的结构、缓存、数组版全由运行时包了。**

注意到 `kn_payload_of` 那一步并不因为「布局精确」就可以省：精确说的是**哪些字该被当指针看**，
不保证这个指针字里的**值**就是我们堆里的块起点——它可能是 `nullptr`（字面量字符串的 `block`）、
静态区地址、或者上一帧留下的残渣。校验层把那些一律丢掉，只有真的块起点才继续。

谁写哪一份：

| 类型 | 谁写 `KnTrace` | 例子 |
|---|---|---|
| 标量 `int64/float64/bool/KnPos` | 主模板（`nslots = 0`），什么都不用做 | `KnTrace<kn_int64>` |
| 任意指针 `T*` | 运行时一个偏特化：1 个字、偏移 0 | `KnTrace<KnNode*>`、`KnTrace<KnList<int64>*>` |
| `KnString` | 运行时：1 个字，`offsetof(KnString, block)` | |
| `KnList<T>` / `KnMap<K,V>` | 运行时：1 个字 = 那个 `KnVec` 的 `data` | |
| `KnCell<T>` / `KnOpt<T>` | 运行时：委托给 `KnTrace<T>`（`+ offsetof(..., value)`） | |
| `KnEntry<K,V>`（Map 的键值对） | 运行时：key、value 各委托一次 | |
| `KnDeferEntry` / `KnDeferScope` | 运行时：`env` / `pending.data` | |
| **程序里的 class** | **生成器** `EmitTrace(name, cls.Fields)` | `KnTrace<KnLog>` |
| **元组** | **生成器** `EmitTupleShape` → `EmitTrace` | `KnTrace<KnTuple2_i64_bool>`（`nslots = 0`） |
| **闭包环境** | **生成器** `EmitEnvStruct` → `EmitTrace` | `KnTrace<KnEnv_N>`（每个 `KnCell<T>*` 一槽） |
| **defer 环境** | **生成器** 同一条 `EmitTrace` | `KnTrace<KnEnvDef_N>` |
| **函数值** | **生成器** | `KnTrace<KnFn1_i64_R_bool>`：**只有 `env` 一槽**；`thunk`（代码地址）和 `name`（静态串）都不登记 |

生成器只有一个入口 `EmitTrace(name, fields)`，它对每个字段发一行「这一层交给字段自己的
`KnTrace`」。生成的 trace 必须排在它引用的 trace **之后**（元组里套元组就会遇到），`FlushTraces()`
为此做了一遍拓扑排序。`has_ptrs` 就是 `nslots > 0`，它有两个用处：登记根时
`if constexpr (KnTrace<T>::has_ptrs)` 编译期折掉（`(int64, bool)` 这种长度 0 的不必登记），以及
`KnTrace<KnOpt<T>>` 之类把「有没有指针」从内层透传上来。

**安全点只有一个**：分配的顶部（先收集，再分配）。所以「调用把值返回、调用者马上把它 root 住」
之间不存在能被收集的缝隙；反过来，只活在 C++ 寄存器里的中间值也不行——`(a+b)+c` 的左边、
`f(g())` 的实参这类，发射器会先用 `Rooted()` 把它落进一个被 root 的局部变量。

**堆**是 64 KB 的 chunk + bump 指针 + 一张「块起点」位图；清扫把活对象数出来，一个都不剩的 chunk
整块还给系统。下一次收集的阈值是 `max(4 MB, 活着的字节数 / 2)`。

**`defer` 不是 C++ lambda**：参数被捕获进一个生成的 struct（自带 `KnTrace`，所以是精确描述的），
defer 调用时由生成的 thunk 读回。lambda 的布局是 C++ 编译器的事，生成器既没有名字也拿不到
`offsetof`——那曾让 defer 的环境成为整个「精确 GC」里唯一的例外。

三个开关，都只看环境变量：

| 变量 | 作用 |
|---|---|
| `KNOT_GC_STATS=1` | 退出时在 stderr 打一行：存活对象数、存活字节、收集次数、归还字节 |
| `KNOT_GC_TRACE=1` | 每次收集打一行：根数、标记数、当时存活字节 |
| `KNOT_GC_STRESS=1` | **每次分配都收集**——漏根会立刻崩，而不是变成一个谜 |
| `KNOT_GC_DEBUG_MEMSET=1` | 每次进函数把新帧的槽清零（默认关）。槽是变量地址，帧退出只回退游标、不清内容，所以「这一帧没写过的槽」会留着上一帧的残渣——校验层会把它当非对象丢掉，这个开关让那种情形根本不出现；`--link-arg -DKNOT_GC_DEBUG_MEMSET` 也能在编译期打开。Stress 模式下 200 ms → 423 ms，平时测不出来 |

实测（`knot-tests --suite gc`，程序制造约 256 MB 垃圾、同时存活量只有几百字节）：

| | 峰值工作集 | 耗时 |
|---|---|---|
| 默认（不回收） | 264.8 MiB | 509 ms |
| `--gc` | **8.0 MiB** | **169 ms** |
| `--gc` + `KNOT_GC_STRESS=1` | 3.6 MiB | 199 ms |

三次输出完全一致。峰值 33× 小，而且**收集版更快**（bump 分配比 malloc 便宜）。阈值下限 4 MB 是
峰值那 8 MiB 的主要来源；想更省内存就调小它，代价是收集更频繁。
#### 验证

- `.\tools\knot-tests\bin\Release\net10.0\knot-tests.exe`：**294/294**（interp 174 + c 56 +
  stress 56 + gc 8，约 49 秒），逐个比 `.out`
- `--suite stress`：同一批 C 后端用例在 `--gc` + `KNOT_GC_STRESS=1` 下再跑一遍，**56/56**
  ——漏一个根就挂
- `--suite gc`：8/8（上表那些断言：输出一致、峰值 5× 以上、收集器自报、stress 收集次数远高于普通）
- `.\tests\test-extern.ps1`：11/11（`--link-arg shim.c` 那条：`.c` 用 `-x c` 编，否则 g++ 会把它
  当 C++ 编译、把 `extern "C"` 找的名字 mangling 掉）
- `.\tests\test-panic.ps1`：7/11（差的 4 条是上面说的堆栈跟踪钩子）
**速度**（fib(27)，热态）：解释器 5585 ms → 后端 exe **22 ms**（约 250×；直接运算符这一版是 22 ms，
和一版前的 23 ms 持平——那些 `kn_*` 都是内联的，省下的是调用括号不是时间）。

---

## 语言参考 v1

### 词法

- 源码 UTF-8（识别 BOM）。标识符遵循 Unicode 字母/数字规则。
- 实现了 Go 的**自动分号插入**：行尾是标识符、字面量、`return`/`break`/`continue`、`)`、`}`、`++`、`--` 时补分号。
  因此 `} else` 必须写在同一行（写成两行会给出明确报错）。
- 注释 `//`、`/* */`。
- 字面量：`123`、`0x1F`、`0b1010`、`0o17`、`1_000`、`1.5`、`1e9`、`"转义"`、`` `原始串` ``、**`'a'`（rune：一个 Unicode 码点，类型是 `int32`）**。
- **没有** `&`/`|`/`^`/`<<` 等位运算——遇到会直接报错说明不支持。
- `[` `]` 只有两种用途：类型参数（`List[int64]`）和下标（`xs[0]`）。同理 `]` 是自动分号的终止符。

### 类型

| 类型 | 零值 | 说明 |
|---|---|---|
| `int64` | `0` | 补码，溢出回绕；`/` 向零截断；除零是运行时错误 |
| `int32` | `0` | 32 位补码，**在 32 位上回绕**；和 `int64` 之间没有隐式转换。rune 字面量（`'中'`）就是它 |
| `float64` | `0.0` | IEEE-754；`+ - * /`，无 `%` |
| `bool` | `false` | `&& || !`，短路求值 |
| `string` | `""` | 不可变，`+` 拼接，`== != < <= > >=` 按字典序（ordinal） |
| `class` | `nil` | **引用语义**，变量只持有引用 |
| `List[T]` | `nil` | 内置泛型列表，**引用语义**（见下节） |
| `Map[K, V]` | `nil` | 内置泛型映射，**引用语义**；`K` 只能是 `int64` / `string` / `bool` |
| `Nullable[T]` | `nil` | 内置可空类型（C# `Nullable<T>` 对齐）：**一个 `T` 或 nil**；`T` 只能是值类型 |
| `Tuple[T1, T2, ...]` | — | 内置元组**值**（C# `ValueTuple` 对齐）：不可变、逐元素比较；元素名是装饰（见"多返回值与元组"） |
| `func(P...) R` | 引用 | **函数值**：具名自由函数（C1）或函数字面量/闭包（C2，按引用捕获）；零值是 nil（见"函数值""闭包"） |

- 没有隐式数值转换，`int64 + float64` 报错；转换必须显式：`int64(x)`、`float64(x)`（float→int 截断）。
- `string(x)` 只在 `x` 已是 string 时可用；要把任意标量变字符串用内建 `str(x)`。
- **untyped 常量**：字面量与 `comptime` 结果是"未定型"的，在使用点适配目标类型。

  ```go
  var f float64 = 1        // ok，1 在 float64 上下文里
  var i int64   = 1.5      // 报错: cannot use untyped float constant as int64
  x := 1                   // 默认 int64
  const N = 5              // 仍是 untyped，所以 case 的第一行把它用在 float64 也合法
  ```

### 声明与可见性

```go
public class Point {          // 成员逐行写：每个成员都是属性
    public x int64
    private cache bool
}

public func (p Point) Sum() int64 { ... }   // 方法：Go 风格接收者，接收者是引用
private func helper(a int64) {}             // 普通函数
public const Limit = comptime (* 8 8)
var counter int64                           // 顶层变量
```

- 可见性只有 `public` / `private` 两个关键字，**默认 private**。
- **private = 包级私有**：只能在同一个包里访问（一个包 = 一个目录，见"包与模块"一节）；
  `public` 跨包可用。这对顶层函数/类/变量/常量以及 class 的属性、方法都成立。
- 顶层声明**必须先用后声明**（按源码顺序初始化）；引用写在后面的全局会报错。
- 入口是 `func main()`，无参数、无返回值。
- 同一个包内名字唯一；跨包的重名靠包名区分（`shapes.Point` vs `geom.Point`）。

### 属性（property）

**Knot 没有字段**：类里的每个成员都是属性，`public x int64` 就是"自动属性"——编译器替它管一个
后台值，读写直接落到那个值上（C# 的自动属性语义，但后台值不是可命名的字段）。

```go
public class Counter {
    public value int64                  // 自动属性：{ get; set; }
    public step int64 { get; set; }     // 同上，写全了
    public id int64 { get; }            // 只读自动属性（字面量可以填它，之后不可写）

    public doubled int64 {              // 计算属性：没有后台值
        get { return this.value * 2 }
    }

    public scaled int64 {
        get { return this.value * 2 }   // get / set 都写就是可读可写
        set { this.value = value / 2 }  // 'value' 是 set 里被赋的新值
    }

    public reset int64 {
        set { this.value = value }      // 只有 set：只能写，读会报错
    }
}
```

- 访问器体里用 **`this`** 指接收者（普通方法里也能用它，等于那个具名接收者）；`set` 里的
  **`value`** 是被赋的新值。两者都是**上下文名字**，不是保留字——在方法/访问器之外用到会得到
  明确报错（`'this' is only available inside a method or a property accessor`）。
- `get;` 与函数体**不能混用**（`{ get; set { … } }` 报错）；`{ get; }`、`{ get; set; }` 单独用可以。
- 读没有 `get` 的属性报 `has no getter`；写没有 `set` 的属性报 `cannot assign to read-only property`。
- `p.sum += 1` / `p.sum++` 会先读再写（接收者表达式只求值一次，getter 和 setter 落在同一个对象上）。
- `p?.sum` 和字段时代的 `?.` 一样：可能为 nil 的值类型会被提升成 `Nullable[T]`。
- 类字面量：`Counter{value: 3, scaled: 10}` —— 自动属性直接填后台值，**计算属性调 setter**（所以要求
  有 `set`，只读计算属性写进字面量会报错）。类里有计算属性时不能用位置式初始化，必须写名字。
- 属性与方法**共用一个名字空间**（重名报错）。
- 反射：`(fields "Counter")` 返回的还是"这个类存了什么"——即**自动属性**的名字；计算属性不在里面。

### 索引器（indexer）

`g[i]` 对一个类意味着什么，由 `index` 声明决定（C# 的索引器，但用 `index` 关键字而不是 `this`）：

```go
public class Grid {
    private storage List[int64]

    public index(i int64) int64 {
        get { return this.storage[i] }
        set { this.storage[i] = value }      // 'value' 是被赋的新值，'this' 是对象
    }
}

public class Matrix {
    private flat List[int64]
    public width int64

    public index(row int64, col int64) int64 {      // 多个索引参数：m[row, col]
        get { return this.flat[row * this.width + col] }
        set { this.flat[row * this.width + col] = value }
    }
}
```

- **每个类最多一个索引器**（Knot 没有重载，两个索引器会让 `g[i]` 无从选择）；多维就写多个参数。
- 只有 `get` 就是只读（写报 `its indexer has no 'set'`），只有 `set` 就是只写（读报 `no 'get'`），两个都写可读可写。
- 索引参数按**位置**对应，各自 `Pin` 到声明的类型；数量不对报
  `class 'Grid' is indexed with 1 value(s) (int64), got 2`。
- `g[i] += 1` / `g[i]++` 也走索引器：容器和索引表达式只求值一次，先 get 再 set。
- 没有 `index` 声明的类不能下标：`class 'Bag' cannot be indexed: give it an 'index(i int64) int64' declaration`。
- 和计算属性同一套路：访问器合成隐藏方法 `index__get(i)` / `index__set(i, value)`，
  所以单态化、跨包可见性、`(methods …)` 都自动正确（隐藏方法不出现在大纲/补全/反射里）。

### 语句

```go
var x int64 = 1          // 可省类型或省初值
const K = 3              // 必须有值
y := 2                   // := 只支持单名字
x = 5                    // = += -= *= /=
x++                      // ++ --
if cond { } else if c2 { } else { }
for { }                          // 无限循环
for cond { }                     // while
for i := 0; i < n; i++ { }       // 三句形式
for i, v := range xs { }         // 遍历 List[T]（下标, 元素）或 Map[K,V]（键, 值），或迭代器（见下）
for i := range xs { }            // 只要下标 / 只要键
for _, v := range xs { }         // '_' 丢弃不要的那个
for range xs { }                 // 两个都丢弃（仍然会迭代 len 次）
return [expr]
break
continue
{ ... }                          // 块，引入作用域
```

语句级表达式只能是函数/方法调用（和 Go 一致）。

> ⚠️ `if` / `for` 的头部里，类字面量必须加括号：`if (Point{x:1}).x > 0 { ... }`（Go 的同款规则）。

### 闭包（C2：按引用捕获）

函数**字面量** `func(参数) 返回类型 { 体 }` 是个表达式，值类型就是它的签名。它**按引用**捕获
外层作用域里用到的变量：闭包和外层函数共享同一个变量。

```knot
func makeCounter() func() int64 {
    n := 0
    return func() int64 { n++; return n }      // 捕获 n（和外层共享）
}
c := makeCounter()
println(c())            // 1
println(c())            // 2
println(makeCounter()())  // 1 —— 另一个闭包，捕获的是另一份变量
```

`tests/cases/closures.knot` 覆盖的语义：

- 计数器（同一个字面量两次求值 → 两个独立捕获）、`var f func(int64) int64 = func(x int64) int64 { … }`
- 捕获**参数**（`scale(5)` 得到 `func(int64) int64`）、直接传给函数调用（`apply(func(x int64) int64 { … }, 9)`）
- **双向共享**：外层函数看到闭包对捕获变量的修改，闭包也看到外层的修改
- 嵌套闭包（内层字面量捕获外层函数的变量，中间隔着另一层字面量）
- 闭包放进 `List[func(...)]`、`== nil`、重新赋值、`<func closure@12>` 打印

**循环变量每轮迭代一份（Go 1.22 语义）**：`for i := 0; …` 和 `for k, v := range xs` 声明的变量，
每一轮迭代都是**新变量**，所以循环里造出来的闭包各自保留自己那一轮的值：

```knot
var fns List[func() int64] = List[func() int64]{}
for i := 0; i < 3; i++ { fns = append(fns, func() int64 { return i }) }
println(fns[0]())        // 0 —— Go 1.21 及之前这里和下面两个全是 3
```

- 只有**循环自己声明的**变量是每轮一份：循环外声明的变量还是共享的那一个。
- 循环体里用 `:=` 声明的变量本来就是每轮一份（循环体每次进来都是一个新作用域）。
- 迭代变量照样**按引用**捕获：`func() int64 { i += 5; return i }` 改的是那一轮自己的变量，
  循环计数不受影响（循环已经换到下一轮的变量上继续了）。
- 这条语义**只在有函数字面量的循环里生效**：`AstWalk.ContainsFuncLiteral` 判一次并缓存，
  没有字面量的热循环照旧共用一个作用域，所以没给循环加任何开销。

`tests/cases/loop_capture.knot` 钉住了这 8 种情况（含 `range` 的 List/Map、嵌套闭包、写回捕获变量、
以及"循环外的变量仍然共享"）。

**解释器为什么几乎免费**：`Env` 本来就是堆上的对象，闭包持有一个指向"写这个字面量时的
`Env`"的引用，调用时新开一个 `Env(captured)` 当父作用域——读写自然穿过引用链，所以捕获就是
共享，不需要额外的 cell 机制。

**C++ 后端**：做了同一件事，把**被捕获的变量本身搬到堆上**——一个 `KnCell<T>`，外层函数和闭包
都指着同一个 cell，读写都经过它，所以捕获仍然是按引用。细节见上面「C++ 后端：`knot build`」里的
「闭包：cell + env」。`tests/cases/closures.knot` 与 `tests/cases/loop_capture.knot` 钉住了它。
`tests/cases/loop_capture.knot` 现在两个后端都跑，输出逐字节相同。

### 函数值（C1 一等函数）

函数名用在**值的位置**时，类型就是它的签名；可以存进变量、当参数传、当返回值返回，再通过它调用：

```knot
func double(n int64) int64 { return n * 2 }

var f func(int64) int64 = double       // 类型就是签名
println(f(4))                          // 通过值调用
func apply(g func(int64) int64, x int64) int64 { return g(x) }
func pick(k int64) func(int64) int64 { if k == 0 { return double }; return square }
println(pick(0)(9))                    // 调用表达式的返回值也能直接调
var ops List[func(int64) int64] = List[func(int64) int64]{double, square}
```

语法的形状是 `func(参数类型...) 返回类型`（无返回值就是 `func(int64)`）。**这一档（C1）的范围**：

- ✅ 具名**自由函数**当值、通过值调用、`== nil`/`!= nil`、同一个函数比较相等、放进变量/参数/返回值/`List[T]`。
- ❌ 没有函数**字面量**、没有**捕获**（这两样是上一节的 C2）、没有**泛型函数当值**
  （`gen` 报 `generic function 'gen' has no single type in Knot v1`）、没有**方法当值**（`p.Sum`）。
- 函数类型可以嵌套：`func() func() int64` 既是类型也能当字面量的签名，函数值可以存进
  `List[func(...)]` 或 `Map[string, func(...)]`，再 `fns[i](x)`、`ops[name](x)` 直接调用
  （下标和泛型类型实参怎么区分，见「容器」一节的 `[` 消歧规则）。
- 零值是 `nil`，调用 nil 函数值 → 运行期 `nil function value` 报错（和调用 nil 方法一样的风格）。
- 打印是 `<func double>`（不含地址，golden 用例可移植）。

**两个后端怎么存的**：解释器的值就是 `KnKind.Function` + 那个 `FuncInfo`；C 后端给每个"被当值用"
的函数生成一个统一签名的 **thunk**（`{thunk, env, name}`：`env` 是捕获的 cell 指针数组，转发给强类型直调的
那个函数），函数值本身是 `KN_FUNCTION`（thunk 指针 + 名字 + 捕获的 cell）——所以**直接调用的强类型
快路径完全没动**，只有通过函数值的调用走 `kn_call_value`。哪些函数需要 thunk 是发射前扫一遍 AST
决定的（`CollectFunctionValues`），没被当值用的函数一行额外代码都不生成。

### 类型测试：`x is T`

```go
if s is Dog { println(s.n) }      // s 在分支里被收窄成 Dog，可以用它自己的属性/方法
if !(s is Cat) { } else { println(s.lives) }
println(x is int64)               // 任何类型都能测，结果为 bool
```

`is` 的优先级和比较运算符一样（比 `&&`/`||` 紧，比算术松），右边是**类型**不是表达式，
`x is 42` 会报 `expected a type after 'is'`。

**什么时候是编译期决定的**：Knot 没有继承，所以大多数情况检查器自己就知道答案，直接折成常量——

| 左侧静态类型 | 右侧 | 结果 |
|---|---|---|
| `int64`/`string`/`bool`/`float64`、`List[T]`、`Map[K,V]`、`Tuple`、`Nullable[T]` | 同类型 / 别的值类型 | 常量 true / false（按 `SameAs` 比，元素类型也要一样） |
| 类 `C` | 类 `D` | 常量 `C == D`（没有继承，类就是它的静态类型） |
| 类 `C` | trait `T` | 常量：查 `C` 有没有 impl `T` |
| **trait 类型** | 类 / 别的 trait | **运行期**：看值背后那个类的名字、和它实现了哪些 trait |
| `nil` 字面量 | 任何类型 | 常量 false |

所以 `is` 真正有用的那一半是 **trait 类型的值**——这也是它和 `T3 动态分派` 配套的地方：
`var s Show` 里装的可能是 Dog 或 Cat，只有值自己知道。运行期的判定是"对象所属的类"，
两个后端都一样：解释器看 `KnObject.Class`，C 后端看类描述符里的 `traits` 数组。

**收窄（narrowing）**：`if x is T { … }` 的 then 分支里 `x` 的类型变成 `T`（`if !(x is T)` 则是
else 分支），所以 `s.bark()` 这种 `T` 上的成员调用能通过检查——否则 `is` 只能测不能用。
收窄只发生在分支作用域内，而且是同一个符号（跳转/重命名不变）。

### class 语义

```go
class Node {
    public value int64
    public next Node
}

a := Node{value: 1}         // 命名式
b := Node{1, nil}           // 位置式（未给的属性取类型零值）
c := a                      // c 和 a 是同一个对象
c.value = 99                // a.value 也是 99
var d Node                  // 零值是 nil
if d == nil { }             // class 只能和同类或 nil 比较，==/!= 是"引用同一性"
println(d.value)            // 运行时错误: nil pointer dereference: cannot read field 'value' of a nil Node
```

方法接收者永远是引用（没有"值接收者 vs 指针接收者"这层复杂度）。

### 静态函数（构造函数 / 工厂）：`impl Class`

类的成员有三处可写：属性/索引器写在 `class` 体里，实例方法用顶层 `func (p Point) …`（或 `impl`
块），**静态函数**（没有接收者，用类名调用）写在 `impl Class { … }` 块里——Rust 的关联函数，
调用形式是 `Point.new(…)`：

```knot
class Point {
    public x int64
    public y int64
}

impl Point {
    public static func new(x int64, y int64) Point { return Point{x: x, y: y} }  // 构造函数
    public static func origin() Point { return new(0, 0) }        // 同一个类的静态函数可以省掉类名
    public static func unit() Point { return Point.new(1, 1) }    // 也可以写全

    public func Doubled() Point { return Point.new(this.x * 2, this.y * 2) }   // 实例方法也能写在这儿
}

p := Point.new(3, 4)             // 跨包：pkg.Point.new(3, 4)
```

- **`new` 不是关键字**，只是约定俗成的静态函数名：工厂函数可以是任何名字
  （`Point.origin()`、`Point.fromList(xs)`），原始的字面量 `Point{x: 3, y: 4}` 继续存在，
  是"不经过构造函数"的那条路。
- `static func` **没有接收者**：函数体里写 `this` 报
  `'this' is not available in the static function 'Point.bad': a static function has no receiver`。
- 静态函数是**普通函数**：可以当值用（`var make func(int64, int64) Point = Point.new`、
  放进 `List[func(…)]`），打印成 `<func Point.new>`，能看到 `this` 的反面——它没有接收者可传。
- 可见性照旧：`public static func` 才能跨包，类本身也要是 `public`；`Point.missing()`
  报 `class 'Point' has no static function 'missing'`。
- 泛型类暂时不能有 `impl` 块（单态化的是实例，静态函数挂在模板上，以后再说）。
- 编辑器里 `Point.` 会补全这个类的静态函数（`static new(int64, int64) : Point`）。

**两个后端**：静态函数在检查器里就登记成一个名为 `Point.new` 的普通函数，调用处记进
`PackageRefs[call]`（和跨包调用的机制同一个），所以解释器和 C 后端**都不需要新分支**——
C 后端给它的签名和自由函数一样（`int64_t` 返回值也不再装箱）。
`tests/cases/static_functions.knot` 钉住了上面这些用法。

### 扩展方法：`impl Trait[T] { … }`

`impl` 后面**不写 `for`**、只写一个泛型 trait 的名字，就是给那个 trait 的**每个实现**加方法：

```knot
impl Iterator[T] {
    // 第一个参数必须写 `this I`：I 是方法自己的类型参数，调用点把接收者的**具体静态类型**填进来
    public func Where[I](this I, pred func(T) bool) WhereIter[I, T] { … }
    public func Count[I](this I) int64 { … }
}

xs.AsIter().Where(func(v int64) bool { return v % 2 == 0 }).Count()   // 接收者是 ListIter[int64]
```

- **零成本**：`Iterator.Where[T, I](this I, pred func(T) bool)` 就是一个泛型函数，`I` 由接收者的
  静态类型单态化出来，所以整条链是嵌套的迭代器类 + 直接调用，**没有虚分派、没有中间列表**；
  两个后端都不需要新分支。
- **看得见的前提是接收者真的实现了那个 trait**：`ListIter[int64]` 实现了 `Iterator[T]`，所以
  `xs.AsIter().Where(…)` 找得到方法；没实现就是普通的 `class 'C' has no method 'Where'`。
- **参数形状是硬性的**：第一个参数必须是 `this I`、`I` 必须是方法自己的类型参数，否则报
  `extension method 'Bad' of 'Foo' must start with a 'this I' parameter naming the concrete receiver type`；
  `static func` 不行（写成包里的普通函数），同名的扩展方法写两遍也报错。
- **只能写在声明该 trait 的包里**（和孤儿规则同一个理由）：别的包写 `impl Iterator[T] { … }` 报
  `cannot add methods to trait 'Iterator' here: it is declared in …`。
- **trait 值也能调**（`var it Iterator[int64]` 上写 `it.Where(…)`），只是那一层退化成虚调用。
- 接收者实现了**多个**泛型 trait 时，扩展方法按**名字**在所有实现里找，不看 impl 的声明顺序；
  两个 trait 都声明了同一个名字就报
  `'Same' is an extension method of both 'Named' and 'Counter', and Both implements both`——
  这时把值写成其中一种 trait 类型的变量再调（`var n Named[int64] = b; n.Same()`）就是唯一的。
- 标准库的迭代器算子全部建在这一层上：见下面「`std/iter`」一节。

`tests/cases/trait_ext_multi` 钉住"一个类实现两个泛型 trait，两边的扩展方法都调得到"，
`tests/errors/trait_ext_ambiguous` 钉住同名的歧义，`tests/errors/err_trait_ext_receiver` 钉住 `this I`
的形状检查。

### 容器：`List[T]` 与 `Map[K, V]`

内置泛型容器，**引用语义**（和 class 一样只持有引用），零值是 `nil`，`==`/`!=` 只能和同类或 `nil` 比较：

```go
xs := List[int64]{1, 2, 3}                 // 字面量
ys := xs                                   // 同一个列表
xs = append(xs, 4)                         // 就地追加并返回它
ys[0] = 100                                // 通过 ys 也能看到
println(len(xs), xs[2])                    // len / 下标

m := Map[string, int64]{"a": 1, "b": 2}    // 字面量（键值对）
m["c"] = 3                                 // 写
println(m["a"], has(m, "zzz"))             // 读；缺键读成零值，has 判存在
delete(m, "b")
println(keys(m), values(m))                // keys 有序：int64 升序 / bool / string 按字节序
```

| 内建函数 | 说明 |
|---|---|
| `len(s \| xs \| m)` | 字符串字节数 / 列表长度 / 映射大小；`nil` 计数为 0 |
| `append(xs, v)` | 追加元素，**就地修改并返回同一个列表**；`xs` 为 `nil` 时新建一个返回 |
| `has(m, k)` | 键是否存在（`nil` 视为不存在） |
| `delete(m, k)` | 删除键（不存在也无所谓，`nil` 上是空操作） |
| `keys(m)` / `values(m)` | 返回 `List[K]` / `List[V]`，按上表顺序排列（确定性输出） |

语义细节：

- `xs[i]` 越界 → 运行时错误 `index out of range [i] with length n`，带源码位置。
- `m[k]` 缺键 → 返回 `V` 的零值（和 Go 一致）；`has(m, k)` 用来区分"没有"和"零值"。
- 对 `nil` 映射**读**是安全的（返回零值），**写**报错 `assignment to entry in a nil map`。
- 对 `nil` 列表按下标读/写会报 `index out of range`，`len`/`has`/`keys`/`delete` 都安全。
- 遍历用 `range`（也可以 `len` + 下标，或 `keys(m)` + 下标）：

  ```go
  for i, v := range xs { }      // List[T]：下标 int64 + 元素 T
  for k, v := range m { }       // Map[K,V]：键 K + 值 V，按键升序（确定性）
  for _, v := range xs { }      // 只要元素
  for i := range xs { }         // 只要下标 / 只要键
  for range xs { }              // 两个都丢弃
  ```

  - `range` 是关键字；`_` 表示丢弃那个变量；循环变量在循环作用域内。
  - **长度只取一次**（对齐 Go 的切片语义）：循环体里 `append` 不会让循环无限加长。
  - 空的 / `nil` 容器迭代 0 次；`break`/`continue` 照常。
  - 还能 range **数字**和**字符串**（见下面两小节），再就是**迭代器**（`func Next() (T, bool)`）。
  - ⚠️ 和 `if`/`for` 头部一样，range 的**主语里写复合字面量要加括号**：`for _, v := range (List[int64]{1, 2}) {`。

#### range 数字：`for i := range n`

`n` 是 `int64` 时，循环跑 `0..n-1`（Go 1.22 的 "range over int"）：

```knot
for i := range 4 { print(i) }        // 0123
for range 3 { }                       // 只是重复 3 次
for _, i := range 5 { total += i }    // '_' 只是"没有别的名字"，拿到的还是下标
```

- `n <= 0` 迭代 0 次；主语只求值一次；循环变量每轮一份（所以闭包各自留住自己的 `i`）。
- **两个名字不行**：`for i, v := range 5` 报 `cannot bind two names in a count loop` —— 计数只有一个值。

#### range 字符串：`for i, ch := range s`

按 **UTF-8 码点**迭代，不是按字节也不是按 UTF-16：

```knot
for i, ch := range "abc" { }              // 0:a 1:b 2:c
for i, ch := range "aé漢b" { }            // 0:a 1:é 3:漢 6:b   ← é 两字节，漢 三字节
for i := range "abc" { }                  // 只要下标：0 1 2
```

- **下标是字节偏移**（和 Go 一样），所以遇到多字节字符会跳号。
- **字符是一个字符串**（一个字素点那么长）：Knot 没有 rune/char 类型，所以 `ch` 就是 `string`，
  能拼接、能比较、能放进 `List[string]`。它指向原字符串的字节（不复制）。
- `len(s)` 也是**字节数**（`len("aé漢")` 是 6），和下标同一把尺子 —— 解释器和 C++ 后端都这样。
  （.NET 字符串数的是 UTF-16 码元，所以解释器在 `len` 上做了换算。）
- 非法字节按一个字素点走一步，所以畸形文本也一定终止。

- 容器可以嵌套、可以做参数/返回值/类属性：`List[List[int64]]`、`Map[string, List[Point]]`。
- **`[` 的消歧规则**：类型位置（属性/参数/返回/`var`/嵌套类型参数）里的 `Ident[...]` 一定是类型实参；
  表达式位置里的 `[` 默认是下标，只有「`Ident[...]` 后面紧跟 `{`」时才按容器字面量解析
  （即 `List[int64]{1}` 是字面量，`xs[0]{` 不会出现；`if`/`for` 头部里同样要求加括号）。
- **`fns[i](x)` 与 `First[int64](xs, 0)`**：两者写法一样（名字 + 方括号 + 参数表），**由检查器判定**——
  被调用的是**泛型函数**时方括号里就是类型实参，否则就是普通的下标表达式：

  ```knot
  fns[i](4)                    // 下标 + 调用：取出列表里的函数值再调用
  ops[name](7)                 // Map 也一样
  fns[index()](5)              // 下标本身是表达式
  lib.First[int64](xs, 0)      // 泛型函数：方括号是类型实参（跨包也一样）
  ```

  解析器只在**方括号里只能是类型**时才直接按类型实参读（含 `func`、`(`、`,`：
  `twice[(int64, string)](x)`、`First[func(int64) int64](f)`），其余一律先当/index 解析，
  再交给检查器按名字的类别改写成泛型调用。所以 `fns[i](x)` 能用，而
  `First[i](…)` 会明确报 `'i' is a variable, not a type: 'First' is a generic function, …`。
  `tests/cases/call_by_index.knot` 把这两种用法钉在一起。

### 迭代器与 `for range`（`Iterator[T]`）

`List[T]` 和 `Map[K, V]` 之外，**任何有 `func Next() (T, bool)` 的类型都能被 `range`**——
协议认的是方法的形状，不是方法挂在哪：

```knot
trait Iterator[T] {
    func Next() (T, bool)
}

class Countdown {
    public at int64
}

impl Iterator[int64] for Countdown {
    func Next() (int64, bool) {
        if this.at <= 0 { return 0, false }
        this.at = this.at - 1
        return this.at + 1, true
    }
}

c := Countdown{at: 3}
for v := range c { println(v) }        // 3 2 1
```

- `Next()` 每轮调一次，**返回 `(值, false)` 就结束**（那一次的 `值` 丢掉）。
- **迭代器只产出一个值**：`for v := range it` 里 `v` 就是它；`for _, v := range it` 一样
  （`_` 只是"第二个我不需要"）；`for range it` 什么也不绑定，但仍然跑到结束。
- **要绑定两个名字，元素得是 `Tuple[A, B]`**：`for k, v := range it` 时 `k`/`v` 就是那个元组的
  `Item1`/`Item2`（任一边写 `_` 表示丢掉那半）。元素不是元组时两变量形式报
  `cannot bind two names in an iterator loop`——不会凭空造一个假的下标出来。
- 迭代器可以是 **trait 值**（`var it Iterator[int64]`，`Next()` 是虚调用）也可以是**普通类**
  （有那个方法就行，不用实现 trait）。前者才能装进 `List[Iterator[int64]]`、当参数传，
  后者零成本、不需要类型系统参与。
- 循环变量和其他循环一样**每轮一份**（Go 1.22），所以循环里造的闭包各自留住自己那轮的值。
- 主体只求值一次；**nil 迭代器**是普通的 nil 解引用运行时错误（退出码 1），不是"静默不循环"。
- `List`/`Map` 的 range **没有**改成走这个协议：它们的下标/键语义、以及"长度只取一次"都保持不变。

**泛型 trait**（`trait Iterator[T]`）是模板：它本身不是类型，`Iterator[int64]` 才是，和泛型类
一个道理。`impl Iterator[int64] for Countdown` 里的方括号是 trait 的类型实参。

> 一个类**只能实现同一泛型 trait 的一个实例**：Knot 没有方法重载，一个类里 `Next` 只能有一个，
> 所以 `impl Iterator[int64] for Box` 和 `impl Iterator[string] for Box` 不能共存，检查器直接报
> `class 'Box' already implements 'Iterator[int64]'`。（Rust 用关联类型 `type Item` 把这件事
> 变成语法上不可能；C# 用显式接口实现把它们放进两个槽位。Knot v1 选的是禁止 + 说清楚。）

`tests/cases/iterators.knot` 钉住了上面每一条：trait 迭代器、普通类迭代器、元组解构、
`_, v` 与 `range it`、break/continue、闭包捕获循环变量、`List[Iterator[int64]]` 异构、
`is Iterator[int64]` / `is Iterator[string]`，以及手动调 `Next()`。泛型类实现泛型 trait
（`impl Iterator[T] for WrapIter[T]`）与 `T: Iterator[int64]` 约束见
`tests/cases/generic_trait_impl.knot`。

**迭代器算子不用自己写**：`std/iter` 用**扩展方法**（`impl Iterator[T] { … }`，见「扩展方法」一节）
给每个 `Iterator[T]` 的实现加上 `Where`/`Select`/`Take`/`Fold`…，`List[T]` 用 `AsIter()` 进入管线，
整条链单态化、没有中间列表。详见下面标准库的「`std/iter`」一节。

### 空值处理：`Nullable[T]`、`?.` 与 `??`

`Nullable[T]` 是**内置类型**（和 `List[T]` / `Map[K,V]` 并列），语义对齐 C# 的 `Nullable<T>`：
**一个 T 或 nil**。`T` 只能是值类型（`int64`/`float64`/`bool`/`string`）——
class / List / Map 本身就可以是 nil，所以 `Nullable[Point]` 是编译错误（和 C# 一致）。

```go
var limit Nullable[int64]          // 零值是 nil
var b Nullable[int64] = 7          // T 隐式转成 Nullable[T]
limit.HasValue                     // bool
limit.Value                        // int64；没有值时是运行时错误（同 C# 抛异常）
limit ?? 0                         // 等价于 C# 的 GetValueOrDefault(0)
p?.v                               // 类型就是 Nullable[int64]，可以存起来、传出去、返回
p?.v == 5                          // 提升相等：没有值时是 false，不是错误
p?.v ?? 0                          // 解包成 int64
```

| 表达式 | 语义 |
|---|---|
| `a?.b` / `a?.m(...)` | `a` 为 nil 时结果为 nil，**链上后续的 `.`/`?.`/调用全部跳过**（C# 短路语义）；`a` 必须是引用类型 |
| 结果类型 | 成员是**值类型** → 提升成 `Nullable[T]`；成员是**引用类型** → 原样（本来就能是 nil） |
| `a ?? b` | `a` 是 nil/没有值时取 `b`，否则取 `a`；**`b` 只在需要时才求值**；结果是**非空**类型 |
| `x == nil` / `x == 5` / `x == y` | 提升相等：`Nullable[T]` 可以和 `nil`、普通 `T`、另一个 `Nullable[T]` 比较；没有值时只有 `== nil` 为真 |
| `T` → `Nullable[T]` | 隐式（赋值、传参、返回、类字面量都可以） |
| `Nullable[T]` → `T` | **不隐式**：必须 `?? 默认值` 或 `.Value` |

- `if p?.v == 5 { }` 直接能写（对齐 C#）：`p` 为 nil 时 `p?.v` 没有值，`没有值 == 5` 是 `false`。
- `??` 优先级最低（比 `||` 还低）：`a ?? b + 1` = `a ?? (b + 1)`；所以要写 `(a?.x ?? 0) + 1`。
- `p?.v = 5` 这类**赋值**被拒绝（`cannot assign through '?.'`）：目标可能是 nil。
- `Nullable[T]` 可以当属性、参数、返回值、容器元素（`List[Nullable[int64]]` 里的 `nil` 元素合法）。
- 运行时表示：`Nullable[T]` 的值就是 `T` 的值或 nil，没有额外包装——和 `?.` 共用同一个表示。

#### 提升算术（C# lifted operators）

| 运算 | 规则 |
|---|---|
| `+ - * / %` | 有一边是 `Nullable[T]` 就按 `T` 算，**结果仍是 `Nullable[T]`**：nil 进 → nil 出 |
| `< <= > >=` | 按 `T` 比较，但**结果永远是 `bool`**，有一边没有值时是 `false`（C# 语义） |
| `== !=` | 提升相等（`== nil`、和一个普通 `T` 比、两个 `Nullable` 比） |
| 一元 `-` | `-Nullable[int64]` → `Nullable[int64]` |
| `!` / `&&` / `\|\|` | **不提升**：先 `?? false` 解包（和"必须显式处理 nil"一致） |

```go
p?.a + p?.b            // Nullable[int64]
p?.a + 10              // Nullable[int64]（普通值也能混进来）
q?.a + 10 ?? -1        // q 是 nil → -1（nil 传播到整个表达式）
p?.a < 10              // bool；q?.a < 10 是 false，不是 nil
var sum Nullable[int64] = p?.a + p?.b   // 提升结果可以存下来
```

提升是按**底层类型**做的，所以 `int64 + float64` 那条规矩不变：`p?.v + 1.5`（`v int64`）仍然报
`invalid operation: Nullable[int64] + untyped float`。

### 多返回值与元组（`Tuple`）

`Tuple[T1, T2, ...]` 是内置**值类型**（C# `ValueTuple` 对齐）：不可变、按元素比较、可以存进变量/容器/属性。
`(A, B)` 是 `Tuple[A, B]` 的类型语法糖。多返回值就是返回一个元组：

```go
func divmod(a int64, b int64) Tuple[int64, int64] {
    return a / b, a % b                                 // 'return a, b' 就是构造元组
}

func stats(xs List[int64]) (sum int64, count int64) {   // ← 具名元组
    ...
    return total, len(xs)
}

q, r := divmod(17, 5)              // 解构（:= 定义新变量）
q, r = divmod(23, 4)               // 解构（= 赋给已有变量）
_, rem := divmod(10, 3)            // '_' 丢弃不要的那个

t := stats(List[int64]{10, 20})
println(t.sum)                     // 具名元素
println(t.Item1)                   // 位置元素永远可用
```

**具名元组的设计（和 C# 完全一致）**：元素名只是**类型上的装饰**，不参与类型同一性。
`Tuple[sum int64, count int64]` 和 `Tuple[int64, int64]` 是同一个类型，可以互相赋值；
名字只决定你能不能写 `.sum`（位置写法 `Item1`/`Item2` 永远有效）。名字来自**声明处**的类型标注
（返回类型、变量/参数/属性类型、字面量自己的类型）。

| 写法 | 说明 |
|---|---|
| `Tuple[int64, string]` / `(int64, string)` | 匿名元组类型（两种写法等价） |
| `(sum int64, count int64)` / `Tuple[sum int64, count int64]` | 具名元组类型（同上，名字是装饰） |
| `Tuple[int64, string]{1, "a"}` | 位置字面量 |
| `Tuple[n int64, s string]{n: 1, s: "a"}` | 具名字面量（按名字填） |
| `t.Item2` / `t.sum` | 元素访问；具名时两种都行 |
| `a, b := f()` / `a, b = f()` | 解构；`_` 丢弃 |

约定与边界：

- **元素名不能以 `ItemN` 命名**（会和位置访问冲突）：`Tuple[Item1 int64, b string]` 报错。
- 元组是**值**：`Tuple[int64, string]{1, "a"} == Tuple[int64, string]{1, "a"}` → `true`（逐元素比较，
  元素是 class 时按引用同一性）。元组不能是 `nil`，所以 `t == nil` 报错、`?.` 也不能用在元组上。
- 元组**不能当 Map 键**（键只能是 `int64`/`string`/`bool`），也不能用 `<` 比较。
- 至少 2 个元素（`Tuple[int64]` 报错）；`return a, b` 的元组类型来自**声明的返回类型**。
- 还没有：无类型标注的元组字面量 `(1, 2)`（写 `Tuple[int64, int64]{1, 2}` 或 `return 1, 2`）、
  把元组展开成实参表（`g(f())`）、解构到属性（`a.x, a.y = f()`）。

### 内建函数

| 名称 | 说明 |
|---|---|
| `print(v...)` | 拼接输出，无分隔无换行 |
| `println(v...)` | 空格分隔 + 换行 |
| `len(s \| xs \| m)` | 见上节 |
| `append(xs, v)` `has(m, k)` `delete(m, k)` `keys(m)` `values(m)` | 见上节 |
| `str(v)` | 任意值 → `string` |
| `int64(x)` `float64(x)` `string(x)` `bool(x)` | 类型转换 |
| `panic(v)` | 终止程序并报出 `file:line: panic: <v>`，**退出码 2**（见下） |

### extern func（FFI：调 C）

`extern func` 声明一个**由 C 提供**的函数：没有函数体，只有签名和（可选的）C 符号名。

```knot
extern func sqrt(x float64) float64                  // C 符号名就是 sqrt，签名也对得上 libm
extern func pow(base float64, exp float64) float64
extern func kn_abs64(x int64) int64 as "kn_abs64"    // as "..." 指定 C 符号名
```

**跨界类型只有五种**，其余的在声明处就报错：

| Knot | C | 方向细节 |
|---|---|---|
| `int64` | `int64_t` | 直接传 |
| `float64` | `double` | 直接传 |
| `bool` | `int` | 1/0；回来时 0 是 `false` |
| `string` | `const char*` | 传进去是 Knot 字符串的缓冲区（调用期间有效，`--gc` 也扫得到）；回来后**立刻拷贝**，`NULL` 读作 `""` |
| 无返回值 | `void` | 直接调 |

**链接**：`--link <lib>`（→ `-l<lib>`，可重复）加库，`--link-arg <arg>`（可重复）把参数原样交给 C
编译器（你自己的 shim `.c`、`-I`、`-L` 都走这个）：

```powershell
knot build app.knot -o app.exe --link-arg shim.c --link m
```

**一个必须知道的现实**：跨界类型是固定的，所以 extern 必须和 C 侧**签名完全一致**。libm 里
`double sqrt(double)` 这类正好对得上；但 `int abs(int)`、`size_t strlen(const char*)` 对不上——
我们生成的是 `extern "C" int64_t abs(int64_t)`，和 `stdlib.h` 的声明**冲突**，g++ 直接报错（knot 会补一句
怎么处理）。这种时候写一个 C shim，用 `--link-arg` 带进来：

```c
// shim.c
int64_t kn_abs64(int64_t x) { return x < 0 ? -x : x; }
const char* kn_join(const char* a, const char* b) { ... }
int kn_is_even(int64_t n) { return (n % 2) == 0; }
```

```knot
extern func kn_abs64(x int64) int64
extern func kn_join(a string, b string) string
extern func kn_is_even(n int64) bool
```

**两个后端的现实**：解释器没法调 C，所以**声明了 extern 的程序 `knot run` 直接拒绝**：
`'sqrt' is an extern function: the interpreter cannot call C - build it with 'knot build'`。
`knot check` 照常通过（类型检查是全语言的）。因此 extern 的 golden 用例只由 C 后端跑——
`tests/cases/extern_calls.knot` 旁边的 `.native` 标记让 `knot-tests` 跳过它。
extern 函数在别的方面就是普通函数：可以当值用（`var root func(float64) float64 = sqrt`）、
放进 `List[func(...)]`、被 `defer`。

### defer

`defer 调用(...)`：**被调用的东西和参数在写这一行时就算好**，调用推迟到**所在函数返回**时执行，
后写先跑（LIFO）。作用域是**函数**，不是它所在的那个块。

```knot
func work() int64 {
    log := Log{name: "log"}
    x := 1
    defer println("captured x = " + str(x))   // 打印的是 1：参数此刻就算好
    defer log.Say("receiver 也是此刻算好")
    defer println("第二个注册，先跑")
    x = 99
    if x > 0 { defer println("写在 if 块里也属于函数") }
    for i := 0; i < 3; i++ { defer println("from loop " + str(i)) }
    return x + 1                              // 返回值算完 → 跑 defer → 真正返回
}
```

- **参数立即求值**：`defer println(x)` 打印的是写这一行时的 `x`；`receiver`（`log.Say` 的 `log`）同理。
- **LIFO**：最后注册的最先跑；循环里每轮注册一个，函数返回时倒序跑完。
- **每条返回路径都跑**：包括 `return x + 1`（返回值先算，defer 再跑）和从函数尾掉下去。
- **panic 展开时也跑**，而且在打印 panic 行和堆栈**之前**跑——解释器和 C 后端都是这个顺序。
- 能 defer 的：自由函数、静态函数、方法、函数值、闭包（闭包的 cell 会活到它跑完）、以及内置函数
  （`println`/`print`/`panic`/`append`/`delete` 有副作用；`len`/`str`/`has`/… 的返回值没人接收，
  等于什么也不做）。
- `defer` 后面必须是一个**调用**：`defer x` 报 `'defer' needs a call, e.g. 'defer close(f)'`。

**两个后端怎么实现**：解释器给每个调用帧挂一个待执行列表，在 `ExecuteBody` 的 `finally` 里倒序执行
（正常返回和异常展开走同一条路）。C 后端是运行时的一个全局 defer 栈：发射器为每个 `defer` 生成一个
小 thunk（把装箱参数 `a[i]` 转发给真正的调用），参数此刻求值后 `kn_defer_push(callee, args, argc, …)`；
函数序言记 `int64_t kn_df = kn_defer_mark();`，每个 `return` 前（以及函数尾）`kn_defer_run(kn_df);`；
`kn_panic` / `kn_panic_value` / `kn_check_steps` 退出前 `kn_defer_run(0)` 排空整栈。
函数里**没有** `defer` 就一行都不生成（`AstWalk.ContainsDefer` 判一次）。
`tests/cases/defer.knot` 在两个后端输出逐字节相同。

### panic 与堆栈

`panic(value)` 是程序**自己**喊停，不是运行期错误：它的消息词是 `panic:`，退出码是 **2**；
运行期错误（nil 解引用、下标越界、除零、步数超限）仍然是 `runtime error:` + 退出码 **1**。

```
main.knot:4: panic: boom 7
stack trace (most recent call first):
  at crash (main.knot:8)
  at middle (main.knot:12)
  at top (main.knot:16)
  at main (main.knot:15)
```

**堆栈什么时候打印**：

| | 消息 | 堆栈 | 退出码 |
|---|---|---|---|
| `knot run`（解释器本来就是调试路径） | ✅ | ✅ | 2 |
| `knot build --debug` | ✅ | ✅ | 2 |
| `knot build`（release，默认） | ✅ | ❌ | 2 |

**C 后端怎么弄出堆栈**：一个**影子调用栈**，只在 `-DKNOT_DEBUG` 下编进去——发射器在每个调用点写
`KN_ENTER(NULL, "fib", "main.knot", 12);` / `KN_LEAVE();`，两个宏在 release 里展开成 `((void)0)`，
所以 release 二进制里既没有那个数组也没有那些调用（`--debug` 同时把 g++ 参数换成 `-O0 -g`）。
通过函数值的调用由 `kn_call_value` 自己压帧（它知道值的名字，所以闭包显示成 `closure@12`），
trait 动态分派由 `kn_call_method` 压帧（它才知道类名，所以显示成 `Cat.show`）——于是 debug 构建的
堆栈和解释器**逐帧逐行相同**。

`panic(...)` 还能让"函数以它结尾"通过返回检查：`func f() int64 { panic("x") }` 不需要再写 `return`。
`.\tests\test-panic.ps1` 钉住 release/debug 的差别与两个退出码。

### 语言层还没做的

goroutine / channel、`recover`（`panic` 直接退出，没有恢复）、`switch`、`goto`、用户函数的可变参数
（只有内建那类 `println(...)`）、继承 / 嵌入、`type` 别名、interface（用 `trait` 代替）、
类型集合约束 `[T int64 | float64]`（`T: bound` + `where` + lisp 已经表达得了，路线图里明确跳过）。
**泛型 trait 的方法还不能带类型参数**（虚调用不能是模板）；blanket impl（`impl Show for T`）、
`impl Show for List[T]` 也还没做（见路线图 T4/T5）。其余待办按价值排在下面的「路线图」。

### 泛型（单态化）

```go
class Box[T] {                        // 泛型类
    public value T
}

func (b Box[T]) Get() T { ... }       // 方法：接收者写 Box[T]，类型参数来自类
func (b Box[T]) Set(v T) { ... }
func (b Box[T]) Map[U](f func(T) U) U { ... }   // 方法也能有自己的类型参数（见下）

func First[T](xs List[T], fallback T) T { ... }    // 泛型函数

trait Iterator[T] {                   // 泛型 trait：模板，本身不是类型（见"迭代器"一节）
    func Next() (T, bool)
}

impl Iterator[int64] for Countdown { ... }          // impl 的方括号是 trait 的类型实参

a := Box[int64]{value: 1}             // 写了就是它
c := Box{value: 1}                    // 不写也行：字段初始化器说是 int64（见下）
b := Box[string]{value: "hi"}
First[int64](List[int64]{1, 2}, 0)    // 写了就是它；不写则由实参推出来（见下）
```

- **方法可以有自己的类型参数**：`func (b Box[T]) Map[U](f func(T) U) U`，调用写
  `b.Map[string](f)` —— 类的参数由接收者填（`T = int64`），方法自己的跟在后面（`U = string`）。
  **不写也能推**：`b.Map(func(n int64) string { … })` 里 `U` 就是 `string`，规则和泛型函数一模一样
  （接收者已经先把它那部分参数定了，剩下的交给实参；推不出来才要求写 `[]`）。
  它不是"一个方法"而是**一族函数**，所以和容器方法一样被登记成泛型函数
  `Box.Map[T, U](b Box[T], this Box[T], f func(T) U) U`：调用点把接收者塞成第一个实参，
  两个后端当普通调用处理，一行没改。接收者传两份（作者写的那个名字和 `this`，方法体里都能用）。
  `impl Box { func Map[U](…) }` 里的写法等价，接收者由块给出（只有 `this`）。
  方法自己的 `where` / `T: bound` 在**方法实例化那一刻**求值。
  **trait 的方法仍然不能泛型**：trait 的调用是虚调用，虚函数不能是模板。
- **单态化**：每个 `Box[int64]` 是一份独立的代码（复制 AST → 替换类型参数 → 单独类型检查）。
  所以 `Box[int64]` 和 `Box[string]` 各有各的方法、各有一份类型表，解释器不需要动态分派。
- **不需要 interface / 约束来保证合法性**：因为按实例检查，`a + b` 能不能用由那个具体实例决定。
  没有约束时，错误出现在构造函数体里，并带上实例上下文：

  ```
  stack.knot:8:20: error: invalid operation: Point + Point
    in instantiation Box[Point].Sum
  ```
- **类型实参可以省略**：不写 `[]` 时，参数类型被拿去和实参类型做结构匹配，类型参数就取匹配到
  的那个类型 —— `Add(2, 3)` 里 `T = int64`（字面量取默认类型），`Sum(xs)` 对 `xs List[int64]`
  得 `T = int64`，`func(T) T`、`Map[K, V]`、`Tuple[A, B]`、`Box[T]` 都按结构往里走。
  同一个参数被匹配到两个不同类型（`Pair(1, "x")`）或压根没出现在参数类型里（`Make()`）时推不出来，
  这时才要求写出来，报错会说清是哪一种。写出来的 `[]` 始终优先，推断只在没写的时候发生。
  三处都能省：**泛型函数调用**（`Add(2, 3)`）、**泛型方法调用**（`b.Map(func(n int64) string {…})`
  —— 类的参数由接收者填好，剩下的看实参）、**泛型类字面量**（`Box{value: 1}` 里字段初始化器说
  什么是 `int64`；`Pair{1, "x"}` 位置初始化器一样，`List[T]`/`func(T) T` 这类嵌套结构也往里走）。
  `nil` 实参**不参与**推断（它是所有引用类型的值，说不出是哪一个）：`Pick(nil, Node{v: 7})` 由
  另一个实参定。类字面量的类型参数实参推不出来时，`where` 仍可以给绑定（`Linked{head: 7}` 里
  `B` 由 `(partner A)` 给出），还不行的就报
  `'Box' needs 1 type argument(s): the initializers cannot infer them, so write them out, e.g. Box[int64]{...}`。
- **实例上限 200**，超过就报错（防止组合爆炸）。
- 递归泛型可用：`class Node[T] { public next Node[T] }`（实例化前先登记实例名，所以不会死循环）。
- 泛型声明**没人实例化就不会被检查**（C++ 模板的既有行为）：模板里的错误只有在用它的时候才报。
- 反射停在声明级：`(classes)` 列的是 `Box` 而不是 `Box[int64]`，`(type-params "Box")` 给 `("T")`，
  `(class? "Box[int64]")` 是 `#f`（实例只在类型检查期间存在）。

### 约束：内联 `T: bound` 与 `where (...)`

两种写法并存（Rust 的两段式），语义完全一样：

```go
func Add[T: numeric?](a T, b T) T { ... }                              // 短形式：内联约束
func Show[T: numeric?, U: item?](a T, b U) string { ... }              // 每个类型参数一个
func Pair[T, U](a T, b U) string where (and (numeric? T) (= U "Item")) { ... }  // 复杂条件
class Box[T: numeric?] where (not (= T "float64")) { ... }             // 两种可以同时用
```

- **`T: bound`**：`bound` 先当 **trait 名**解析（本包 `Show`，或跨包 `shapes.Show`）——是 trait 就按
  impl 表查（`type argument 'X' for 'T' does not implement trait 'Show'`，不跑 lisp）；不是 trait 就当
  **lisp 过程**的名字，编译器用该类型参数的具体类型名调它一次，结果必须是 `#t`；两者都不是报
  `unknown constraint 'X': it is neither a trait nor a lisp procedure`。泛型 trait 的**实例**可以当
  约束（`T: Iterator[int64]`，跨包写 `T: iter.Iterator[int64]`），和 `Iterator[int64]` 在类型位置
  指的是同一条具体 trait；裸模板名 `T: Iterator` 仍报 `'Iterator' is a generic trait: a constraint
  can only name a trait that takes no type arguments`。所以 `numeric?` / `hashable?` 这类谓词在 Knot
  里可以原样写（`?` 是合法标识符字符）；连字符也算名字的一部分（`T: list-of?` 是 `list-of?`，
  不是减法——约束位置没有算术可做）。现成的谓词见标准库的「`std/ctype`」。
- **`where (...)`**：整个子句就是**一个 lisp 形式**，且能同时看见全部类型参数（写成 `T`、`U`）。
  复杂条件、跨参数关系（`(= U "Item")`）用它，不用重复类型参数名、也不用重复 `comptime`。
- **`where` 还能*说*类型参数是什么**：返回 `#t`/`#f` 之外，也可以返回一张绑定表——
  一张表 `{"U" "string"}`，或一对对的列表 `(("U" "string"))`（点对 `(("U" . "string"))` 也行）
  —— 含义是「满足，并且 U 就是 string」。这是实参推不出类型参数时的答案来源：

  ```lisp
  (define (paired t) {"U" (if (= t "int64") "string" "int64")})
  (define (wrapped t) {"U" (type-string (list "List" (list t)))})
  ```
  `Default(1)` → `T = int64`（实参）＋ `U = string`（`where` 给的绑定）；
  `Wrap(1)` → `U = List[int64]`（用类型形状拼出来的）。
  写出来的 `[]` 仍然优先：这时绑定必须和写的一致，否则报
  `'where(paired T)' of 'Default' says U = "string", but the call passes int64`；
  绑定了不存在的类型参数则报 `binds 'Z', which is not a type parameter of it`。
- **`where` 里可以问 impl 表**：`where (implements? T "Shape")` 问的就是 `T: Shape` 问的那件事，
  由**检查器的 impl 表**作答（`implements?` 在别处问的是声明快照——编译期展开那会儿还没有类型表，
  所以同一个调用在 `where` 里和在 `comptime (…)` 里答案一样、依据不同）。
- 两者是 AND 关系；`where` 写在 `[T]` 与 `{` 之间（class）或返回类型之后（func）。
- 失败时在**使用处**报错，实例根本不会生成：
  ```
  type argument 'string' for 'T' does not satisfy 'T: numeric?' of 'Box'
  the type arguments do not satisfy 'where(has-method T "Name")' of 'Named' (evaluated with T = "Plain")
  ```
- **声明期试跑**：读声明时就把 `T` 绑成占位符 `"<T>"` 跑一遍，忽略布尔结果，只抓 lisp 层错误
  （过程名写错 → `unknown constraint 'hasName': it is neither a trait nor a lisp procedure`；表达式写错 → unbound symbol）。
- 约束是**门禁**，不是**能力**：它不给函数体任何额外能力（单态化本来就按实例检查）。
- 谓词是普通 lisp，建议放在 prelude 里 `define`：

  ```lisp
  (define (numeric? t) (or (= t "int64") (= t "float64")))
  (define (hashable? t) (or (= t "int64") (= t "string") (= t "bool")))
  (define (class? t) (= (type-kind t) "class"))     ; (type-kind "...") → "int64"|"class"|"List"|"Map"|...
;; 类型参数到约束里是一串名字。type-of 把它变成形状，约束就能递归：
;;   (define (list-of-numeric? t)
;;     (and (= (type-head (type-of t)) "List")
;;          (member? (type-head (car (type-args (type-of t)))) '("int64" "float64"))))
  (define (named? t) (and (= (type-kind t) "class") (has-method t "Name")))
  ```

**非泛型声明上的 `where` = 声明级条件编译**：条件为假时该声明被**整段丢掉**（不注册、不检查），
并且会从反射视图里移除，所以后面的 `if comptime (class? "X")` 与真实编译结果一致：

```go
class Feature where (class? "Box") { ... }     // Box 存在则保留
public const Level = comptime (* 2 3)
class HighLevel where (> Level 5) { ... }      // 也可以用 Knot 常量决定
class Missing where (class? "Nope") { ... }    // 被丢掉（连带里面的错误也不会报）

if comptime (class? "Missing") {               // false —— 这段不会被编译
    m := Missing{}
}
```

> 注意：丢掉一个类不会自动丢掉它的方法（方法也是顶层声明），需要一起加 `where` 或一起不用。

---

## 包与模块（package / import）

三个概念，都是 Go 的模型：

| 概念 | 规则 |
|---|---|
| **包** | **一个目录 = 一个包**。目录下所有 `.knot` 必须写同一个 `package <名字>`，否则报错 |
| **模块** | 含 `knot.mod`（一行 `module app`）的目录树。没有 `knot.mod` 时，入口文件所在目录就是模块根，目录名当模块路径 |
| **导入路径** | 模块路径 + 相对目录：目录 `shapes/` 在 `module app` 下就是 `"app/shapes"`；模块根目录本身是 `"app"` |

入口包是命令行点名的那些文件（`knot run main.knot` 只编译这一个文件），**其余包全靠 `import` 拉进来**，
每个被导入的包取它目录下所有 `.knot`（按文件名排序）。所以命令行的文件列表不需要写全。

```go
// examples/packages/knot.mod
module demo

// examples/packages/shapes/point.knot
package shapes

public class Point {
    public x int64
    public y int64
}

public const Limit = 100

public func (p Point) Sum() int64 { return p.x + p.y }
func label() string { return "point" }          // 没有 public：只在 package shapes 里可见

// examples/packages/main.knot
package main

import "demo/shapes"

public func main() {
    p := shapes.Point{x: 3, y: 4}       // 类型位置、类字面量、函数调用、常量都走同一个名字解析
    println(p.Sum())                    // 导入类的实例照样用 . 调方法
    println(shapes.Distance(p, q))      // 包名限定调用
    println(shapes.Limit)               // 包名限定常量
    var s shapes.Point = p              // 声明里写 shapes.Point
}
```

规则与限制：

- **访问方式**：`包名.名字`。包名取被导入包声明的 `package` 名；`import s "demo/shapes"` 起别名后写 `s.Point`。
- **可见性**：只有 `public` 声明能跨包使用，其余一律是包内可见（跨包用私有名会报错并说清它在哪个包）。
- **import 必须在文件头部**（`package` 之后、其它声明之前），支持 `import ( ... )` 分组。
- **循环导入**直接禁止，报错带环路径：`import cycle: app/a -> app/b -> app/a`。
- **未使用的 import 只是 warning**（`imported package 'shapes' is not used`），不影响编译结果。
- **泛型跨包**：`shapes.Box[int64]` / `shapes.Wrap[string]("hi")`。实例化在**声明它的包里**求值——
  泛型体里引用本包的私有名字、本包的类都是合法的。实例名带包前缀，两个包的 `Box` 不会撞。
- **comptime 反射**能查包：`(packages)`、`(classes-of "shapes")`、`(functions-of "shapes")`、
  `(package-of "Point")`；`(classes)` / `(functions)` 仍然是整个程序的名字（同名时用 `package-of` 区分）。
- **`knot --dump-packages`** 打印模块、包列表和加载顺序（依赖在前，入口最后）。
- **编辑器**：语法高亮认得 `package` / `import` 与包名；hover 包名和 import 路径有说明，F12 跳到
  那个包的 `package` 子句，`shapes.` 与 `import "` 后面都有补全（见"语言服务器"一节）。
- CLI 一次给多个**不同目录**的文件会报错：`a package is one directory`——多文件属于同一个包时把目录写对即可。

---

## 标准库（std/...）

标准库**用 Knot 自己写**，随编译器一起发布：`Compiler/Stdlib/std/<名字>.knot` 是真实文件（可读、
可 diff），同时以 `EmbeddedResource` 打进 `knot.exe`，所以装好的编译器旁边不需要任何东西。

```go
import "std/strings"       // 'std/' 是保留前缀，不走 knot.mod 的模块路径规则
import "std/strconv"
import "std/list"
import "std/map"
import "std/iter"          // 惰性迭代器管线（impl Iterator[T] 扩展方法）

parts.Join(", ")                               // std/strings 给 string 加了方法（impl string）
"a,b,c".Split(",")                             // 调用写 s.Split(",")，不再是 strings.Split(s, ",")
list.SortInts(List[int64]{3, 1, 2})            // 泛型函数的类型实参要写全（v1 规则）
List[int64]{1, 2, 3}.AsIter().Sum()            // std/iter 的算子，见「std/iter」一节
```

**内置类型的方法**：`impl List[T]` / `impl Map[K, V]` / `impl string` 只能写在 `std/` 里（内置类型
没有声明包，孤儿规则把它们交给标准库）。方法被改写成"接收者作第一个实参"的函数，所以
`s.Split(",")` 就是 `Split(s, ",")`，两个后端不需要知道有过方法。`std/strings` 里剩下的包函数只有
私有助手（`bytesAt` / `isSpaceByte` / `leadWidth` / `charStartBefore`）；`Join` 在 `impl List[T]` 里
（`where (= T "string")`），因为它是 List 的方法。

**为什么用 Knot 写**：解释器和 C++ 后端编译的是**同一份源码**，所以标准库里不可能出现"两个后端
不一致"这种 bug。只有语言本身表达不了的那几步（`parseFloat` 的最后一次转换）才落到原语上，而那几步由
差分测试盯着。

**约定**：

- **字符串是 UTF-8 字节序列**：`len` 数字节，`range` 的索引是字节偏移，`s[i]` 是第 i 个**字节**
  （0..255，所以它是 `int64`，不是文本），`s[from:to]` 是字节区间上的**子串**。
- **可失败的就返回 `(值, bool)`**：文本不是数字、下标越界之类的都是普通情况，不 panic。
- **不修改参数**：`List` / `Map` 是引用语义，所以 `std/list`、`std/map` 里每个产出容器的函数都返回新的。

### 字符串下标与切片（语言层）

```go
s := "aé漢b"          // 1 + 2 + 3 + 1 = 7 字节，4 个字符
len(s)                // 7
s[1]                  // 195 —— 第 1 个字节（'é' 的首字节）
s[1:3]                // "é" —— 字节区间 [1, 3) 上的子串
s[:1] s[6:] s[:]      // 省略的一端是 0 / len(s)
for i, ch := range s { s[i:i+len(ch)] == ch }    // 每个字符
```

`s[from:to]` 的两端必须落在**字符之间**：切到半个字符的请求是运行错误（`slice bounds are not on a
character boundary: offset 2 of a 7-byte string`），两个后端逐字一致。`s[i]` 取的是字节，所以任意
偏移都合法（越界才会报 `index out of range [i] with length n`）。

### `std/strings`

字节偏移的一套文本函数：`Len` `RuneCount` `Chars` `At` `ByteAt` `IsBoundary` `Sub` `SubFrom`
`SubTo` `Contains` `Index` `LastIndex` `Count` `HasPrefix` `HasSuffix` `Split` `Fields` `Join`
`Repeat` `Replace` `TrimSpace` `Trim` `TrimPrefix` `TrimSuffix` `ToUpper` `ToLower` `EqualFold`
`Reverse` `PadLeft` `PadRight` `IsDigit` `IsLetter` `IsUpper` `IsLower` `IsSpace` `Compare`。

`At` / `Sub` 这类会失败的都答 `(值, bool)`；`ToUpper` / `ToLower` / `IsXxx` 只认 ASCII，非 ASCII 原样
保留（"大写的 é"不是 UTF-8 层面的事）。

### `std/strconv`

`ParseInt` `ParseInt32` `ParseBool` `ParseFloat` 全部 `(值, bool)`；`FormatInt` `FormatIntBase`
`Binary` `Octal` `Hex` `Quote`。`ParseFloat` 的形状检查在 Knot 里（所以 `"1e"`、`"0x10"`、`" 1"`
都是 false），最后一次"文本 → 最近 float64"用原语（C++ `strtod` / .NET `double.Parse`，两边都是
正确舍入，因此值相同）：`str(f)` 写出来的，`ParseFloat` 读回来是同一个 `float64`。

### `std/time`：时钟与日历（UTC）

一个时刻就是 `int64`——Unix 纪元以来的**毫秒**——所以时间运算是语言本来就有的算术。

```go
import "std/time"

now := time.Now()
time.Sleep(30)
println(time.Since(now) >= 20)              // 睡过了吗
println(time.Iso(now))                      // 2024-05-03T13:54:36.789Z
println(time.Year(now), time.Month(now), time.Day(now))
println(time.WeekdayName(now), time.DurationString(3723000))   // Friday 1h2m3s
```

| API | 说明 |
|---|---|
| `Now()` `Since(start)` `Sleep(ms)` | 时钟（**原生**，见下） |
| `Year` `Month` `Day` `Hour` `Minute` `Second` `Millis` | 拆 UTC 日历字段 |
| `Weekday`(0=周日) `WeekdayName` `DayOfYear` `MonthName` | |
| `Make(y, mo, d, h, mi, s)` | 反向拼成时刻，字段越界按日历进位（月 13 = 次年 1 月，日 0 = 上月末） |
| `IsLeapYear` `DaysInMonth` | |
| `Date`(2024-05-03) `Clock`(12:34:56) `Iso`(…Z) | 格式化 |
| `ParseIso(s) (int64, bool)` | `Iso` 的逆；只认 `Iso` 这一种写法 |
| `DurationString(ms)` | `150ms` / `1s` / `1h2m3s`（负数带 `-`） |

日历算法（Hinnant 的 `days_from_civil` 及其逆）是纯算术，所以**两个后端算出来完全一样**；只有读时钟和
睡觉是 C。

**原生部分怎么接的**：`std/time` 里两行 `extern func`（`kn_time_now_ms`、`kn_time_sleep_ms`，都是包私有），
C++ 运行时用 `<chrono>` / `<thread>` 各给它一个 `extern "C"` 定义（标准库，不需要平台头文件，也不需要
额外的 `--link`），解释器则在 `ExternBridge` 里用 C# 回答同名符号（`DateTimeOffset.UtcNow` / `Thread.Sleep`）。
所以 `knot run` 和 `knot build` 都能跑带 `std/time` 的程序——而**程序自己**声明的 `extern func` 仍然只有
`knot build` 能跑（解释器没有 C），`Driver` 只放行桥接表里的那些。

目前**只做 UTC**：本地时区要有 tz 数据，得再加一个原生调用。

### `std/list` 与 `std/map`：内建容器上的方法

两个包用 `impl List[T] { … }` / `impl Map[K, V] { … }` 声明方法。`impl` 块里的方法会被改写成
**以容器为第一个参数的泛型函数**，`xs.Contains(3)` 解析成对它的调用——解释器和 C++ 后端看到的是一次
普通调用，两边不可能不一致。容器自己的类型实参填进函数开头的类型参数，所以方法调用**不用写类型实参**：

```go
import "std/list"

xs := List[int64]{5, 3, 9, 1, 3}
xs.Contains(9)                                   // true
xs.Filter(func(v int64) bool { return v > 3 })
xs.SortBy(func(a int64, b int64) bool { return a > b })     // 稳定的插入排序
xs.Chunk(2).Reverse()                            // 方法可以链式调用
```

**只有标准库能这么写**：`List` / `Map` 没有声明它们的包，孤儿规则就把它们归给 `std/`——
`impl List[T]` 写在别的包里会报错（`the builtin containers belong to the standard library`）。

**方法可以有自己的类型参数**，调用时写它们（接收者的类型实参自动填前面的槽），
也可以**不写**——实参说得清就推得出来：

```go
xs.Map[string](func(v int64) string { return str(v) + "!" })    // T 来自 xs，U 写在 [] 里
xs.Map(func(v int64) string { return str(v) + "!" })            // 同一个调用，U 由 func 的返回类型推出来
xs.Fold[int64](0, func(acc int64, v int64) int64 { return acc + v })
```

**方法还能带 `where` 约束**，所以只对一种元素类型有意义的也能做成方法：

```go
xs.Sum()                                  // where (= T "int64")，对 List[int64] 才存在
List[string]{"b", "a"}.SortStrings()      // where (= T "string")
words.Sum()                               // 编译错误：the type arguments do not satisfy 'where(= T "int64")'
```

方法（`std/list`）：`Contains` `IndexOf` `FindIndex` `Any` `All` `Count` `Copy` `Filter` `Map[U]`
`Fold[U]` `Concat` `Slice` `Reverse` `Insert` `RemoveAt` `SortBy` `Unique` `Chunk` `SortInts`
`SortStrings` `Sum` `Average` `Min` `Max` `AsIter`（进入 `std/iter` 的管线，见下）。
方法（`std/map`）：`Get`（带默认值，能区分"没有这个键"和"值是零值"）`Copy` `Merge` `Entries`
`Filter` `Count` `Keys` `Values`。

仍然是**包函数**的是「方法做不到」的那几个：

- 没有容器可当接收者的：`list.Range(2, 6)`、`list.Repeat[string]("ha", 3)`；
- 接收者不是 `List[T]` 而是 `List[List[T]]` 的：`list.Flatten[int64](rows)`；
- 有两个接收者的：`list.Zip[int64, string](a, b)`。

基础的读、写、`has`、`delete`、`keys`、`values`、`len` 仍然是语言内建。

### `std/iter`：零成本的惰性迭代器管线（Rust 的 `Iterator` 模型）

`impl Iterator[T]` 块可以给**泛型 trait 的每个实现**添加扩展方法。它和 trait 默认方法的区别是：
方法第一个参数写 `this I`（`I` 是方法自己的类型参数），调用点把接收者的**具体静态类型**填进 `I`，
所以整条链单态化成嵌套的迭代器类 + 直接调用，**没有虚分派、没有中间列表**：

```go
import "std/iter"
import "std/list"

xs := List[int64]{1, 2, 3, 4, 5, 6}
println(xs.AsIter().Where(func(v int64) bool { return v % 2 == 0 }).Select(func(v int64) int64 { return v * 10 }).ToList()) // [20, 40, 60]
println(iter.Range(1, 100).Take(5).Sum())                          // 15
```

`impl Iterator[T]` 只能写在声明该 trait 的包里（同孤儿规则）。`std/iter` 定义了
`trait Iterator[T] { func Next() (T, bool) }`，以及源（`FromList`、`Range`、`Repeat`）、
适配器（`Where`、`Select`、`Take`、`Skip`、`TakeWhile`、`SkipWhile`、`Chain`、`Enumerate`）
和终结算子（`Fold`、`Count`、`Any`、`All`、`First`、`Find`、`Last`、`ToList`、`ForEach`、`Sum`）。
`List[T]` 用 `AsIter()` 进入管线；自己写的类只要实现 `Iterator[T]`，就能用全部算子。
若接收者是 `Iterator[int64]` 这样的 trait 值，管线仍然可用，只是那一层走虚调用。

### `std/ctype`：编译期类型谓词

`comptime` 里 `define` 的名字是**全局**的，所以 `import "std/ctype"` 之后，这些谓词在程序的每个
`comptime` / `where` 里都能直接写（不带包名），拿来做 `T: bound` 或 `where (...)`：

```knot
import "std/ctype"

func Add[T: numeric?](a T, b T) T { return a + b }
func First[T](xs List[T]) T where (numeric? T) { return xs[0] }
func Keys[T: list-of?](xs T) string where (keyable? (element-type T)) { return "ok" }
```

| 谓词 | 是 |
|---|---|
| `numeric?` | `int64` / `float64`（Knot 里能做算术的两个） |
| `integral?` | `int64` / `int32` |
| `keyable?` | 能当 `Map` 的键：`int64` / `string` / `bool` |
| `ordered?` | `'<'` 能排的：`int64` / `float64` / `string` |
| `scalar?` | 有零值的值类型（也就是 `Nullable[T]` 收的那些） |
| `list-of?` / `map-of?` / `container?` | 按形状判容器 |
| `element-type` / `key-type` / `value-type` | 容器类型的一部分，作为类型名（不是容器返回 `#f`） |
| `deep-type` | 一路取第一个类型实参直到不是容器：`List[Map[string, int64]]` → `string` |
| `mentions?` | 类型里任何一层提到某个头：`(mentions? "List[Box[int64]]" "Box")` → `#t` |
| `scalars-all-the-way?` | 一路都是值类型（`List[Map[string, int64]]` 算，`List[func(int64) int64]` 不算） |

两点要知道：**名字是全局的**——自己 `(define (numeric? t) …)` 会把这里的覆盖掉（这是它该有的样子，
但值得知道）；`import "std/ctype"` 不会被报 "imported package is not used"，因为这个包只声明
`comptime` 形式、没有任何能按名字引用的东西。

---

## comptime：内嵌 Lisp 引擎

### 两种语法形式

```go
// 1) 表达式位置：求值成一个常量（int64 / float64 / string / bool / nil）
const N = comptime (+ 2 3)                 // 5
var limit int64 = comptime (* 8 8)         // 64
println(comptime (string-append "v" (number->string N)))

// 2) 语句位置：编译期副作用（定义 lisp 函数、日志、断言），值被丢弃
comptime (define (dbl x) (* x 2))          // 给后面的 comptime 定义一个 lisp 帮手
comptime (assert (= V 42) "V must be 42")  // 失败就是编译错误
comptime (print "building...")             // 配合 --trace-comptime 输出到 stderr

// 3) 条件位置：只编译被选中的分支
if comptime (cond ((= N 5) #t) (else #f)) {
    println("N is 5")
}
```

- `comptime` 后面**必须**跟一个 `(`，括号里的内容按 lisp 语法读取（`comptime` 与 `(` 之间可以有空白和注释）。
  Lisp 原文由词法器按括号配平抓取（正确处理 lisp 字符串与 `;` 注释），再交给 lisp reader。
- `comptime (...)` 也可以**写在顶层**（不产生任何声明），用来给整个程序定义 lisp 帮手：

  ```go
  comptime (begin
      (define (kv k v) (format "~a=~a" k v))
      (define (csv xs) (string-join xs ",")))
  const Config = comptime (csv (list (kv "name" "demo") (kv "level" 5)))
  ```
- lisp 的值类型：`nil()/bool/int64/float64/string/symbol/pair/closure/builtin`。
  只有前 5 种（`nil` 包含在内）能跨界回到 Knot；返回列表或函数会报
  `comptime expressions must produce int64, float64, string, bool or nil; got (1 2 3)`。
  要传出去就先 `string-join` / `format` 压成字符串。
- `if comptime` 的条件必须是 `#t` 或 `#f`；展开器把整个 `if` 替换成被选中的分支（`else if` 链逐个处理），
  未选中的分支在类型检查前就消失了。
- **泛型体里的 `comptime` 会按实例重跑一遍**，此时类型参数已绑成类型名字符串，
  所以 `if comptime (= T "int64") { ... }` 能按具体类型特化（等价于 C++ 的 `if constexpr`）：

  ```go
  func (b Box[T]) Twice() T {
      if comptime (= T "int64") {
          return b.value + b.value      // int 路径
      } else if comptime (= T "string") {
          return b.value + b.value      // string 路径
      }
      return b.value                    // 其它 T：上面的 '+" 分支根本没被编译
  }
  ```

  `T` 只在 `comptime (...)` 里面可见（它是类型，不是值）：写 `println(T)` 是 `undefined: T`。
- `comptime (...) && runtimeCond` 这种混用是合法的：它退化成普通 `if`（不再裁剪分支）。
- 语句位置的 `comptime` 不受"必须产出标量"的限制（值被丢弃），所以 `(define ...)`、`(print ...)` 都能写。
- `for comptime`（编译期展开循环）v1 未做。

### 求值顺序与常量注入

- 展开阶段在 **parser 之后、类型检查之前**，单遍按"文件顺序 → 顶层声明顺序 → 声明内前序"执行。
- 每遇到一个 `const`（顶层或函数内），如果它的初值能折叠成常量，就把值注入 lisp 全局环境，
  因此**后声明的 comptime 可以看见前面声明的 Knot 常量**：

  ```go
  const N = comptime (+ 2 3)
  const Doubled = comptime (* N 2)     // 10
  const Sum2 = N + Doubled             // 常量折叠也走同一套 lisp 运算 → 15
  ```

- 每次求值都有步数预算（默认 200 万步）和递归深度上限（400），超限会变成编译错误而不是卡死。
- **尾调用不消耗栈**：`EvalTail` 把尾位置的闭包调用变成循环，所以
  `(define (sum n acc) (if (= n 0) acc (sum (- n 1) (+ acc n))))` 和具名 `let` 循环可以一直跑到步数预算用完；
  只有**非尾**递归受 400 层深度限制。

### Lisp 方言

特殊形式：`quote` `'`、`quasiquote` `` ` `` / `unquote` `,` / `unquote-splicing` `,@`、
`if` `cond`（含 `else`）`and` `or` `when` `unless` `begin` `let` `let*` `letrec` `define` `set!` `lambda`
（含 `(a b . rest)` 变参）、具名 `let`。

- 真值规则是 Scheme 式的：**只有 `#f` 是假**，`()` 是真。
- `define` 既支持 `(define x 1)` 也支持 `(define (f a b) ...)`；`define` 在函数体里是局部定义。
- 数字字面量同时接受 `#t/#f`、`nil/true/false`。

**向量与表**：除了 cons 链，还有两个值类型——`[10 20 30]`（向量，`vector` 造）和 `{"ann" 31}`
（表，`hash-map` 造）。两者都**读成"造它的那个调用"**，所以里面的表达式照常求值：
`{"U" (if (= T "int64") "string" "int64")}` 就是它看起来的意思（加 `'` 才是原样数据）。
打印成 `[10 20 30]` / `{"ann" 31}`，`=` 按内容比（表不看顺序）。**所有序列内建都接受向量**——
它们都从 `TryToArray` 取元素，所以 `length`/`list-ref`/`map`/`filter`/`reverse`/`sort`/`take`… 一个不少，
而且**答案保持问题的形状**：`(reverse [1 2 3])` 还是向量，`(reverse (list 1 2 3))` 还是 cons 链
（`map` `filter` `sort` `take` `drop` `unique` `flatten` `zip` `member` `append` `push` 同理）。
`vector?`/`map?` 与 `list?`（只认 cons 链）把它们分开。表和向量都是**只读**的：`(map-set m k v)`、
`(push v x)`、`(set-at v i x)` 回答一个新的，所以表可以当另一张表的键（键按 `=` 比）。
表还多两个：`(merge a b)`（后者覆盖）、`(map-filter (lambda (k v) …) m)`；`(in? x s)` 对序列和表都问得通。

内建函数（节选）：

| 类别 | 函数 |
|---|---|
| 算术 | `+ - * / % quotient remainder modulo abs min max floor ceiling truncate round expt` |
| 数学 | `sqrt exp log sin cos tan`，常量 `pi` |
| 比较 | `= != < <= > >= eq? eqv? equal? not`（`=`/`<` 对字符串也成立） |
| 判定 | `null? pair? list? vector? map? boolean? symbol? string? number? integer? float? procedure? zero? even? odd?` |
| 向量与表 | `vector to-vector get has-key? keys values hash-map map-set in? push set-at merge map-filter` |
| 列表 | `cons car cdr caar cdar cddr caaar caadr cadar cdaar cdadr cddar cdddr cadr caddr list append reverse length list-ref list-tail member assoc map filter for-each foldl foldr range apply sort find take drop last flatten zip unique` |
| 字符串 | `string-append concat format string-length string-ref substring string-contains? string-index string-prefix? string-suffix? string-split string-join string-repeat string-replace string-upcase string-downcase string-trim string->list list->string string->number number->string symbol->string string->symbol` |
| 转换 | `to-string int float bool` |
| 元编程 | `read`（文本 → datum）、`eval`（datum → 求值） |
| 环境 | `env`（环境变量，未设置返回 `#f`）、`read-file`（**默认禁用**，需 `--allow-file-read`） |
| 其它 | `print display newline error assert` |

注意 `(/ 9 2)` 是整数除法（= 4，和 Go 一致）；要浮点结果写 `(/ 9.0 2)`。
`sort` 取一个比较器：`(sort xs (lambda (a b) (< a b)))`。
`format` 支持 `~a`（display）、`~s`（write，带引号）、`~~`：`(format "~a=~a" "n" 3)` → `"n=3"`。
`read` + `eval` 让 comptime 自己拼代码自己跑：`(eval (list (quote *) 6 7))` → `42`。

### 编译期反射（编译期读程序自己）

反射针对的是**整个程序的声明**（所有输入文件），不需要类型信息：

| 函数 | 结果 |
|---|---|
| `(classes)` | 类名列表 |
| `(class? "Point")` | 类是否存在 |
| `(type-params "Box")` | 泛型类的类型参数名列表（非泛型返回 `()`） |
| `(fields "Point")` | 存储成员（自动属性）的名字列表 |
| `(methods "Point")` | 方法名列表 |
| `(fields-of "Point")` | **一张表**：`{"x" "int64" "y" "int64"}` —— 一次问完名字和类型 |
| `(methods-of "Point")` | **一张表**：`{"Sum" "() : int64"}` —— 方法名 → `(参数类型) : 返回类型` |
| `(impls-of "Point")` | **向量**：这个类实现的全部 trait 名（含 supertrait；检查期问的是 impl 表，所以泛型 impl 也答得上来） |
| `(field-type "Point" "x")` | 该存储成员的类型名，或 `#f` |
| `(field-types "Point")` | 类型名列表（与 `(fields ...)` 一一对应） |
| `(method-params "Point" "Sum")` | 方法参数类型名列表，或 `#f` |
| `(class-file "Point")` | 类声明所在文件 |
| `(has-field "Point" "x")` / `(has-method "Point" "Sum")` | 布尔 |
| `(method-arity "Point" "Sum")` / `(method-returns ...)` | 参数个数 / 返回类型名 |
| `(functions)` / `(function-arity "f")` | 顶层函数名 / 参数个数 |
| `(globals)` / `(consts)` | 顶层变量名 / 常量名 |
| `(source-files)` / `(compiler-version)` | 参与编译的文件 / 版本串 |
| `(type-of "List[int64]")` | 类型名拆成**形状**：`("List" ("int64"))` —— 约束里唯一的看法是拿整串比，有了形状才能往里看一层 |
| `(type-head ...)` / `(type-args ...)` | 形状的头部（`"List"`）与参数（`(("int64"))`） |
| `(type-string ...)` | 形状拼回类型名：`"List[int64]"` |
| `(types)` | 编译器知道的所有类型名：标量 + 程序里的类 + trait |
| `(type-exists? "List[int64]")` | 这个名字是不是一个能解析的类型（含泛型参数个数对不对） |
| `(same-type? "List[ int64 ]" "List[int64]")` | 两个写法是不是同一个类型（按形状比，不看空白） |

```go
const ShapeCount = comptime (length (classes))
const Summary    = comptime (string-join (fields "Shape") ",")

if comptime (and (has-field "Circle" "radius") (= (field-type "Circle" "radius") "float64")) {
    c := Circle{radius: 2.5}
}
```

---

## 编译器结构

```
前端    Lexer → Parser → AST
              ↓
编译期  ComptimeExpander  ←→  LispEvaluator (Reader/Env/Eval/Builtins/HostBridge)
              ↓  comptime 折叠为字面量；if comptime 裁剪分支；const 注入 lisp
语义    Checker：名字解析、类型检查、untyped 常量 pin、可见性
              ↓  Node → KnType 类型表
后端    Interpreter：树遍历求值（class 用引用对象表示，nil 就是 nil）
```

```
Program.cs                          CLI
Compiler/Driver.cs                  流水线驱动（读文件→lex→parse→comptime→check→run）
Compiler/Diagnostics/Diagnostics.cs SourcePos / Diagnostic / DiagnosticBag
Compiler/Syntax/Token.cs            token 定义
Compiler/Syntax/Lexer.cs            词法 + ASI + comptime 的 lisp 原文抓取
Compiler/Syntax/Ast.cs              AST 节点
Compiler/Syntax/Parser.cs           递归下降 + Pratt 表达式
Compiler/Syntax/AstPrinter.cs       --dump-ast / --dump-types
Compiler/Syntax/AstCloner.cs        解析树深拷贝（展开前克隆，保留未展开视图）
Compiler/Lisp/Values.cs             lisp 值类型与相等性
Compiler/Lisp/Reader.cs             lisp reader（含 ' ` , ,@ 语法糖）
Compiler/Lisp/Env.cs                词法作用域链
Compiler/Lisp/Evaluator.cs          求值器 + 特殊形式 + 步数/深度限额
Compiler/Lisp/Builtins.cs           内建函数库
Compiler/Lisp/HostBridge.cs         编译期反射接口 + 反射内建安装
Compiler/Comptime/ComptimeHost.cs   程序声明快照（给反射用）
Compiler/Comptime/ComptimeExpander.cs  comptime 求值 / 分支裁剪 / const 注入
Compiler/Semantics/Types.cs         KnType
Compiler/Semantics/Symbols.cs       ClassInfo / FuncInfo / VarInfo / CheckResult
Compiler/Semantics/Checker.cs       类型检查的入口：状态、`Check(...)`、各遍的顺序（partial class）
Compiler/Semantics/Checker.Decls.cs 声明收集：trait / class / impl / 函数 / 全局、扩展方法注册
Compiler/Semantics/Checker.Types.cs 类型解析与单态化：`ResolveType`、实例化类/函数/trait、约束求值、类型实参推断
Compiler/Semantics/Checker.Exprs.cs 表达式与语句检查：调用、成员访问、字面量、控制流
Compiler/Semantics/Checker.Symbols.cs 符号表记录（`UseSymbol`）、类收集、访问器声明、显式类型实参归一化
Compiler/Semantics/Checker.Pinning.cs untyped 常量的 pin
Compiler/Semantics/SymbolTable.cs    Symbol / NameOccurrence（编辑器用）
Compiler/Semantics/SymbolPrinter.cs  knot symbols 的输出
Compiler/Compilation.cs             Driver.Compile 的结果（诊断 + 两份 AST + CheckResult + 包图）
Compiler/Modules/Packages.cs         模块 / 包 / 已解析的 import（数据模型）
Compiler/Modules/ModuleLoader.cs     找 knot.mod、按目录建包、跟随 import、循环导入检测
Compiler/Lsp/JsonRpc.cs             LSP 传输层（Content-Length 帧）+ JSON 小工具
Compiler/Lsp/LineIndex.cs           位置换算（LSP 0 基 ↔ 内部 1 基）
Compiler/Lsp/DocumentStore.cs       工作区扫描 + 打开的缓冲区
Compiler/Lsp/LspServer.cs           语言服务器：生命周期、文档同步、诊断、各请求分发
Compiler/Lsp/CompletionProvider.cs  补全（成员 / 作用域内名字 / 类型 / 关键字）
Compiler/Lsp/ReferencesProvider.cs  引用位置、重命名编辑、新名字校验
Compiler/Lsp/FoldingRangeProvider.cs 按文本扫 {} 与 /* */ 的折叠区间
editors/vscode/                     零依赖的最小 VS Code 客户端 + 语法高亮
Compiler/Semantics/Specializer.cs   泛型 AST 深拷贝 + 类型参数替换
Compiler/Runtime/RuntimeValue.cs    KnValue / KnObject / KnRuntimeError
Compiler/Runtime/Interpreter.cs     解释器（v1 后端，语义的规范）
Compiler/Backend/CppEmitter.cs       C++ 后端：AST + CheckResult → 一个 .cpp 文件
Compiler/Backend/knot_rt.hpp       随每个程序一起输出的 C++ 运行时（约 800 行，EmbeddedResource 嵌进 knot.exe）
Compiler/Backend/KnotRuntimeCpp.cs 把上面那个头文件从嵌入资源里读出来
Compiler/Backend/CBackend.cs        生成文件、找 g++、调用它

### 几个关键设计

1. **AST ↔ Lisp 的桥是单向 + 常量折叠**
   - Lisp → Knot：`comptime` 结果只能是 5 种标量值，直接替换成字面量 AST 节点（保留原 SourcePos，报错可定位）。
   - Knot → Lisp：`const` 的值注入 lisp 全局环境；Knot 常量表达式在需要时被翻译成等价 lisp 形式求值，
     所以 `const Sum2 = N + Doubled` 这类折叠和 `comptime` 用的是同一套语义。
2. **untyped 常量靠"pin"落地**
   类型检查给每个表达式记一个自然类型（可能是 untyped），消费点调用 `Pin(expr, target)`：
   untyped int → int64/float64、untyped float → float64 时，把该节点及其子树整体标成目标类型。
   解释器在求值每个节点后查这张表做一次 `Coerce`（`KnKind.Int ↔ KnKind.Float`），于是隐式转换只在正确的位置发生。
3. **两遍式可见性**：private 按包判定，`_currentPackage` 贯穿检查过程；class 的属性/方法同样按声明所在包判定。
4. **错误可定位**：每个 token 带 `File:Line:Col`，lisp 错误会挂在 `comptime` 的位置上：

   ```
   examples/comptime.knot:23:22: error: comptime expressions must produce int64, float64, string, bool or nil; got ("name" "level")
   ```
5. **限额**：编译期有步数预算 + 递归深度；运行期有步数预算（默认 5000 万）+ 调用深度（1 万），
   编译不会因为一段死循环 lisp 卡死。
6. **报错之后继续分析（error recovery）**：重复声明是**一个**错误，不是让后面全线崩塌的理由。
   被重复的那份声明拿不到名字（`_result.Functions` / `Classes` / `Globals` 里仍然是**第一份**，
   于是"调用/引用解析到先声明的那一个"），但它**照样被检查**：函数体和全局初始化器进
   `_shadowFunctions` / `_shadowGlobals` 排着队被检查，所以里面的类型错误仍然会报出来、
   局部变量的符号/悬停/跳转也都还在；重复的 `class` 则把成员**合并**进第一份建的那个 `ClassInfo`
   （槽位从第一份的 `info.Fields.Count` 接着编，不会撞车），于是 `b.y`、`Box{x: 1, y: 2}`
   这些写法不会变成"没有这个属性"的幻影错误。解析层同理：重复的 `index` 声明、重复的
   `get`/`set`、`;` 和函数体混写——以前会 `Fail` 掉整个 class（连带下面的代码一起没类型），
   现在只报诊断、保留先写的那个访问器，把声明读完。
   代价要说清楚：被合并的类在运行期语义上并不"正确"（程序本来就编不过），这么做只是为了
   **编辑器的可用性**——语义着色、hover、F12 都走同一张符号表，一份声明被丢掉，它那一整片
   就全变灰了。

---

## 测试

```
tests/cases/<name>.knot        必须退出码 0，stdout 精确等于 <name>.out，stderr 为空
tests/cases/<name>.warn        （可选）用例照常跑，但 stderr 必须包含这里的每一行（warning）
tests/cases/<目录>/<name>.knot  子目录里的用例：给自己的模块夹具（knot.mod 等）用
tests/cases/<name>.files     多文件用例：逐行列出要传给 knot 的文件（相对仓库根）
tests/errors/<name>.knot       必须失败，且 <name>.err 的每一行都要出现在输出里
                               （以 `!` 开头的一行表示"不许出现"：用来钉死错误恢复，见
                               err_duplicate_recovery —— 重复声明只报一条，不许连带幻影错误）
tests/errors/<name>.files    同上，用于多文件错误用例
（`.out` 要重生成：`knot run <用例>` 的输出就是它）
```

现覆盖：算术/溢出/整除/字符串比较、类与引用语义/零值/nil、`List[T]`/`Map[K,V]`（字面量、下标、
`len/append/has/delete/keys/values`、引用语义与 nil 行为）、泛型（泛型类/方法/函数单态化、
递归泛型、实例上限）、按实例重跑 comptime 的类型特化、`T: bound` / `where (...)` 约束与声明级条件编译、
循环控制流、递归与相互递归、lisp 引擎扩展（eval/read、列表/数学/format、编译期尾调用、
语句位置 comptime）、comptime 常量与常量折叠、`if comptime` 分支裁剪（含"死分支里有非法代码"）、
编译期反射、untyped 常量、多文件与可见性、`Nullable[T]` + `?.`/`??` + 提升算术、`for range`、
`Tuple` 与多返回值、**属性与索引器**（自动/计算、`this`/`value`、`index(…)`）、**trait**（`trait`/`impl`、
默认方法、`T: Shape` 约束、泛型类实现泛型 trait、`T: Iterator[int64]` 约束、`impl Iterator[T]` 扩展方法）、
**惰性迭代器管线**（`std/iter`：`Where`/`Select`/`Take`/`Fold`… 与 `AsIter()`）、
**符号表**（`knot symbols`）与**解析错误恢复**（一次报多个错）、
**包与模块**（`package` 子句、`knot.mod`、`import`、包级可见性、跨包泛型与反射、未使用 import 警告），
以及 124 个错误/诊断用例（`knot-tests` 一共 192 个用例）。

`knot-tests --suite c` 把同一批"运行"用例再走一遍 **C++ 后端**（`knot build` → g++ → 原生 exe），
stdout 必须和同一个 `.out` 逐字节相等：当前 64/64（`.mode` 的 dump 用例不适用，会跳过；
`.cskip` 可以用来标一个后端暂时做不了的用例——现在没有用例需要它了）。
`--suite stress` 是同一批用例在 `--gc` + `KNOT_GC_STRESS=1` 下再跑一遍，一样 64/64。

`knot-tests --suite gc` 是收集器自己的断言：不加/加 `--gc` 的两次构建**输出必须相同**，`--gc` 的
**峰值工作集小 5 倍以上**（本机 264.8 MiB → 8.0 MiB，33×），收集器要自报收集次数与归还字节，
而 `KNOT_GC_STRESS=1`（每次分配都收集）的输出与原版一致、收集次数远多于普通模式。

### 差分测试：解释器 vs C++ 后端

`tests/test-differential.ps1` 不需要人想用例。它按种子生成随机程序（`knot gen <seed>`），把**同一个
程序**分别走解释器和 C++ 后端，然后比对三件东西：

- stdout **逐字节**；
- 退出码（0 / 1 运行错误 / 2 panic）；
- stderr 的第一条消息，**含 `文件:行:列`**（两边的路径写法不同，只比路径之后的部分）。

生成器是**类型导向**的：它带着一张"当前作用域里有哪些变量、各是什么类型"的表，只写上下文要的那个
类型的表达式，所以绝大多数种子产出的程序能编译（80/80）。编不过的种子被计数后跳过——那不是 bug。
两边结果不一致才是：那是其中一边有 bug，脚本会把程序、它生成的 C++ 和复现命令都留在工作目录里。

覆盖的形状：标量算术（含 `int64` 溢出、`int32` 环绕、`float64` 打印）、字符串（含多字节 UTF-8）、
`List`/`Map`（字面量、下标读写、`append`、`has`、排序迭代）、`for` 三段式与 `for range`（List /
Map / string / 计数 / `int32` 计数）、闭包（捕获局部、闭包调用）、`class`/字段/方法、`trait` + `is`、
泛型（含带函数类型参数的泛型与泛型体里的闭包）、`panic`。

```powershell
.\tests\test-differential.ps1                    # 40 个种子（1..40）
.\tests\test-differential.ps1 -Seeds 200         # 跑更多
.\tests\test-differential.ps1 -Start 500 -Seeds 100 -Verbose
```

它第一次跑起来就抓到一个真的不一致：Windows 上原生 exe 的 stdout 是文本模式，`\n` 被翻译成 `\r\n`，
解释器写的是 `\n`。现在运行时在 `main` 开头把 stdout 切成二进制模式（Go 在 Windows 上也不翻译），
两边逐字节相同。

---

## 语言服务器（LSP）

`knot-lsp.exe` 就是一个 LSP 服务器（stdin/stdout，`Content-Length` 帧），零第三方依赖
（`System.Text.Json` 是 .NET 自带的，除此之外什么都没用）。它是独立的程序，不是
`knot lsp` 子命令——这样编译器 CLI 不必背 JSON 库和 LSP 循环：

```powershell
.\lsp\bin\Debug\net10.0\knot-lsp.exe       # 编辑器启动它，而不是人手动跑
.\tests\test-lsp.ps1                       # 脚本化驱动一次完整会话，138 条断言
$env:KNOT_LSP = 'lsp\bin\Release\net10.0\win-x64\publish\knot-lsp.exe'; .\tests\test-lsp.ps1   # 测原生版
```

**支持的能力（Stage 1 + Stage 2 + 包与编辑器体验）**：

| 能力 | 说明 |
|---|---|
| **诊断** | 打开/修改即编译整个程序，`publishDiagnostics` 推送；修好后推空数组清掉波浪线。**range 覆盖整个出错的构造**：`comptime (…)` 整段、`p.shapes.hidden` 整个成员访问、`secret: 2` 整个初始化器、`"not an int64"` 整个字面量——由解析树里"从诊断位置开始的最紧凑节点"决定（`NodeSpans`），声明级诊断（重复声明、`missing return` 等）只标到声明的**头一行**，声明类错误报在名字上；既没有节点也没有名字时，退回"那个位置上的标识符"长度 |
| **hover** | 光标处的名字 → 符号名、类型、种类、所在容器、声明行（markdown）。**用到模板的地方显示实例，不是模板**：`Add(2, 3)` 是 `Add : func(a int64, b int64) int64`，下面再一行 `instantiated as \`Add[int64]\` from \`Add : func[T](a T, b T) T\``（类型实参写没写、是推出来的都一样）；`Box{v: 21}` 是 `class Box[int64]`；`b.v` 是 `v : int64`（`property in Box[int64]`）；`b.Get()` 是 `Get : func() int64` / `the template is \`Get : func[T]() T\``。声明处本身照旧显示模板。**没有声明的名字也有说明**：关键字（`class`/`func`/`impl`…）、内置函数（签名 + 作用）、内置类型（`int64 : 64-bit signed integer` 之类）——它们不在符号表里，所以从 `LanguageSurface` 表查（光标必须**落在词上**：停在 `Map[U]` 的 `[` 上不算，否则会被答成同名的内置类型 `Map`） |
| **跳转定义** | F12，可跨文件、跨包跳（`uri` + range）：`shapes.Point` 直接跳到那个包里的类声明 |
| **补全** | 内置函数（`print`/`println`/`len`/`append`/`has`/`delete`/`keys`/`values`/`str`，detail 就是签名）与 22 个关键字、8 个内置类型名；`p.` / `p?.` 之后只给接收者的成员（属性含 `auto/computed` 与 `get,set` 标记、方法、`Nullable` 的 `HasValue`/`Value`、元组的 `Item1`/具名元素；**模板方法的 detail 带上接收者给出的类型实参**：`b.` 是 `Map — func[U](f func(int64) U) U`，`xs.` 是 `Map — func[U](f func(int64) U) List[U]`）；`shapes.` 之后给导入包的 `public` 声明；其它位置给局部变量/参数（只列出声明在光标之前的）、导入的包名、全局、函数、class、内建类型名、关键字 |
| **找引用** | `Shift+F12`：声明 + 所有使用处（`context.includeDeclaration` 决定是否含声明），跨文件 |
| **重命名** | `F2`：声明 + 所有使用处，返回 `WorkspaceEdit`；`prepareRename` 给出光标下那个标识符的 range/占位符；关键字和内建类型名会被拒绝并说明原因 |
| **代码折叠** | class/函数/`if`/`for` 的 `{}` 块，以及跨行的 `/* */` 注释（按**文本**扫描，所以半成品文件照样能折叠） |
| **语义着色** | `semanticTokens/full`：符号表直接变成 token 流——包名/类/方法/属性/函数/变量/类型参数各一种颜色，声明还带 `declaration`/`definition` 修饰，常量带 `readonly`。**关键字（token 类型 7）、内置类型名、内置函数名**也发 token（它们没有声明、不在符号表里，所以由词法器认出来），字符串/数字/注释仍交给 TextMate 语法 |
| **快速修复** | `codeAction`（`quickfix`）三种：跨包调私有 → **Make 'X' public**（改到声明所在文件）；`undefined: colours` → **Import package "app/colours"**（按目录名找包，插在 import 之后）；未使用 import → **Remove unused import**（删整行） |
| **包的支持** | `package` / `import` 关键字和包名有语法高亮；hover 包名（`shapes` 或 import 路径）显示包名、导入路径、文件数与 `package` 子句所在行；F12 跳到那个包的 `package` 子句；`import "` 里补全本模块的包路径 |
| **文档大纲** | class → 属性/方法，函数/方法 → 参数/局部变量（`DocumentSymbol` 树） |
| **文档同步** | `textDocumentSync = 1`（全量），开放缓冲区优先于磁盘文件 |

**用法**（VS Code）：`editors/vscode/` 里有一个零依赖的最小客户端（手写 JSON-RPC + 语法高亮），
把它拷到 `%USERPROFILE%\.vscode\extensions\knot.knot-0.1.0\` 再重启 VS Code 即可；
默认从工作区往上找 `lsp\bin\<config>\<tfm>\...\knot-lsp.exe`，**Release（原生）优先，Debug 兜底**，
也可以在设置里用 `knot.path` 直接指定某个 exe。

设计要点：

- **编译一次拿全部**：`Driver.Compile(内存里的源码) → Compilation{ 诊断, 未展开 AST, 展开后 AST, CheckResult }`。
  CLI 和 LSP 走的是**同一条**编译路径（`Driver.CompileAndRun` 只是它的薄包装），所以编辑器看到的东西
  和编译结果不会不一致。
- **每次改动全量重编**：Knot 文件很小（毫秒级）；而且 `CheckResult.Types` 是按节点身份建的字典，
  节点是每次解析新造的，所以"从头编译"才是自然模型，不做增量。
- **stdout 只跑协议**：服务器用 `CompileOptions.Silent()`（`Out`/`Err` 都是 `TextWriter.Null`），
  程序的 `print` 和 `--dump-*` 永远不会污染 JSON-RPC 流。
- **服务端不会崩**：未知 method 回 `-32601`（通知则忽略）；任何 handler 异常回 `-32603` 并记到 stderr；
  编译异常也只是标记"没有编译结果"，继续服务。
- **位置换算**：LSP 是 0 基、我们内部是 1 基 + 0 基 offset，`LineIndex` 用一个按行起点索引做换算；
  **列号都是 UTF-16 code unit**，所以不需要任何编码转换。
- **工作区 / 程序范围**：`initialize` 的 `rootUri` 只用于兜底，真正决定"编译哪些文件"的是
  `initializationOptions.scope`（VS Code 里是设置项 `knot.scope`），三档：
  `"package"`（默认，= 当前文件所在**目录**，和命令行"一个目录一个包"完全一致，其余包由 `import`
  拉进来）、`"folder"`（整个工作区算一个程序，方便把散落的单文件样例放在一起）、
  `"file"`（只听当前这一个文件，连邻居都不看）。
  为什么需要 `"file"`：目录里放着一堆互不相干的样例时，按包编译会把它们的同名 `class` 判成
  **重复声明**，于是"打开一个没改过的文件却满屏报红"。这不是编译器的 bug——一个目录就是一个包，
  命令行 `knot x.knot` 只编译那一个文件，而编辑器替你编译了整个目录；要么把样例分目录放，
  要么把 `knot.scope` 切成 `"file"`。
- **跨包定位**：被 import 进来的文件用**相对模块根**的路径报告（命令行 golden 才可移植），
  所以服务器把每个路径先按模块根解析成绝对路径，再变 URI / 和文档路径比较——否则
  `shapes/point.knot` 会被当成"相对进程当前目录"。
- **脚本化测试**：`tests/test-lsp.ps1` 把一整段会话写进文件，用 `Content-Length` 帧喂给服务器，
  再解析 stdout 的每条消息做断言（`tests/lsp/main.knot` 是夹具）。注意这里用**文件重定向**而不是管道：
  客户端"先写完整个会话再读回复"会在服务端输出填满管道时死锁。
- **补全分两种语境**：光标前一个字符是 `.` → 只能给成员，接收者类型来自"结束位置正好在点号上的
  最内层节点"（靠 `Node.End`）；如果那条语句还没解析成（`x := p.` 打完点号就该出补全），退化成
  从文本里往前扫出标识符、按名字找作用域内符号。其它位置 → 作用域内的名字 + 类型 + 关键字。
- **引用/重命名靠符号表**：`NameOccurrence` 在检查时就把"用"链到了 `Symbol`，所以找引用只是把
  `Symbol.Declaration + References` 翻译成 `Location[]`。两个坑：**单态化实例会用同一个源码位置
  反复检查**（同一位置被记多次），所以位置要按 `(文件, offset)` 去重；**方法接收者类型**
  `func (p Point) Sum()` 以前不算"使用"，Stage 2 把它补记成一个 `Point` 的引用，于是 F12/找引用/重命名
  在接收者类型上也生效。
- **语义着色的图例是协议的一部分**：客户端和服务端各写一遍同一张 token 类型表（`namespace` /
  `class` / `method` / `property` / `function` / `variable` / `typeParameter`），顺序必须一致——所以
  图例随 `initialize` 一起发过去，客户端按它建 `SemanticTokensLegend`。**同一位置只能出一个 token**
  （单态化副本会把同一位置记多次），所以按 `(行, 列)` 去重；未解析的名字干脆不出 token，让语法高亮兜底。
- **快速修复只做错误消息要求的那件事**：从诊断文本里取出名字（`imported package 'X'`、
  `undefined: X`、`is private to package`），再配合符号表定位——"改成 public"要改的是**声明所在的文件**
  （通常是另一个包），所以 edit 落在那边的 URI 上；`private ` 存在就替换、只有默认可见才插入 `public `。
- **折叠是纯文本扫描**：不依赖 AST，所以写了一半、有语法错的文件也能折叠；字符串和注释被跳过，
  `{` 的配对就是读者心里的"块"。代价是没有区域标题，也不需要。

---

## 路线图

已经跑通：v1 语言子集 + `List[T]`/`Map[K, V]` + 泛型（单态化）+ Lisp 引擎 + comptime
（含按实例特化）+ 编译期反射 + 解释器 + CLI + 测试 + 语言服务器（LSP Stage 1/2）
+ **包与模块**（`package` / `knot.mod` / `import`）+ **C 后端**（`knot build` → 原生 exe，
`--gc` 自带精确 mark-sweep 收集器，闭包 C3 与解释器逐字节一致）
+ **trait 泛型化**（泛型 impl、`T: Iterator[int64]` 约束、`impl Iterator[T]` 扩展方法）
+ **`std/iter` 惰性迭代器管线**（Rust 的 `Iterator` 模型，整条链单态化）。

**包与模块（已落地，Go 风格）**：

- **P1 ✅**：`package` 子句 + `knot.mod`（`module app`）+ 模块根发现 + 可见性从文件级改成**包级**
  + `--dump-packages`（打印包列表与加载顺序）。
- **P2 ✅**：`import "app/shapes"`（含别名与 `import ( ... )` 分组）+ 包名限定名（`shapes.Point`、
  `shapes.Distance(...)`、`shapes.Limit`）+ 跨包只认 `public` + 循环导入检测 + 未使用 import 只提示。
- **P3 ✅**：跨包泛型（`shapes.Box[int64]` / `shapes.Wrap[string](...)`）在**声明它的包**里实例化；
  comptime 反射能查包（`(packages)`、`(classes-of "pkg")`、`(package-of "X")`）。
- **P4 ✅**：LSP 跟着 import 走——跨包跳转定义、`shapes.` 的包成员补全、模块相对路径解析。
- **P5 ✅**：`examples/packages/` 示例 + 本文档。

**泛型三阶段（已全部落地）**：

- **Phase A ✅**：内置 `List[T]` / `Map[K, V]`——类型实参、字面量、下标、内建函数、
  引用语义与 nil；解释器里它们是两种 `KnKind`。这一阶段**完全不碰 comptime**。
- **Phase B ✅**：自定义泛型 `class Box[T]` / 泛型函数，**单态化**（按实例深拷贝未展开的 AST →
  起名 `Box[int64]` → 独立类型检查 → 实例上限 200）。没有 interface/约束，所以泛型体只能按实例
  检查（C++ 模板式），错误带 `in instantiation Box[Point].Sum` 上下文。
- **Phase C ✅**：实例化时**重跑 comptime**，把类型实参绑进 lisp 子环境（`T` = `"int64"`），
  于是 `if comptime (= T "int64") { ... }` 按类型特化。
- **W ✅**：约束——内联 `T: numeric?`（Rust 的 `T: Bound`，值就是 lisp 过程名）+ `where (...)`（一个
  lisp 形式，看得见全部类型参数），两者 AND；非泛型声明上的 `where` = 声明级条件编译
  （声明被整段丢弃并从反射视图移除）。

明确**跳过**：类型集合约束 `[T int64 | float64]`（`T: bound` + `where` + lisp 库 `define` 已覆盖其表达力，
且我们的单态化不需要约束提供"能力"）。

**LSP**：Stage 1 ✅（诊断、hover、跳转定义、文档大纲）→ Stage 2 ✅（补全、找引用、重命名、
代码折叠）→ Stage 3 ✅（`semanticTokens` 语义着色、`codeAction` 快速修复）→ 还差：`SignatureHelp`、
`comptime` 失败时降级成警告、`Diagnostic.Context` 结构化成 `relatedInformation`。

**属性（property，C# 自动属性语义，取代字段）**：

- **P1 ✅**：`public x int64` = 自动属性（后台值由编译器管）；`{ get; set; }` / `{ get; }` 显式写法；
  `{ get { … } set { … } }` 计算属性（合成隐藏方法 `x__get` / `x__set`）；`this` / `value` 上下文名字；
  只读/只写/混用/重名等 10 种报错；类字面量可以设计算属性（调 setter）；反射 `(fields …)` 只列自动属性；
  编辑器里属性是大纲 kind 7 / 补全 kind 10（detail 带 `auto/computed` 与 `get,set`）。
- **P2 ✅**：索引器 `public index(i int64) int64 { get … set … }`（含多参数 `index(row, col)`），`g[i]` 读/写/`+=`/`++`，只读/只写/元数/类型/重复 六种报错。
- **P3 待做**：反射新增 `(properties …)` / `(property-kind …)`；`get; private set;` 之类的访问器级可见性。

**trait（Rust 风格，静态那半）**：

- **T1+T2 ✅**：`trait Shape { func area() float64; func name() string { … } }`（签名 + 默认实现）、
  `impl Shape for Circle { func area() float64 { … } }`、`T: Shape` 约束（**按名字解析**：是 trait 就是
  trait 门，否则还是 `T: numeric?` 那种 lisp 谓词）。实现里的 `this` 是隐式接收者（和访问器同一机制），
  impl 方法进 `ClassInfo.Methods`，所以解释器一行没改。只有 class 能 impl，一个类一个 trait 只 impl 一次。
  反射：`(traits)`、`(traits "Square")`、`(implements? "Rect" "Shape")`、`(trait-methods "Shape")`。
  **`implements?` 回答两处**：`comptime (…)` 里问的是**声明快照**（那时还没有类型表），
  `where` 子句里问的是**检查器的 impl 表**——所以 `where (implements? T "Shape")` 和 `T: Shape`
  是同一件事，答不出来时（名字不在表里）才回落到快照。
- **T3 ✅ 动态分派**：trait 现在**也是类型**——变量/参数/返回值/属性/容器元素都能写 `Show`，
  哪个实现跑由值的**实际类**在运行期决定：

  ```knot
  var s Show = Dog{n: "fido"}                 // 类 → trait 的隐式转换（编译期查 impl）
  var zoo List[Show] = List[Show]{Dog{n: "a"}, Cat{n: "b"}}   // 异构容器
  func describe(s Show) string { return s.show() }
  func makeAnimal(k: int64) Show { … }        // trait 当返回值
  println(s?.show())                          // 有 nil 语义：零值是 nil，'?.' / '==' 都能用
  println(s == d)                             // trait 值和它背后那个类对象是同一个引用
  println(twice[Show](s))                     // trait 还能当类型实参
  ```

  **解释器一行没改**：调用路径本来就是 `obj.Class.Methods[name]`，也就是按运行期类找方法，
  vtable 不需要。检查器侧的四件事：`Types.cs` 加 `TypeKind.Trait`（复用 `ClassName` 存 trait 名，
  `IsReference` 也包含它，于是 nil / `?.` / `Nullable[T]` 拒绝都自然成立）；`ResolveType` 认得
  trait 名（含 `shapes.Show` 这种跨包限定名 + private 检查）；`Pin` 里加"类 → 实现的 trait"这条
  隐式转换（不满足时报 `class 'Rock' does not implement trait 'Show'`）；`CheckMethodCall` /
  `CheckSelector` 在 receiver 是 trait 时按 **trait 的方法表**解析（所以只有 trait 承诺过的方法
  可见：`s.bark()` 报 `trait 'Show' has no method 'bark'`，`s.n` 报 `has no property`）。

  连带改的：trait 的**名字要早于 class 收集**（`CollectTraitNames` + `CollectTraits` 两遍，
  否则 `public pet Show` 这种属性类型会因为 trait 还没登记而报"未知类型"）；LSP 里 hover trait 名
  显示 `Show : Show`、trait 类型变量 `s : Show`、F12 落到 trait 声明、`s.` 只补全 trait 的方法。
- **T3.1 ✅ 显式向上转型 + 跨包 trait 约束**：隐式转型（赋值/传参/字段/字面量）一直都在，缺的是
  "把一个表达式就地转成 trait 类型"——所以有了 `Show(a)`：

  ```knot
  xs := List[Show]{Show(a), Show(b)}      // 异构 List 的元素就地转型（原来写不出来）
  it := Iterator[int64](c)                // 泛型 trait 的实例化
  Show(v)                                 // v 已经是 Show：恒等，只是把类型写出来
  ```

  值一点没变（类本来就是它的 trait），变的只是程序认识它的类型——所以两个后端都只做一次 cast：
  解释器 `EvalCall` 第一个分支 `if (call.IsConversion) return Eval(call.Args[0], env)`，C 后端
  `CallText` 同样一行 `((KnTrait*)expr)`。`CallExpr.IsConversion` 由检查器在
  `CheckTraitConversion` 里置位（它同时在 `NormalizeExplicitTypeArgs` 里把 `Iterator[int64]`
  的方括号收成类型实参）。错误：`cannot convert class 'Rock' to trait 'Show'`、`only a class can
  implement a trait`、`conversion to trait 'Show' takes exactly one argument`。

  约束也跟着修了：`T: shapes.Show`（跨包 trait）以前 **parse 就挂**（bound 只吃一个标识符），
  而且 `TraitBound` 用 `LocalRef` 只查本包、跨包时掉进 lisp 谓词分支报 `unknown constraint 'Show':
  no lisp procedure with that name`。现在 bound 允许点号名、按**写约束的那个文件**的 import 解析，
  文案也改成 `it is neither a trait nor a lisp procedure`。裸模板名 `T: Iterator` 仍报
  `'Iterator' is a generic trait: a constraint can only name a trait that takes no type arguments`，
  但写实例 `T: Iterator[int64]` 已经可以当约束，按 impl 表查。
- **T4 已做**：泛型类实现泛型 trait（`impl Iterator[T] for WrapIter[T]`，impl 的类型参数由接收者
  给出，随类实例化一起单态化）；**扩展方法** `impl Iterator[T] { public func Where[I](this I, …) }`
  ——不写 `for` 就是"给这个 trait 的每个实现加方法"，`this I` 由接收者的**具体静态类型**填，
  于是整条链单态化、无虚分派（`std/iter` 的算子全在这一层；见「扩展方法」与「`std/iter`」两节）。
  **T4 待做**：显式 `impl[T] Show for Box[T]` 写法、blanket impl
  （`impl Show for T`，孤儿规则得定"只能在声明 trait 的包里写"）、`impl Show for List[T]`；
  **T5 待做**：supertrait、关联类型、trait 要求属性/索引器。

其它待办（按价值排序）：

1. `for comptime (...)`：编译期展开循环 / 生成代码（需要让 lisp 能反向产出 AST，即宏）。
2. 字节码 VM 替换解释器（保持同一份 AST，现有 .out 用例即验收基准）。
3. 语言扩展：`switch`、可变参数、高阶泛型（`Map[T, U](xs, f)`——函数值 C1、闭包 C2 已经就位）。
4. `where` 也支持 `var`/`const`；声明级 `where` 连带丢弃同类的全部方法。
5. 增量编译 / 缓存编译期结果（实例化缓存 key 已经是 `Box[int64]`，可以持久化）。
6. C 后端还没跟上的：泛型函数当值、方法当值（`p.Sum`）；`--gc` 之外的精确内存回收。
7. 包的加强（都还没做）：`comptime` 反射按"当前包视角"过滤（现在是整个程序 + 显式包名查询）、
   外部模块（`knot.mod` 里写依赖路径）、`import . "pkg"` 点导入、`knot.mod` 的版本/工具链字段。
