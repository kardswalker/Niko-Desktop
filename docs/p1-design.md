# P1 详细设计：脚本执行器

> 状态：v1.1（2026-11-29）。v1.0 是给编码会话的设计；v1.1 补充了实现结论（§10）、实现中的小决定与偏差（§11）和验收记录（§8.4）。
> 上位文档：[design.md](design.md)（v0.2）。本文与上位文档冲突时，**P1 范围内以本文为准**，冲突点已在 §1.3 列出并同步回上位文档。

---

## 1. 目标与范围

### 1.1 目标
把现在的“一问一答（一个表情 + 一句话）”改造成**脚本驱动**：模型（以及内置台词库）输出一段结构化脚本，由执行器 Director 逐步演出，包括说话、换表情、走动、转身、小动作、音效、选项分支、等待用户输入。

### 1.2 P1 包含 / 不包含
| 包含 | 不包含（后续阶段） |
|---|---|
| 脚本格式、解析器、校验器 | `compute` 逻辑块、虚拟文件系统、快照（P2） |
| 表达式与 `${}` 插值（引入 Jint，仅表达式模式） | 日记记忆、事件日志、`recall` 等（P3） |
| Director：调度、等待、中断、防护 | 权限网关、确认窗口、B/C 级组件（P4） |
| A 级组件：`say` `face` `move` `turn` `emote` `sound` `wait` `wait_for` `choice` `ask` `if` `repeat` `stop` `close_dialog` `set_session` `remember` `ai_say` | 主动系统、`offer`、触发器（P5） |
| 错误码、降级链（含内联情绪标记） | 流式执行（P6） |
| Brain 输出脚本：Claude 结构化输出、OpenAI 兼容接口 | |
| 内置脚本库（离线台词、自言自语、打招呼） | |
| 能力分档设置、人设格式迁移、调试命令行 | |
| 单元测试项目 | |

### 1.3 与上位文档的差异（已同步回 design.md）
1. **表达式提前到 P1。** 上位文档把表达式放在 P2，但 P1 的 `if`/`when` 离不开它。P1 引入 Jint，**只用于表达式求值**；P2 再加入 `compute` 和虚拟文件系统。这样不用先写一个用完就扔的简易求值器。
2. **`remember` 提前到 P1。** 现在的回复格式里有 `remember` 字段，改成脚本后必须有地方承接。P1 的 `remember` 组件写入现有的 `Memory.Facts`；P3 换成新的记忆系统，组件接口不变。
3. **新增两个表情。** `wtf`（无语）对应 `niko_wtf.png`，`meow`（不小心喵了一声）对应 `niko_upset_meow.png`。

### 1.4 素材盘点结论
- `Graphics/Characters/` 下所有 Niko 图都是 4×4 行走图（每帧 48×64），**没有专门的动作帧**。因此 `emote` 一律用行走帧加位移合成（§5.6）。
- 备用造型（`niko_bulb.png` 抱灯泡、`niko_ladder.png` 等）P1 不使用。其中部分与剧情有关，以后若使用需要单独评估剧透风险。
- `Graphics/Faces/` 现有表情全部可用；`Audio/SE/` 的 `.wav` 都可以作为 `sound` 的候选。

---

## 2. 代码结构

### 2.1 新增与修改的文件
```
NikoDesktop/
├─ Script/
│  ├─ ScriptModel.cs        脚本语法树（record 类型）
│  ├─ ScriptParser.cs       JSON → 语法树 + 诊断
│  ├─ ScriptValidator.cs    限额、档位、来源检查
│  ├─ Diagnostics.cs        诊断结构
│  ├─ Expressions.cs        基于 Jint 的表达式求值 + AST 白名单
│  ├─ Interpolation.cs      ${} 插值
│  ├─ InlineMarkup.cs       内联情绪标记的备用解析
│  ├─ Faces.cs              表情名、别名与同义词表（取代 Brain.Faces）
│  ├─ SchemaBuilder.cs      为 Claude 结构化输出生成 JSON Schema
│  └─ ScriptPrompt.cs       按档位生成“脚本格式说明”
├─ Runtime/
│  ├─ Director.cs           脚本执行器
│  ├─ Stage.cs              IPetStage / IDialogStage 接口
│  ├─ ExecContext.cs        变量、会话、来源、防护计数
│  ├─ StepResult.cs         结果与错误码
│  └─ InteractionNotes.cs   需要告知模型的互动记录
├─ Builtin/
│  ├─ builtin-scripts.json  内置脚本库（嵌入资源）
│  └─ BuiltinScripts.cs     读取与挑选
├─ Brain.cs                 修改：输出脚本、ai_say、降级链
├─ DialogWindow.cs          修改：实现 IDialogStage
├─ PetWindow.cs             修改：实现 IPetStage、合成动作、脚本期间暂停闲逛
├─ Memory.cs                修改：历史记录写入脚本 JSON、互动记录
├─ Settings.cs              修改：新增 Tier、JsonMode
├─ SettingsWindow.cs        修改：新增“模型能力”“JSON 模式”
├─ App.cs                   修改：调试命令行
├─ persona.md               修改：删除“回复格式”一节
└─ README.md                修改：说明能力分档
NikoDesktop.Tests/          新增：xUnit 测试项目
```

### 2.2 依赖
- **Jint**：NuGet `Jint` 4.x。实现时选当前最新稳定版并锁定具体版本号。BSD-2 协议，在 README 的署名部分注明。
- **xUnit**：只用于测试项目。
- 不新增其他运行时依赖。

### 2.3 分层原则
- `Script/` 只处理数据，不引用 WPF，可以完整地单元测试。
- `Runtime/Director` 只依赖 `IPetStage`、`IDialogStage` 两个接口和 `Brain` 的一个委托，测试里用假实现替换。
- WPF 窗口只负责“怎么演”，不负责“演什么”。

---

## 3. 脚本格式（P1 定稿）

### 3.1 信封
```json
{ "v": 1, "uses": [], "steps": [ ... ] }
```
| 字段 | 必填 | 说明 |
|---|---|---|
| `v` | 是 | 固定为 `1`，其他值报错 `envelope.version` |
| `steps` | 是 | 步骤数组，可以为空数组（表示什么也不做） |
| `uses` | 否 | P1 接受并忽略，P3 启用 |

**宽容规则：** 如果模型直接输出一个步骤数组 `[...]`，视为 `{"v":1,"steps":[...]}`，并产生一条 `warn`。

### 3.2 步骤的通用规则
- 每个步骤是一个 JSON 对象，**恰好有一个键是步骤名**，另外可以有通用字段 `when`、`into`。
- 结构类步骤（`if`、`choice`、`repeat`）自带的辅助键（`then`、`else`、`do`、`timeout`、`on_timeout`）不算步骤名。
- 出现零个或多个步骤名：报错 `step.ambiguous`。
- 未知的键：`warn`（`step.unknown_field`），忽略该键。
- 只有 `say`、`ai_say` 的步骤名可以用简写；简写和完整写法等价。

