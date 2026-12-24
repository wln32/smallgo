# SmallGo �?带编译期 Lisp 求值的 Go 子集编译�?
SmallGo 是一�?Go 风格的极小子集语言，只�?4 个标量类型（`int64`、`float64`、`bool`、`string`）加 `class`�?并且内嵌了一�?*零依赖的 Lisp 引擎**，用来做**编译期求�?*（`comptime`）�?
亮点�?`if comptime (...)`：条件在编译期求值，**未被选中的分支会在类型检查之前被整段删除**�?所以那段代码根本不需要合法、不需要类型正确、甚至可以引用不存在的类�?
```go
if comptime (class? "Debugger") {
    d := Debugger{}      // 只有存在 Debugger 类时才会被编�?    println(d.enabled)
} else {
    println("这段永远不会被编译：" + 1 / "no")
}
```

零第三方依赖（只�?.NET BCL）。当前后端是树遍历解释器，语义先固定下来，字节码 VM 留在后面�?
---

## 快速开�?
```powershell
dotnet build                               # 产物: bin\Debug\net10.0\smallgo.exe
.\bin\Debug\net10.0\smallgo.exe run examples\hello.sg
.\bin\Debug\net10.0\smallgo.exe run examples\multifile\main.sg examples\multifile\shapes.sg
.\tests\run-tests.ps1                      # 30 个用�?```

CLI�?
```
smallgo run    <files...> [options]      编译并运行（需�?func main()�?smallgo check  <files...> [options]      只编�?smallgo ast    <files...>                打印 AST
smallgo types  <files...>                打印 AST + 每个表达式的解析类型
smallgo tokens <file>                    打印 token �?smallgo lisp   <expr> [--program <files...>]   直接跑一�?lisp（可加载程序的编译期反射�?smallgo version | help

选项�?  --dump-ast / --dump-types / --dump-tokens
  --trace-comptime         显示 comptime �?(print ...) 的输�?  --allow-file-read        允许 comptime 代码调用 (read-file "path")（默认禁用）
  --max-comptime-steps N   编译期步数预算（默认 2000000�?  --max-steps N            运行期步数预算（默认 50000000�?```

示例�?
```powershell
smallgo lisp "(string-append \"a\" (number->string (* 3 4)))"   # "a12"
smallgo lisp --program examples\comptime.sg "(fields \"Config\")" # ("name" "level")
smallgo types examples\config.sg      # 可以看到被删除的分支已经不在 AST �?```

---

## 语言参�?v1

### 词法

- 源码 UTF-8（识�?BOM）。标识符遵循 Unicode 字母/数字规则�?- 实现�?Go �?*自动分号插入**：行尾是标识符、字面量、`return`/`break`/`continue`、`)`、`}`、`++`、`--` 时补分号�?  因此 `} else` 必须写在同一行（写成两行会给出明确报错）�?- 注释 `//`、`/* */`�?- 字面量：`123`、`0x1F`、`0b1010`、`0o17`、`1_000`、`1.5`、`1e9`、`"转义"`、`` `原始串` ``�?- **没有** `[]`（切�?数组）、`&`/`|`/`^`/`<<` 等位运算——遇到会直接报错说明不支持�?
### 类型

| 类型 | 零�?| 说明 |
|---|---|---|
| `int64` | `0` | 补码，溢出回绕；`/` 向零截断；除零是运行时错�?|
| `float64` | `0.0` | IEEE-754；`+ - * /`，无 `%` |
| `bool` | `false` | `&& || !`，短路求�?|
| `string` | `""` | 不可变，`+` 拼接，`== != < <= > >=` 按字典序（ordinal�?|
| `class` | `nil` | **引用语义**，变量只持有引用 |

- 没有隐式数值转换，`int64 + float64` 报错；转换必须显式：`int64(x)`、`float64(x)`（float→int 截断）�?- `string(x)` 只在 `x` 已是 string 时可用；要把任意标量变字符串用内�?`str(x)`�?- **untyped 常量**：字面量�?`comptime` 结果�?未定�?的，在使用点适配目标类型�?
  ```go
  var f float64 = 1        // ok�? �?float64 上下文里
  var i int64   = 1.5      // 报错: cannot use untyped float constant as int64
  x := 1                   // 默认 int64
  const N = 5              // 仍是 untyped，所�?case 的第一行把它用�?float64 也合�?  ```

### 声明与可见�?
```go
public class Point {          // 字段逐行�?    public x int64
    private cache bool
}

public func (p Point) Sum() int64 { ... }   // 方法：Go 风格接收者，接收者是引用
private func helper(a int64) {}             // 普通函�?public const Limit = comptime (* 8 8)
var counter int64                           // 顶层变量
```