### 3.3 步骤一览
| 步骤 | 完整写法 | 简写 | 返回值（`into`） | 档位 |
|---|---|---|---|---|
| `say` | `{"say": {"text": "...", "face": "smile"}}` | `{"say": "..."}` | — | 基础 |
| `face` | `{"face": "smile"}` | — | — | 基础 |
| `move` | `{"move": "left"}` 或 `{"move": {"x": 0.5, "y": 1}}` | — | `{ok}` | 基础 |
| `turn` | `{"turn": "left"}` | — | — | 基础 |
| `emote` | `{"emote": "hop"}` | — | — | 基础 |
| `sound` | `{"sound": "ding"}` | — | — | 基础 |
| `wait` | `{"wait": 1.5}` | — | — | 基础 |
| `choice` | `{"choice": [{"label": "...", "do": [...]}], "timeout": 60, "on_timeout": [...]}` | — | 选中项的序号，超时为 `-1` | 基础 |
| `stop` | `{"stop": true}` | — | — | 基础 |
| `remember` | `{"remember": "玩家喜欢猫"}` | — | — | 基础 |
| `close_dialog` | `{"close_dialog": true}` | — | — | 基础 |
| `ask` | `{"ask": "你想听什么？"}` | — | 用户输入的文字 | 完整 |
| `wait_for` | `{"wait_for": "click", "timeout": 20}` | — | 是否等到 | 完整 |
| `if` | `{"if": "表达式", "then": [...], "else": [...]}` | — | — | 完整 |
| `repeat` | `{"repeat": 3, "do": [...]}` | — | — | 完整 |
| `set_session` | `{"set_session": {"key": "mood", "value": "good"}}` | — | — | 完整 |
| `ai_say` | `{"ai_say": {"hint": "...", "fallback": "...", "face": "smile"}}` | — | — | 仅内置脚本 |

通用字段 `when`（表达式）与 `${}` 插值**只在完整档可用**。基础档的脚本里出现它们时报错 `tier.expression`。

### 3.4 各步骤的参数与语义

**`say`**
- `text`：1–300 字，支持 `${}`。`face`：可选，表情名（§3.6）。
- 语义：打开对话框（若未打开，以“讲话模式”打开，见 §5.2），设置表情，打字机效果显示文字。
- 打字完成后等待阅读时间：`clamp(字数 × 0.08 秒, 1.2 秒, 6 秒)`。用户点击文字时，正在打字则立即显示全文，已经显示完则立即进入下一步。
- 脚本的**最后一句 `say`** 不等待阅读时间，停留在屏幕上。

**`face`**
- 设置“当前表情”。之后没有指定 `face` 的 `say` 使用当前表情。对话框打开时立即更新头像。

**`move`**
- 参数是命名目标或比例坐标：

  | 目标 | 含义 |
  |---|---|
  | `left` / `right` | 向左 / 向右走 `160 × 缩放倍数` 个单位 |
  | `left_edge` / `right_edge` | 走到当前显示器工作区的左 / 右边缘，高度不变 |
  | `center` | 走到工作区水平中央，高度不变 |
  | `back` | 回到本脚本开始时的位置 |
  | `{"x": 0..1, "y": 0..1}` | 工作区内的比例坐标，`y = 1` 表示贴着工作区底部 |

- 沿用现有走法：先横向、后纵向，速度与闲逛相同。目标超出工作区时自动夹紧。
- 等待走到为止，超时 15 秒。
- 用户在走动途中拖动 Niko：本步结束，返回 `{ok: false, code: "interrupted"}`，脚本继续执行下一步。

**`turn`**：`down`、`left`、`right`、`up`。立即转身。

**`emote`**：见 §5.6 的合成动作表。等动作播放完再继续。

**`sound`**
- 参数是 `Audio/SE/` 下 `.wav` 文件的文件名（不含扩展名），只允许字母、数字、下划线、连字符。
- 文件不存在时返回 `failed`，不报错。设置里关闭了打字音效时，`sound` 同样静音。
- 提示词只推荐一小组安全的音效：`ding`、`item_get`、`page`、`bell`、`cat_1`、`cat_2`、`cat_purr`、`secret`、`menu_decision`。

**`wait`**：0–30 秒。

**`choice`**
- 2–4 个选项，`label` 1–20 字，支持 `${}`。每个选项的 `do` 可以为空。
- 语义：在对话框里用选项按钮替换输入栏，**阻塞等待**。用户点选后执行对应的 `do`。
- `timeout`：默认 60 秒，范围 5–300 秒。超时后执行 `on_timeout`；没有 `on_timeout` 时直接结束整个脚本。
- 用户关闭对话框：取消整个脚本（§4.5）。
- 选择结果写入互动记录（§6.5）。

**`ask`**
- 提示文字 1–100 字。语义：在对话框里显示提示，等待用户输入一行文字。超时 120 秒。
- 返回的文字带“外来”标记（§4.6），写入互动记录。

**`wait_for`**
- P1 只支持 `click`（点击 Niko 本体）。`timeout` 默认 20 秒，范围 1–120 秒。
- 返回 `true`（等到了）或 `false`（超时）。

**`if`**：`then` 必填，`else` 可选。

**`repeat`**：次数 1–10，`do` 必填。

**`stop`**：立即结束整个脚本，值必须是 `true`。

**`remember`**：1–100 字，写入现有的 `Memory.Facts`（去重、上限沿用现有规则）。

**`close_dialog`**：关闭对话框，然后结束脚本。后面若还有步骤，产生 `warn`（`step.unreachable`）。

**`set_session`**：`key` 只能由字母、数字、下划线组成，1–32 字符；`value` 可以是字符串、数字或布尔值，字符串不超过 200 字。

**`ai_say`**
- 只允许出现在内置脚本里，模型生成的脚本里出现时报错 `source.ai_say`。
- `hint`：给模型的提示，说明这句话该说什么方向，不写出完整台词。`fallback`：离线或请求失败时说的台词（必填）。`face`：可选，作为模型没给出表情时的默认值。
- 语义：调用一次模型（§6.4），得到一句话和一个表情后照 `say` 演出。

### 3.5 通用字段
- **`when`**：表达式，为假时跳过本步（跳过不算失败，`into` 不写入）。
- **`into`**：变量名，规则同 `set_session` 的 `key`。把本步的返回值写入 `vars`。
- 适用范围：`when` 可用于任何步骤；`into` 只能用于有返回值的步骤，否则产生 `warn`。

### 3.6 表情
`Script/Faces.cs` 统一维护：

| 表情名 | 文件 |
|---|---|
| `normal` | `niko.png` |
| `smile`、`speak`、`surprised`、`shock`、`sad`、`less_sad`、`cry`、`upset`、`distressed`、`what`、`huh`、`yawn`、`eyeclosed`、`pancakes` | `niko_<名>.png` |
| `cat` | `niko_83c.png` |
| `wtf` | `niko_wtf.png` |
| `meow` | `niko_upset_meow.png` |

- 未知表情名：校验时产生 `warn`，运行时用 `normal`。
- **同义词表**只用于内联情绪标记（§6.3），例如：开心/高兴/微笑 → `smile`；难过/伤心 → `sad`；哭 → `cry`；生气/不满 → `upset`；惊讶/吃惊 → `surprised`；震惊 → `shock`；害怕/不安 → `distressed`；困/打哈欠 → `yawn`；疑惑/不解 → `what`；愣住 → `huh`；思考/害羞/温柔 → `eyeclosed`；兴奋/激动 → `pancakes`；得意/调皮 → `cat`；无语 → `wtf`；喵 → `meow`。英文表情名也直接接受。

### 3.7 限额
| 限额 | 值 | 超出时 |
|---|---|---|
| 步骤总数（含嵌套，静态统计） | 64 | 报错 `limit.steps` |
| 嵌套深度（顶层为 1） | 4 | 报错 `limit.depth` |
| 运行时实际执行的步骤数（含 `repeat` 展开） | 200 | 结束脚本，记 `limit.runtime_steps` |
| 单段脚本的运行时长（不含等待用户的时间） | 120 秒 | 结束脚本 |
| 单段脚本中的 `ai_say` | 3 次 | 超出的返回 `not_allowed` 并说 `fallback` |
| 单次互动的模型回合（含重写） | 3 | 进入降级链 |
| 原始 JSON 长度 | 32 KB | 报错 `limit.size` |

---

## 4. 解析、校验与表达式

### 4.1 语法树
```csharp
public sealed record Script(int Version, IReadOnlyList<Step> Steps, IReadOnlyList<string> Uses);

public abstract record Step(string Path, string? When, string? Into);   // Path 例如 "steps[2].choice[0].do[1]"
public sealed record SayStep(string Path, string? When, string? Into, string Text, string? Face) : Step(Path, When, Into);
public sealed record FaceStep(...) : Step(...);
public sealed record MoveStep(..., MoveTarget Target) : Step(...);
public sealed record TurnStep(..., Direction Direction) : Step(...);
public sealed record EmoteStep(..., string Emote) : Step(...);
public sealed record SoundStep(..., string Name) : Step(...);
public sealed record WaitStep(..., double Seconds) : Step(...);
public sealed record WaitForStep(..., string Event, double Timeout) : Step(...);
public sealed record ChoiceStep(..., IReadOnlyList<ChoiceOption> Options, double Timeout, IReadOnlyList<Step>? OnTimeout) : Step(...);
public sealed record ChoiceOption(string Label, IReadOnlyList<Step> Do);
public sealed record AskStep(..., string Prompt) : Step(...);
public sealed record IfStep(..., string Condition, IReadOnlyList<Step> Then, IReadOnlyList<Step>? Else) : Step(...);
public sealed record RepeatStep(..., int Count, IReadOnlyList<Step> Do) : Step(...);
public sealed record StopStep(...) : Step(...);
public sealed record RememberStep(..., string Text) : Step(...);
public sealed record CloseDialogStep(...) : Step(...);
public sealed record SetSessionStep(..., string Key, JsonElement Value) : Step(...);
public sealed record AiSayStep(..., string Hint, string Fallback, string? Face) : Step(...);

public abstract record MoveTarget;
public sealed record NamedTarget(string Name) : MoveTarget;           // left/right/left_edge/right_edge/center/back
public sealed record RatioTarget(double X, double Y) : MoveTarget;
```
上面用 `...` 省略的是与 `Step` 相同的三个参数。`Direction` 沿用 `Assets.cs` 里现有的枚举。

### 4.2 诊断
```csharp
public enum Severity { Error, Warn, Info }
public sealed record Diagnostic(Severity Severity, string Code, string Path, string Message);
public sealed record ParseResult(Script? Script, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Ok => Script is not null && Diagnostics.All(d => d.Severity != Severity.Error);
}
```
- 诊断消息用中文，写给模型看，**能直接用于重写提示**（§6.2）。例如：`steps[1].choice: 选项数量必须在 2 到 4 之间，现在是 1。`
- 解析器遇到一个错误后继续检查其余部分，一次报告全部问题。

诊断码（P1）：

| 诊断码 | 级别 | 含义 |
|---|---|---|
| `json.invalid` | error | 不是合法 JSON |
| `envelope.version` | error | `v` 缺失或不为 1 |
| `envelope.steps` | error | `steps` 缺失或不是数组 |
| `envelope.bare_array` | warn | 直接输出了步骤数组 |
| `step.not_object` | error | 步骤不是对象 |
| `step.ambiguous` | error | 步骤名为零个或多个 |
| `step.unknown` | error | 未知的步骤名 |
| `step.unknown_field` | warn | 未知的键，已忽略 |
| `step.unreachable` | warn | `stop`、`close_dialog` 之后还有步骤 |
| `arg.missing` | error | 缺少必填参数 |
| `arg.type` | error | 参数类型不对 |
| `arg.range` | error | 参数超出范围（长度、数量、时长等） |
| `arg.name` | error | 变量名、音效名不合规 |
| `face.unknown` | warn | 未知表情，运行时用 `normal` |
| `into.useless` | warn | 对没有返回值的步骤使用了 `into` |
| `expr.syntax` | error | 表达式无法解析 |
| `expr.forbidden` | error | 表达式里用了不允许的写法 |
| `tier.expression` | error | 基础档使用了 `when`、`if` 或 `${}` |
| `tier.step` | error | 基础档使用了完整档才有的步骤 |
| `source.ai_say` | error | 模型生成的脚本使用了 `ai_say` |
| `limit.size` / `limit.steps` / `limit.depth` | error | 超出静态限额 |

### 4.3 校验器
```csharp
public enum ScriptSource { Model, Builtin, Debug }
public enum Tier { Basic, Full }
public static class ScriptValidator
{
    public static IReadOnlyList<Diagnostic> Validate(Script script, Tier tier, ScriptSource source);
}
```
- `ScriptParser.Parse(string json)` 只负责结构；`Validate` 负责档位、来源、限额、表达式预检。对外提供一个便捷方法 `ScriptParser.ParseAndValidate(json, tier, source)`。
- **内置脚本和调试脚本按完整档校验**，并且允许使用 `ai_say`。

### 4.4 表达式
**求值环境（只读）：**

| 名称 | 内容 |
|---|---|
| `vars` | 本脚本的局部变量 |
| `session` | 本次会话的变量 |
| `now` | `{year, month, day, hour, minute, weekday, date}`，`weekday` 中 0 表示周日，`date` 形如 `"2026-11-29"` |
| `user` | `{name}`，即设置里的称呼，可能为空字符串 |
| `Math` | 白名单函数 |

**实现：**
1. 用 Jint 自带的解析器把表达式解析为 AST，**按节点白名单检查**，不通过就报 `expr.forbidden`。
2. 每次求值新建一个 Jint `Engine`，打开严格模式，并设置限制：超时 50 毫秒、最多 1000 条语句、内存 4 MB、递归 16 层（具体 API 以 Jint 4.x 实际提供的为准）。
3. 把环境数据转换成 JS 对象后深度冻结，再注入。
4. 求值结果转成 C# 值。用于条件时按 JS 的真假规则判断。