- 可见性只�?`public` / `private` 两个关键字，**默认 private**�?- **private = 文件级私�?*：只能在声明它的那个文件里访问；`public` 处处可用�?  这对顶层函数/�?变量/常量以及 class 的字段、方法都成立�?- 顶层声明**必须先用后声�?*（按源码顺序初始化）；引用写在后面的全局会报错�?- 入口�?`func main()`，无参数、无返回值�?- 名字全局唯一（没有包、没�?import）�?
### 语句

```go
var x int64 = 1          // 可省类型或省初�?const K = 3              // 必须有�?y := 2                   // := 只支持单名字
x = 5                    // = += -= *= /=
x++                      // ++ --
if cond { } else if c2 { } else { }
for { }                          // 无限循环
for cond { }                     // while
for i := 0; i < n; i++ { }       // 三句形式
return [expr]
break
continue
{ ... }                          // 块，引入作用�?```

语句级表达式只能是函�?方法调用（和 Go 一致）�?
> ⚠️ `if` / `for` 的头部里，类字面量必须加括号：`if (Point{x:1}).x > 0 { ... }`（Go 的同款规则）�?
### class 语义

```go
class Node {
    public value int64
    public next Node
}

a := Node{value: 1}         // 命名�?b := Node{1, nil}           // 位置式（未给的字段取类型零值）
c := a                      // c �?a 是同一个对�?c.value = 99                // a.value 也是 99
var d Node                  // 零值是 nil
if d == nil { }             // class 只能和同类或 nil 比较�?=/!= �?引用同一�?
println(d.value)            // 运行时错�? nil pointer dereference: cannot read field 'value' of a nil Node
```

方法接收者永远是引用（没�?值接收�?vs 指针接收�?这层复杂度）�?
### 内建函数

| 名称 | 说明 |
|---|---|
| `print(v...)` | 拼接输出，无分隔无换�?|
| `println(v...)` | 空格分隔 + 换行 |
| `len(s)` | 字符串字节长�?�?`int64` |
| `str(v)` | 任意标量 �?`string` |
| `int64(x)` `float64(x)` `string(x)` `bool(x)` | 类型转换 |

### v1 明确不做

切片/数组/map、interface、泛型、goroutine/channel、`defer`/`panic`/`recover`、`switch`、`goto`�?多返回值、闭�?函数值、可变参数、包�?import、继�?嵌入、`range`、方法值、`type` 别名�?
---

## comptime：内�?Lisp 引擎

### 两种语法形式

```go
// 1) 表达式位置：求值成一个常量（int64 / float64 / string / bool / nil�?const N = comptime (+ 2 3)                 // 5
var limit int64 = comptime (* 8 8)         // 64
println(comptime (string-append "v" (number->string N)))

// 2) 语句位置：编译期副作用（定义 lisp 函数、日志、断言），值被丢弃
comptime (define (dbl x) (* x 2))          // 给后面的 comptime 定义一�?lisp 帮手
comptime (assert (= V 42) "V must be 42")  // 失败就是编译错误
comptime (print "building...")             // 配合 --trace-comptime 输出�?stderr

// 3) 条件位置：只编译被选中的分�?if comptime (cond ((= N 5) #t) (else #f)) {
    println("N is 5")
}
```

- `comptime` 后面**必须**跟一�?`(`，括号里的内容按 lisp 语法读取（`comptime` �?`(` 之间可以有空白和注释）�?  Lisp 原文由词法器按括号配平抓取（正确处理 lisp 字符串与 `;` 注释），再交�?lisp reader�?- lisp 的值类型：`nil()/bool/int64/float64/string/symbol/pair/closure/builtin`�?  只有�?5 种（`nil` 包含在内）能跨界回到 SmallGo；返回列表或函数会报
  `comptime expressions must produce int64, float64, string, bool or nil; got (1 2 3)`�?  要传字符串出去就�?`string-join` / `format` 压成字符串�?- `if comptime` 的条件必须是 `#t` �?`#f`；展开器把整个 `if` 替换成被选中的分支（`else if` 链逐个处理），
  未选中的分支在类型检查前就消失了�?- `comptime (...) && runtimeCond` 这种混用是合法的：它会退化成普�?`if`（不再裁剪分支）�?- `for comptime`（编译期展开循环）v1 未做�?
### 求值顺序与常量注入

- 展开阶段�?**parser 之后、类型检查之�?*，单遍按"文件顺序 �?顶层声明顺序 �?声明内前�?执行�?- 每遇到一�?`const`（顶层或函数内），如果它的初值能折叠成常量，就把值注�?lisp 全局环境�?  因此**后声明的 comptime 可以看见前面声明�?SmallGo 常量**�?
  ```go
  const N = comptime (+ 2 3)
  const Doubled = comptime (* N 2)     // 10
  const Sum2 = N + Doubled             // 常量折叠也走同一�?lisp 运算 �?15
  ```