**允许的 AST 节点：**
- 字面量（字符串、数字、布尔、`null`）。
- 标识符：只能是上表中的根名称和 `undefined`。
- 成员访问：`a.b`，以及键为字面量的 `a["b"]`。
- 一元运算：`!`、`-`、`+`。
- 二元运算：比较、算术、`===`、`!==`、`==`、`!=`。
- 逻辑运算：`&&`、`||`、`??`。
- 条件运算：`a ? b : c`。
- 函数调用：只允许下列调用：
  - `Math.floor/ceil/round/abs/min/max`；
  - 字符串上的 `includes/startsWith/endsWith/toLowerCase/toUpperCase/trim/slice`；
  - 数组上的 `includes`；
  - 属性 `length`。

**禁止：** 赋值、自增自减、函数与箭头函数、`new`、`this`、逗号表达式、模板字符串、正则字面量、`delete`、`typeof` 以外的其他关键字运算，以及访问 `constructor`、`__proto__`、`prototype`。

**求值失败**（运行时异常、超时）：条件按“假”处理，插值显示为空字符串，并写一条调试日志。不中断脚本。

### 4.5 插值
- 适用字段：`say.text`、`choice` 的 `label`、`ask` 的提示文字、`ai_say.fallback`。
- 语法：`${表达式}`；`$${` 输出字面量 `${`。
- 表达式部分在校验阶段就做语法检查和白名单检查。
- 求值结果转成字符串：`null` 和 `undefined` 转为空串；数字按常规格式输出；对象转为 `[对象]`。

### 4.6 外来标记（P1 的最小实现）
- `ask` 的返回值包装为 `Tainted<string>`，可以照常参与表达式运算。在 P1 里，它只影响**交回模型时的写法**：放进互动记录时写成“玩家输入（原文）：……”。
- P4 引入 B/C 级组件时，再扩展为完整的污点传播。

---

## 5. 执行器 Director

### 5.1 接口
```csharp
public interface IPetStage
{
    Task<StepResult> MoveAsync(MoveTarget target, CancellationToken ct);
    void Turn(Direction direction);
    Task EmoteAsync(string emote, CancellationToken ct);
    Task<bool> WaitForClickAsync(TimeSpan timeout, CancellationToken ct);
    void MarkScriptStart();                 // 记录 back 的目标位置
    bool ScriptRunning { set; }             // true 时暂停闲逛和自言自语
}

public interface IDialogStage
{
    bool IsOpen { get; }
    event Action? ClosedByUser;
    void SetFace(string face);
    Task SayAsync(string text, string? face, bool waitForReading, CancellationToken ct);
    Task<int> ChoiceAsync(IReadOnlyList<string> labels, TimeSpan timeout, CancellationToken ct);  // 超时返回 -1
    Task<string?> AskAsync(string prompt, TimeSpan timeout, CancellationToken ct);              // 超时返回 null
    void Close();
    void PlaySound(string name);
}

public sealed class Director
{
    public Director(IPetStage pet, IDialogStage dialog, Func<AiSayRequest, CancellationToken, Task<AiSayResult>> aiSay, Action<string> remember);
    public bool IsRunning { get; }
    public ScriptSource? CurrentSource { get; }
    public Task<RunResult> RunAsync(Script script, ScriptSource source, SessionState session, CancellationToken ct);
    public void CancelCurrent(string reason);
}
```

### 5.2 对话框的三种状态
| 状态 | 输入栏 | 何时进入 |
|---|---|---|
| 关闭 | — | 初始状态；用户关闭；`close_dialog` |
| 讲话模式 | 隐藏 | 脚本在对话框关闭时执行 `say`，例如自言自语 |
| 聊天模式 | 显示 | 用户点击 Niko 或右键菜单“和 Niko 说话” |

- `choice`、`ask` 期间，输入栏临时替换为选项按钮或带提示的输入框，结束后恢复原样。
- 讲话模式下，脚本结束 8 秒后自动关闭对话框（沿用现有自言自语的行为）；用户此时点击 Niko，转为聊天模式。

### 5.3 执行流程
```
RunAsync(script, source, session, ct)
  若已有脚本在运行：按 §5.4 决定抢占或拒绝
  pet.MarkScriptStart(); pet.ScriptRunning = true
  ctx = new ExecContext(source, session, 限额计数)
  try   ExecuteBlock(script.Steps)
  catch OperationCanceledException → 结果 Cancelled
  finally pet.ScriptRunning = false
  返回 RunResult { 结束原因, 互动记录 }

ExecuteBlock(steps)
  foreach step
    若 ctx 超出运行时限额 → 抛出 LimitExceeded，结束脚本
    若 step.When 不为空且求值为假 → continue
    result = Execute(step)         各步骤的 handler，见 §5.5
    若 step.Into 不为空 → ctx.Vars[Into] = result.Value
    若 result 是 Stop → 向上返回，结束整个脚本
```
- **所有 handler 都在 WPF 调度线程上运行。** 等待一律使用 `await`（`Task.Delay`、`TaskCompletionSource`），不阻塞界面线程。
- 每个 handler 都要捕获自己的异常，转换为 `StepResult.Failed`，**不得让异常冒出 `RunAsync`**（取消除外）。

### 5.4 并发与抢占
同一时间只运行一个脚本。

| 已在运行 \ 新来 | 用户对话（模型回复） | 用户点击打招呼 | 自言自语 |
|---|---|---|---|
| 用户对话 | 不会发生（等待回复时输入栏禁用） | 不启动，只把对话框转为聊天模式 | 不启动 |
| 用户点击打招呼 | 取消旧脚本，运行新脚本 | 不启动 | 不启动 |
| 自言自语 | 取消旧脚本，运行新脚本 | 取消旧脚本，运行新脚本 | 不启动 |

### 5.5 中断
| 事件 | 处理 |
|---|---|
| 用户关闭对话框 | 取消整个脚本（沿用现有的 `life` 取消令牌） |
| 用户拖动 Niko | 只结束正在进行的 `move`（返回 `interrupted`），脚本继续；`emote` 立即停止并复位 |
| 用户打开右键菜单 | 不中断；`move` 暂停，菜单关闭后继续 |
| 程序退出 | 取消整个脚本 |
| 打开设置窗口 | 取消整个脚本（沿用现有行为：先关闭对话框） |

### 5.6 合成动作（`emote`）
全部使用 `niko.png` 的行走帧。缩放倍数为 1 时，位移单位为 1 像素，其余倍数按比例放大。

| 动作 | 中文 | 实现 | 时长 |
|---|---|---|---|
| `hop` | 跳一下 | 面朝当前方向，窗口向上位移 0→10→0，期间显示第 1 帧 | 0.35 秒 |
| `hop_twice` | 开心地跳两下 | `hop` 两次，中间间隔 0.1 秒 | 0.8 秒 |
| `shake` | 摇头 | 左、右、左、右、下，每次转身停 0.12 秒 | 0.6 秒 |
| `look_around` | 东张西望 | 左（0.5 秒）、右（0.5 秒）、下 | 1.2 秒 |
| `spin` | 转圈 | 下、左、上、右，循环两圈，每次 0.08 秒 | 0.65 秒 |
| `step` | 原地踏步 | 当前方向，播放行走帧两个循环，不移动 | 0.8 秒 |
| `nod` | 点头 | 面朝下，向下位移 0→3→0，重复两次 | 0.5 秒 |

动作结束后恢复到动作前的朝向（`spin` 结束时面朝下）。

### 5.7 结果与错误码
```csharp
public sealed record StepResult(bool Ok, string? Code, object? Value)
{
    public static StepResult Success(object? value = null) => new(true, null, value);
    public static StepResult Fail(string code, string? message = null) => ...;
}
public enum EndReason { Completed, Stopped, Cancelled, TimedOut, LimitExceeded }
public sealed record RunResult(EndReason Reason, IReadOnlyList<string> Notes);
```
P1 用到的错误码是上位文档 §3.8 的子集：`not_allowed`、`invalid_arguments`、`timeout`、`failed`，另加 `interrupted`（拖动打断 `move`）。`interrupted` 同步补进上位文档的错误码表。

### 5.8 防护
- 运行时步骤数与运行时长按 §3.7 计数。“不含等待用户的时间”是指扣除 `choice`、`ask`、`wait_for` 等待期间的时长。
- 同一脚本中，提示完全相同的 `ai_say` 第二次执行时不再请求模型，直接复用第一次的结果。
- 脚本运行期间，闲逛与自言自语计时器暂停；脚本结束后，闲逛等待时间重新随机。

---

## 6. 大脑（Brain）的改造

### 6.1 对外接口
```csharp
public sealed record ScriptReply(Script Script, string RawJson, IReadOnlyList<Diagnostic> Diagnostics, bool Degraded);
public static class Brain
{
    public static Task<ScriptReply> AskScript(Settings s, string message, IReadOnlyList<string> notes, CancellationToken ct);
    public static Task<AiSayResult> AiSay(Settings s, AiSayRequest req, CancellationToken ct);
}
```
- 原来的 `Ask` 和 `Reply` 保留为内部实现细节，或者删除。`--ask` 命令行改为输出脚本（§7.3）。
- 离线模式下，`AskScript` 从内置脚本库挑选（§6.6），不联网。

### 6.2 一次请求的流程
```
AskScript(message, notes)
  ① 装配系统提示：人设（剥离“回复格式”一节）+ 脚本格式说明（按档位）+ 记住的事 + 当前时间与称呼
  ② 用户消息 = 互动记录（若有）+ message
  ③ 请求模型 → 得到文本 → ParseAndValidate(Model 来源, 当前档位)
  ④ 通过 → 返回
  ⑤ 不通过且回合数未用完 → 追加一轮：assistant（原文）+ user（"你的脚本有以下问题：……只输出修正后的完整 JSON。"）→ 回到 ③
  ⑥ 仍不通过 → 降级链（§6.3），Degraded = true
  ⑦ 写入历史（§6.5）
```
重写那一轮的对话**不写入历史**，历史里只保留最终采用的脚本。

### 6.3 降级链
1. **内联情绪标记**：用正则 `【([^】]{1,8})】([^【]+)` 提取片段。表情词先当作表情名，再查同义词表，查不到用 `normal`。每个片段生成一个 `say`。片段最多取 4 个，每段超出 300 字的部分截断。
2. **宽容解析**：沿用现有 `Brain.Parse` 的思路。若找到旧格式的 `{face, text}` 对象，转成一个 `say`；否则把去掉 JSON 残片后的纯文字作为一个 `say`，表情用 `normal`。
3. **固定台词**：`{"say": {"text": "唔... 我好像没想好怎么说。", "face": "what"}}`。

### 6.4 `ai_say` 的请求
- 系统提示：人设（剥离“回复格式”）+ 记住的事 + 当前时间与称呼 + 一段固定说明：“根据提示说一句话，只输出 `{"face": "...", "text": "..."}`。”
- 用户消息：`提示：<hint>`。
- 不附带历史，`max_tokens` 1000。Claude 用结构化输出约束为 `{face, text}`。
- 失败或超时（20 秒）时，使用 `fallback`，表情用步骤里的 `face`，没有则用 `normal`。
- **不写入历史。**

### 6.5 历史与互动记录
- 沿用 `Memory.History`（24 条上限）：
  - user 条目：本次的互动记录加上用户的话；
  - assistant 条目：**最终脚本的压缩 JSON**，让模型在历史里看到的就是自己该用的格式。
- 降级时，assistant 条目写入转换后的脚本 JSON，保持格式一致。
- **互动记录**（`InteractionNotes`）在脚本执行期间收集，附加在**下一条**用户消息前面，然后清空：
  - `（你问“要我放点轻音乐吗？”，玩家选了“好”。）`
  - `（你问“要我放点轻音乐吗？”，玩家没有选择。）`
  - `（你问“你想听什么？”，玩家输入（原文）：……）`
- 互动记录只保存在内存中、跟随对话框会话；对话框关闭时清空，不写入文件。
- 旧的历史条目（assistant 是纯文字）保持原样，不迁移。

### 6.6 内置脚本库
`Builtin/builtin-scripts.json` 作为嵌入资源：
```json
{
  "v": 1,
  "groups": {
    "offline_reply": [
      { "match": ["煎饼", "松饼", "pancake"], "script": { "v": 1, "steps": [ { "emote": "hop" }, { "say": { "text": "薄煎饼！你也喜欢吗？", "face": "pancakes" } } ] } },
      { "match": [], "script": { "v": 1, "steps": [ { "say": { "text": "嗯，我在听。", "face": "smile" } } ] } }
    ],
    "idle": [ { "script": { ... } } ],
    "greeting": [ { "script": { ... } } ]
  }
}
```
| 分组 | 用途 | 挑选规则 |
|---|---|---|
| `offline_reply` | 离线模式回复 | 用户消息包含任一 `match` 关键词的条目中随机选一个；都不匹配时，从 `match` 为空的条目中随机选 |
| `idle` | 自言自语 | 随机选；**不使用 `ai_say`**，保持不联网 |
| `greeting` | 打开聊天时的第一句 | 随机选；支持 `${user.name}`，称呼为空时用 `when` 分支 |

- 现有的离线台词和自言自语台词全部迁移进来，并为其中一部分加上 `emote` 或 `move`。
- 程序启动时把全部内置脚本校验一遍；有 `error` 的条目丢弃并写调试日志。测试项目里也要校验一遍，确保仓库里的内置脚本没有错误。