- 每次求值都有步数预算（默认 200 万步）和递归深度上限�?00），超限会变成编译错误而不是卡死�?- **尾调用不消耗栈**：`EvalTail` 把尾位置的闭包调用变成循环，所�?  `(define (sum n acc) (if (= n 0) acc (sum (- n 1) (+ acc n))))` 和具�?`let` 循环可以一直跑到步数预算用完；
  只有**非尾**递归�?400 层深度限制�?
### Lisp 方言

特殊形式：`quote` `'`、`quasiquote` `` ` `` / `unquote` `,` / `unquote-splicing` `,@`�?`if` `cond`（含 `else`）`and` `or` `when` `unless` `begin` `let` `let*` `letrec` `define` `set!` `lambda`
（含 `(a b . rest)` 变参）、具�?`let`�?
- 真值规则是 Scheme 式的�?*只有 `#f` 是假**，`()` 是真�?- `define` 既支�?`(define x 1)` 也支�?`(define (f a b) ...)`；`define` 在函数体里是局部定义�?- 数字字面量同时接�?`#t/#f`、`nil/true/false`�?
内建函数（节选）�?
| 类别 | 函数 |
|---|---|
| 算术 | `+ - * / % quotient remainder modulo abs min max floor ceiling truncate round expt` |
| 数学 | `sqrt exp log sin cos tan`，常�?`pi` |
| 比较 | `= != < <= > >= eq? eqv? equal? not`（`=`/`<` 对字符串也成立） |
| 判定 | `null? pair? list? boolean? symbol? string? number? integer? float? procedure? zero? even? odd?` |
| 列表 | `cons car cdr caar cdar cddr caaar caadr cadar cdaar cdadr cddar cdddr list append reverse length list-ref list-tail member assoc map filter for-each foldl foldr range apply sort find take drop last flatten zip unique` |
| 字符�?| `string-append concat format string-length string-ref substring string-contains? string-index string-prefix? string-suffix? string-split string-join string-repeat string-replace string-upcase string-downcase string-trim string->list list->string string->number number->string symbol->string string->symbol` |
| 转换 | `to-string int float bool` |
| 元编�?| `read`（文�?�?datum）、`eval`（datum �?求值） |
| 环境 | `env`（环境变量，未设置返�?`#f`）、`read-file`�?*默认禁用**，需 `--allow-file-read`�?|
| 其它 | `print display newline error assert` |

注意 `(/ 9 2)` 是整数除法（= 4，和 Go 一致）；要浮点结果�?`(/ 9.0 2)`�?`sort` 取一个比较器：`(sort xs (lambda (a b) (< a b)))`�?`format` 支持 `~a`（display）、`~s`（write，带引号）、`~~`：`(format "~a=~a" "n" 3)` �?`"n=3"`�?`read` + `eval` �?comptime 自己拼代码自己跑：`(eval (list (quote *) 6 7))` �?`42`�?
### 编译期反射（编译期读程序自己�?
反射针对的是**整个程序的声�?*（所有输入文件），不需要类型信息：

| 函数 | 结果 |
|---|---|
| `(classes)` | 类名列表 |
| `(class? "Point")` | 类是否存�?|
| `(fields "Point")` | 字段名列�?|
| `(methods "Point")` | 方法名列�?|
| `(field-type "Point" "x")` | 字段类型名，�?`#f` |
| `(field-types "Point")` | 字段类型名列表（�?`(fields ...)` 一一对应�?|
| `(method-params "Point" "Sum")` | 方法参数类型名列表，�?`#f` |
| `(class-file "Point")` | 类声明所在文�?|
| `(has-field "Point" "x")` / `(has-method "Point" "Sum")` | 布尔 |
| `(method-arity "Point" "Sum")` / `(method-returns ...)` | 参数个数 / 返回类型�?|
| `(functions)` / `(function-arity "f")` | 顶层函数�?/ 参数个数 |
| `(globals)` / `(consts)` | 顶层变量�?/ 常量�?|
| `(source-files)` / `(compiler-version)` | 参与编译的文�?/ 版本�?|

```go
const ShapeCount = comptime (length (classes))
const Summary    = comptime (string-join (fields "Shape") ",")

if comptime (and (has-field "Circle" "radius") (= (field-type "Circle" "radius") "float64")) {
    c := Circle{radius: 2.5}
}
```

---

## 编译器结�?
```
前端    Lexer �?Parser �?AST
              �?编译�? ComptimeExpander  ←→  LispEvaluator (Reader/Env/Eval/Builtins/HostBridge)
              �? comptime 折叠为字面量；if comptime 裁剪分支；const 注入 lisp
语义    Checker：名字解析、类型检查、untyped 常量 pin、可见�?              �? Node �?SgType 类型�?后端    Interpreter：树遍历求值（class 用引用对象表示，nil 就是 nil�?```