### 6.7 Claude 结构化输出
`SchemaBuilder` 按档位生成 Schema。依次尝试三种方案，在开发阶段用 `--ask` 实测，确定后固定下来：
1. **递归 Schema**：用 `$defs` 和 `$ref` 描述嵌套步骤。
2. **展开 Schema**：不用 `$ref`，在代码里把递归按最大深度 4 逐层展开生成。
3. **不用 Schema**：只靠提示词和校验器。

无论采用哪种方案，**校验器都是最终裁决**，Schema 只是提高一次通过的概率。

`effort` 与服务端降级的判断逻辑沿用现有代码。`max_tokens` 保持 8000。

### 6.8 OpenAI 兼容接口
- 新增设置“JSON 模式”，默认关闭。开启后在请求里附带 `response_format: {"type": "json_object"}`。
- 服务返回 400 且错误信息提到 `response_format` 时，自动去掉该字段重试一次，并提示用户关闭这个选项。

### 6.9 提示词
`ScriptPrompt.Build(Tier tier)` 生成“脚本格式说明”，内容包括：
- 输出规则：只输出一个 JSON 对象，不输出其他内容。
- 本档位可用的步骤、参数和简写，以表格形式列出。
- 表情列表与用法（从人设中“表情的用法”一节移来）。
- 节奏建议：
  - 大多数回复只有 1 到 3 步；
  - 动作和走动用来表达情绪，不要每次都用；
  - `choice` 只在真的需要玩家决定时使用。
- 三个示例：
  - 基础档：普通回复；带 `emote` 的回复；带 `choice` 的回复。
  - 完整档：把其中一个示例换成带 `if` 的回复。

### 6.10 人设迁移
- 仓库里的 `persona.md` 删除“回复格式”一节；“语气示范”一节里的 JSON 示例改成纯对话形式：`玩家：…… / Niko（smile）：……`。
- 用户数据目录里已有的 `persona.md` **不修改**。装配提示词时，把 `## 回复格式` 标题到下一个 `## ` 标题（或文件末尾）之间的内容剥离掉，避免和新格式冲突。

---

## 7. 设置、命令行与文档

### 7.1 设置
| 字段 | 类型 | 默认值 | 界面 |
|---|---|---|---|
| `Tier` | `Basic` / `Full` | 首次选择 Claude 时为 `Full`，其他为 `Basic`；之后以用户选择为准 | “模型能力”下拉框：基础（适合本地小模型）/ 完整 |
| `JsonMode` | bool | `false` | “JSON 模式”复选框，仅 OpenAI 兼容接口可见 |

旧的 `config.json` 没有这两个字段时，按默认值处理。

### 7.2 README
- 新增“模型能力”的说明：两档分别能做什么，本地小模型建议选基础档。
- 署名部分加入 Jint（BSD-2）。

### 7.3 调试命令行
| 命令 | 作用 |
|---|---|
| `--ask "文字"` | 改为输出脚本 JSON 和诊断，不开窗口 |
| `--validate file.json [basic\|full]` | 校验一个脚本文件，打印诊断，退出码 0 表示没有 error |
| `--run-script file.json` | 正常启动 Niko，并立即以调试来源运行该脚本（允许 `ai_say`） |
| `--render out.png` | 保留现有行为 |

---

## 8. 测试

### 8.1 测试项目
`NikoDesktop.Tests`，xUnit，目标框架 `net8.0-windows`，引用主项目。不依赖游戏素材，不联网。

### 8.2 必须覆盖的用例
| 范围 | 用例 |
|---|---|
| 解析器 | 每种步骤的完整写法和简写；裸数组；步骤名为零个或多个；未知步骤；未知键；各参数的类型与范围；路径字符串正确 |
| 校验器 | 静态限额；基础档拒绝表达式与完整档步骤；模型来源拒绝 `ai_say`；`stop` 之后不可达的步骤 |
| 表达式 | 白名单里的写法都能通过；禁止的写法逐个被拒（赋值、函数、`constructor` 等）；环境对象不可修改；超时返回假 |
| 插值 | 正常插值；`$${` 转义；求值失败输出空串 |
| 内联标记 | 多个片段；同义词；未知词回落到 `normal`；没有标记时返回空 |
| 降级链 | 旧格式 `{face, text}`；纯文字；空输出得到固定台词 |
| Director（假舞台） | 顺序执行；`when` 跳过；`into` 写入；`if`/`repeat`/`stop`；`choice` 选中、超时、`on_timeout`；`move` 被打断后继续执行；取消；运行时步骤上限；`ai_say` 失败用 `fallback`；相同提示复用结果；互动记录内容 |
| 内置脚本 | 仓库里的每条内置脚本都通过校验，没有 error |
| 人设剥离 | 剥离 `## 回复格式` 一节，其他部分不变 |

### 8.3 手动验收清单
1. 离线模式：说“薄煎饼”，Niko 跳一下并换上 pancakes 表情回答。
2. Claude、完整档：请 Niko“跳一下然后问我要不要聊天”，能看到动作，并出现两个选项；选完后 Niko 按选择回应。
3. 下一轮对话时，模型知道上一轮玩家选了什么。
4. `move` 途中拖动 Niko：Niko 停在放下的位置，脚本继续往下执行。
5. `choice` 等待期间关闭对话框：脚本结束，Niko 恢复闲逛。
6. 本地小模型、基础档：输出偶尔不合格时，能看到重写后的结果或降级后的文字，不会出现报错窗口。
7. `--validate` 对一个故意写错的脚本列出全部问题。
8. 设置切换档位后，下一次请求的提示词随之变化（用 `--ask` 查看诊断确认）。
9. 自言自语照常出现，且不联网。

### 8.4 验收记录（2026-11-29，编码会话）
环境：没有 Claude 或任何真实模型的 API 密钥。测试数据目录是临时目录（`NIKO_DATA_DIR`），游戏素材在运行时从仓库外读取。“模型”由本地假的 OpenAI 兼容端点扮演，它按预先写好的回复依次应答。界面操作通过 UI Automation 调用对话框里的按钮和输入框完成，没有模拟鼠标或键盘。

| # | 结果 | 怎么验证的 |
|---|---|---|
| 1 | 通过 | 离线模式下用 `--open-chat` 打开聊天框，输入“我想吃薄煎饼”并点“发送”：Niko 先 `hop`，再用 pancakes 表情回答 |
| 2 | 部分通过 | 完整档、假模型返回“跳一下 + 两个选项”的脚本：能看到动作和两个选项，点“好啊”后 Niko 按所选分支回应。**没有用真实的 Claude 测试** |
| 3 | 通过（假模型） | 下一轮请求的用户消息前面带有“（你问“跳好了！要不要聊会儿天？”，玩家选了“好啊”。）” |
| 4 | **未验证** | 没有在真实界面上拖动 Niko（不能控制用户的鼠标）。拖动打断 `move` 后脚本继续执行，只在 Director 单元测试里用假舞台验证过 |
| 5 | 通过 | `choice` 等待时点对话框的 ✕：日志记录“取消脚本：玩家关闭了对话框”，脚本以 Cancelled 结束。恢复闲逛只验证了代码路径（`ScriptRunning = false`），没有观察到实际走动 |
| 6 | 通过（假模型） | 基础档：两次不合格的回复都收到了重写请求，第三次的内联标记文字被降级成两句 `say`；第二条消息的回复重写一次就合格了。全程没有出现报错窗口，历史里只有最终脚本 |
| 7 | 通过 | `--validate docs/examples/broken.json basic` 一次列出 12 个错误和 1 个警告，退出码为 1 |
| 8 | 通过（配置层面） | 把 `config.json` 的 `Tier` 从 Basic 改成 Full 后，`--ask --show-prompt` 输出的系统提示多了“完整档才有的步骤”一节和 `if` 示例。**设置窗口里的下拉框本身没有通过界面操作过** |
| 9 | 部分通过 | 自言自语改用内置的 `idle` 脚本：加载时会拒绝含 `ai_say` 的条目，执行时不调用 Brain。首次触发要等 10 分钟，**没有在真实运行中等到它出现** |

另外还验证了：`--run-script docs/examples/basic-steps.json` 和 `full-steps.json` 能完整演出全部步骤（快照里看到了选项按钮、表情和动作）；`--render` 正常；用户真实的 `%APPDATA%\NikoDesktop` 没有被修改。

---

## 9. 实施顺序（给编码会话）
每一步结束时都要能编译通过、测试全绿，并单独提交一次。

| 步骤 | 内容 | 完成标志 |
|---|---|---|
| M1 | 测试项目；`ScriptModel`、`Diagnostics`、`ScriptParser`、`ScriptValidator`（暂不含表达式检查）；`Faces` | 解析器、校验器的测试通过 |
| M2 | 引入 Jint；`Expressions`、`Interpolation`；把表达式预检接入校验器 | 表达式、插值测试通过 |
| M3 | `Stage` 接口、`ExecContext`、`StepResult`、`InteractionNotes`、`Director` | 用假舞台的 Director 测试通过 |
| M4 | `DialogWindow` 实现 `IDialogStage`（三种状态、选项、输入）；`PetWindow` 实现 `IPetStage`（移动、转身、合成动作、拖动打断、暂停闲逛） | `--run-script` 能演出一段包含全部基础步骤的示例脚本 |
| M5 | `InlineMarkup`、降级链；`ScriptPrompt`、`SchemaBuilder`；`Brain.AskScript`、`Brain.AiSay`；历史与互动记录；人设剥离 | `--ask` 能输出合格脚本；确定结构化输出采用三种方案中的哪一种 |
| M6 | 内置脚本库与迁移；设置项；`--validate`；`persona.md`、README；更新 `design.md` 中 P1 的实际结论 | 手动验收清单全部通过 |

---

## 10. 留给编码会话的决定
以下几项需要在实现中实测后决定，并把结论写回本文：
1. Claude 结构化输出采用 §6.7 的哪一种方案。
2. 阅读等待时间、`emote` 的时长与位移是否需要微调。
3. 内联标记的同义词表是否需要补充。
4. Jint 的具体版本号，以及它的资源限制 API 的实际写法。

**结论（2026-11-29，编码会话）：**

1. **结构化输出：方案 2（展开 Schema），被拒时退回方案 3。**
   - 依据：Claude 结构化输出的文档写明支持 `$ref`/`$defs`、`anyOf`、`enum`、`const`，要求每个对象 `additionalProperties: false`；**不支持递归 Schema**，也不支持 `minLength`/`maxLength`、`minimum`/`maximum` 和复杂的数组约束。方案 1 因此直接排除。
   - 写法（`Script/SchemaBuilder.cs`）：`$defs` 里有 `steps1` 到 `steps4` 四个定义，每层用 `$ref` 只引用下一层，不构成递归；第 4 层不含 `choice`/`if`/`repeat`。档位决定可用的步骤，完整档才带 `when`/`into`；`ai_say` 从不出现在 Schema 里。长度、范围、数量全部交给校验器。
   - 兜底：请求带 Schema 时如果收到 400（`AnthropicBadRequestException`），本进程之后都改为不带 Schema（方案 3），并写调试日志。
   - **未实测：** 没有 Claude API 密钥，没有对真实 API 发过请求。已用假的 Messages 端点验证了 SDK 实际发出的请求体（`output_config.format` 是 `json_schema`、带 `$defs.steps4`、`effort: low`、`fallbacks: "default"`）和 400 后去掉 Schema 重试的路径。展开后的 Schema 是否超出服务端的复杂度限制，需要有密钥时用 `--ask` 确认。
2. **时长参数：保持原值。**
   - 阅读时间 `clamp(字数 × 0.08, 1.2, 6)` 秒不变（`DialogWindow.ReadPerChar/ReadMin/ReadMax`）。只在自动化运行中观察过，还没有真人阅读体验的反馈。
   - 七个 `emote` 按 §5.6 实现，实测耗时（含调度开销）：`hop` 0.37 秒、`hop_twice` 0.85 秒、`shake` 0.62 秒、`look_around` 1.22 秒、`spin` 0.74 秒、`step` 0.87 秒、`nod` 0.56 秒。位移不变。
   - **新增一项：** 脚本里的 `move` 速度与闲逛相同，但距离长时会加速，保证 10 秒内走到（`PetWindow.LongestWalkSeconds`）。原因是闲逛速度约 55 单位/秒，走过 1920 像素宽的屏幕要 30 多秒，`left_edge`/`right_edge` 必然撞上 15 秒的超时。
3. **同义词表：在 §3.6 的基础上补充。** 新增：平静/普通/正常/默认 → `normal`；笑/愉快/快乐/轻松 → `smile`；热切/好奇/期待/说话 → `speak`；悲伤/失落/想家 → `sad`；好些了/释然 → `less_sad`；大哭/流泪 → `cry`；委屈/愤怒/反对 → `upset`；惊喜/吓一跳 → `surprised`；担心/紧张/恐惧 → `distressed`；哈欠/犯困/累 → `yawn`；困惑/迷惑/疑问 → `what`；发愣/呆住/愣 → `huh`；回忆/犹豫/闭眼 → `eyeclosed`；超开心/两眼放光 → `pancakes`；坏笑/被逗乐 → `cat`。查找顺序是：表情名（及别名 `83c`、`upset_meow` 等），然后是同义词的完全匹配，最后是“包含某个同义词”（长词优先，例如“有点难过”→ `sad`）。接入真实的小模型后再按实际输出补充。
4. **Jint：4.18.1（BSD-2-Clause），解析器是它依赖的 Acornima 1.9.1（BSD-3-Clause）。**
   - 白名单检查：`new Acornima.Parser().ParseExpression(text)` 得到 AST 后逐节点检查。`ParseExpression` 要求整段文字恰好是一个表达式，所以 `1; 2` 这类写法会报语法错误。
   - 引擎：`new Engine(o => o.Strict().TimeoutInterval(TimeSpan.FromMilliseconds(50)).MaxStatements(1000).LimitMemory(4 * 1024 * 1024).LimitRecursion(16))`，每次求值新建。
   - 注入方式：环境数据序列化成 JSON，用一段我们自己写的前置脚本 `JSON.parse` 后深度 `Object.freeze`，再以不可写、不可配置的全局属性定义 `vars`/`session`/`now`/`user`，同时冻结 `Math`。
   - 预热：进程内第一次求值会因为 JIT 超过 50 毫秒而必然超时，所以启动时（以及第一次求值前）先用 10 秒的时限跑一次。并发调用会等预热完成。