```
Program.cs                          CLI
Compiler/Driver.cs                  流水线驱动（读文件→lex→parse→comptime→check→run�?Compiler/Diagnostics/Diagnostics.cs SourcePos / Diagnostic / DiagnosticBag
Compiler/Syntax/Token.cs            token 定义
Compiler/Syntax/Lexer.cs            词法 + ASI + comptime �?lisp 原文抓取
Compiler/Syntax/Ast.cs              AST 节点
Compiler/Syntax/Parser.cs           递归下降 + Pratt 表达�?Compiler/Syntax/AstPrinter.cs       --dump-ast / --dump-types
Compiler/Lisp/Values.cs             lisp 值类型与相等�?Compiler/Lisp/Reader.cs             lisp reader（含 ' ` , ,@ 语法糖）
Compiler/Lisp/Env.cs                词法作用域链
Compiler/Lisp/Evaluator.cs          求值器 + 特殊形式 + 步数/深度限额
Compiler/Lisp/Builtins.cs           内建函数�?Compiler/Lisp/HostBridge.cs         编译期反射接�?+ 反射内建安装
Compiler/Comptime/ComptimeHost.cs   程序声明快照（给反射用）
Compiler/Comptime/ComptimeExpander.cs  comptime 求�?/ 分支裁剪 / const 注入
Compiler/Semantics/Types.cs         SgType
Compiler/Semantics/Symbols.cs       ClassInfo / FuncInfo / VarInfo / CheckResult
Compiler/Semantics/Checker.cs       类型检�?Compiler/Runtime/RuntimeValue.cs    SgValue / SgObject / SgRuntimeError
Compiler/Runtime/Interpreter.cs     解释�?examples/  tests/cases/  tests/errors/  tests/run-tests.ps1
```

### 几个关键设计

1. **AST �?Lisp 的桥是单�?+ 常量折叠**
   - Lisp �?SmallGo：`comptime` 结果只能�?5 种标量值，直接替换成字面量 AST 节点（保留原 SourcePos，报错可定位）�?   - SmallGo �?Lisp：`const` 的值注�?lisp 全局环境；SmallGo 常量表达式在需要时被翻译成等价 lisp 形式求值，
     所�?`const Sum2 = N + Doubled` 这类折叠�?`comptime` 用的是同一套语义�?2. **untyped 常量�?pin"落地**
   类型检查给每个表达式记一个自然类型（可能�?untyped），消费点调�?`Pin(expr, target)`�?   untyped int �?int64/float64、untyped float �?float64 时，把该节点及其子树整体标成目标类型�?   解释器在求值每个节点后查这张表做一�?`Coerce`（`SgInt �?SgFloat`），于是隐式转换只在正确的位置发生�?3. **两遍式可见�?*：private 是文件级的，`_currentFile` 贯穿检查过程；class 字段/方法的私有性也用声明所在文件判定�?4. **错误可定�?*：每�?token �?`File:Line:Col`，lisp 错误会挂�?`comptime` 的位置上�?
   ```
   examples/comptime.sg:23:22: error: comptime expressions must produce int64, float64, string, bool or nil; got ("name" "level")
   ```
5. **限额**：编译期有步数预�?+ 递归深度；运行期有步数预算（默认 5000 万）+ 调用深度�? 万）�?   编译不会因为一段死循环 lisp 卡死�?
---

## 测试

```
tests/cases/<name>.sg        必须退出码 0，stdout 精确等于 <name>.out，stderr 为空
tests/cases/<name>.files     多文件用例：逐行列出要传�?smallgo 的文件（相对仓库根）
tests/errors/<name>.sg       必须失败，且 <name>.err 的每一行都要出现在输出�?tests/errors/<name>.files    同上，用于多文件错误用例
tests/run-tests.ps1          -Update 可用当前编译器重新生�?.out
```

现覆盖：算术/溢出/整除/字符串比较、类与引用语�?零�?nil、循环控制流、递归与相互递归�?comptime 常量与常量折叠、`if comptime` 分支裁剪（含"死分支里有非法代�?）、编译期反射�?untyped 常量、多文件与可见性，以及 14 个错�?诊断用例�?
---

## 路线�?
已经跑通：v1 语言子集 + Lisp 引擎 + comptime + 编译期反�?+ 解释�?+ CLI + 测试�?
下一步（按价值排序）�?
1. `for comptime (...)`：编译期展开循环 / 生成代码（需要让 lisp 能反向产�?AST，即宏）�?2. 字节�?VM 替换解释器（保持同一�?AST，测试用例为验收基准）�?3. 语言扩展：`switch`、切�?map、多返回值、函数值（`lambda` 已经�?lisp 侧的既有能力）�?4. comptime 侧：`(read-file ...)`（默认关闭）、`(go-expr ...)` 之类的代码模板内建�?5. 增量编译 / 缓存编译期结果�?