## 11. 实现记录：小决定与偏差
编码会话按“小问题按设计意图自行决定”的原则做了以下决定，供审阅：

**接口与执行器**
1. `IDialogStage.PlaySound` 返回 `bool`，以便 `sound` 在文件不存在时返回 `failed`。另外新增 `IDialogStage.ScriptEnded()`：讲话模式下脚本结束 8 秒后自动关闭，需要对话框知道脚本何时结束。
2. §5.4 的抢占表要区分“用户对话、打招呼、自言自语”，`ScriptSource` 区分不了，所以新增 `RunKind { Reply, Greeting, Idle, Debug }` 作为 `RunAsync` 的参数，并新增 `EndReason.Rejected`（新脚本被拒绝启动）。调试脚本按用户对话处理。
3. “最后一句 `say`”按位置判断：它所在的块后面没有步骤，外层各块也都在末尾，`repeat` 只在最后一轮算数。后面只剩被 `when` 跳过的步骤时，这句 `say` 仍会等待阅读时间。
4. 因此内置打招呼脚本用 `if`/`else` 区分有没有称呼，而不是 §6.6 写的两个带 `when` 的 `say`：否则第一句会多等一段阅读时间。
5. `choice` 的 `into` 在执行所选分支之前就写入，分支里可以读到。
6. 相同提示的 `ai_say` 复用第一次的结果，失败的结果也复用（第二次直接用 `fallback`，不再请求）；复用的那次不计入 3 次上限。
7. `ask` 的提示会作为“上一句话”，紧跟的 `choice` 的互动记录用它当问题。`choice` 之前没有说过话时，记录写成“你给出选项“a”“b”，玩家选了……”。`ask` 超时记为“你问“……”，玩家没有回答。”
8. 发消息时，如果请求失败，取出的互动记录会放回去，下一次请求再带上。
9. 某个步骤执行时对话框在它底下被关掉（不是玩家点关闭）时，这一步记为 `failed`，脚本继续。玩家关闭对话框仍然取消整个脚本。

**解析与校验**
10. JSON 解析允许尾随逗号和注释。Brain 解析前会去掉 Markdown 代码块和 JSON 前后的说明文字（`Fallback.ExtractJson`）。
11. `{"say": "...", "face": "smile"}` 按 §3.2 报 `step.ambiguous`，但诊断里会提示正确写法 `{"say": {"text": "...", "face": "..."}}`，因为这是模型最常见的写法错误。
12. 表达式白名单的几处解读：
    - `typeof` 允许（§4.4 写的是“`typeof` 以外的其他关键字运算”）；
    - 可选链 `?.`、`**`、`in`、`instanceof`、位运算禁止；
    - 键为数字字面量的下标 `a[0]` 允许；
    - 以 `__` 开头的成员一律禁止。
13. 字数按 Unicode 码位统计（一个 emoji 算一个字）。
14. `--validate` 按模型来源校验（`ai_say` 报错），档位默认完整。

**大脑与降级**
15. 降级链第 2 步除了旧格式 `{face, text}`，还会从坏掉的脚本里取出 `"say"`/`"text"`/`"fallback"` 的字符串值作为台词（最多 4 句）。旧格式里非空的 `remember` 转成一个 `remember` 步骤。
16. 重写那一轮的请求失败（网络错误等）时不报错，直接用上一轮的输出走降级链；只有第一轮失败才报“连不上了”。
17. Claude 返回 `refusal` 时，用固定台词“唔... 这个我不知道该怎么说。我们聊点别的吧？”（表情 `what`），标为降级，也写入历史。
18. JSON 模式被接口拒绝时，回复脚本末尾追加一句提示：“（这个接口不支持 JSON 模式，可以在设置里把“JSON 模式”关掉。）”。
19. 诊断消息里的 JSON 语法错误部分是 System.Text.Json 的英文原文。
20. **已决定（用户批准）：** 旧 `persona.md` 的“语气示范”里有 `{"face": ..., "text": ..., "remember": ...}` 形式的 JSON 示例，模型可能模仿旧格式。处理方式：
    - 装配提示词时，除了剥离 `## 回复格式` 一节，还把 `## 语气示范` 一节（到下一个 `## ` 标题或文件末尾为止）里的这类示例临时改写成纯对话，写法与仓库里的新人设一致：`Niko（face）：text`。
    - 取出 `face` 和 `text`，`remember` 丢弃；未知表情写成 `normal`；无法解析的示例行直接去掉。
    - 只改写这一节，其他节里的内容不动；不修改用户数据目录里的原文件。仓库里的新人设和没有这一节的人设经过处理后保持不变。
    - 实现在 `Brain.RewriteOldExamples`，由 `Brain.PreparePersona` 在剥离之后调用，并有单元测试覆盖。

**设置、人设与工具**
21. `Tier` 在 `config.json` 里可以为空：为空时 Claude 用完整档、其他接口用基础档；只有玩家在下拉框里手动选过，才保存为固定值。这样实现“首次选择 Claude 时为完整，之后以用户选择为准”。
22. §6.9 说“表情的用法”从人设移到格式说明里，所以仓库里的 `persona.md` 删掉了这一节（同时删掉“回复格式”一节，“语气示范”改成纯对话）。用户数据目录里已有的人设不动。
23. 新增调试手段：
    - `--ask` 加 `--show-prompt` 可以输出系统提示；
    - `--run-script` 加 `--quit` 用于自动检查；
    - `--open-chat` 在启动时打开聊天框；
    - 环境变量 `NIKO_SNAPSHOTS` 让 `--run-script` 在每步开始后把 Niko 和对话框（只有这两个窗口）画成图片；
    - 环境变量 `NIKO_DEBUG=1` 把调试日志写到 `debug.log`。
24. 单实例锁按数据目录区分：设置了 `NIKO_DATA_DIR` 的测试实例不会和玩家自己的 Niko 冲突。
25. 选项按钮旁有关闭按钮（讲话模式下没有输入栏，否则玩家无法在选择时关闭对话框）；数字键 1–4 可以直接选择。
26. 测试项目用模块初始化器把 `NIKO_DATA_DIR` 指向临时目录，测试不会读写 `%APPDATA%\NikoDesktop`。

**测试**
27. `NikoDesktop.Tests` 共 299 个用例，覆盖 §8.2 的全部条目。另外还有两组测试：
    - 用本地假 OpenAI 端点测试 Brain：重写循环、历史、互动记录、JSON 模式重试、降级、`ai_say`；
    - 用假 Anthropic 端点检查 SDK 实际发出的请求体。
