# Niko 桌宠

让《OneShot》的 Niko 在 Windows 桌面上走动、说话。非官方同人作品。

## 运行
需要 .NET 8 SDK（或更新）和一份 OneShot 游戏文件。

```powershell
dotnet run -c Release
```

默认从 `D:\oneshot` 读取素材，读不到时会让你选择文件夹。本项目不包含任何游戏文件。

## 操作
| 操作 | 效果 |
|---|---|
| 左键单击 | 打开对话框，回车发送，Esc 关闭 |
| 拖动 | 把 Niko 放到别处 |
| 右键 | 设置、四处走动开关、查看或清除记忆、编辑人设、退出 |

## 接入 AI（右键 → 设置）
| 对话方式 | 接口地址 | 模型名 |
|---|---|---|
| 离线 | 不用填 | 不用填 |
| OpenAI 兼容接口 | 填到 `/v1`，例如本机 Ollama：`http://localhost:11434/v1` | 服务商给的模型名 |
| Claude API | 留空 | 留空为 `claude-opus-5-5` |

- 密钥用 Windows 账户加密后保存在 `%APPDATA%\NikoDesktop\config.json`。换接口地址或对话方式时，旧密钥会被删除，需要重新填写。
- 接口地址支持 `https://` 和 `http://`。用 `http://` 连接其他机器时没有加密，保存前会弹出警告。
- 使用在线接口时，聊天内容、人设和记忆会发送给该服务商，并可能收费。
- 记忆在 `memory.json`，人设在 `persona.md`（同一文件夹），都可以直接编辑。
- 偶尔的自言自语是内置的固定脚本，不联网。

## 模型能力（右键 → 设置 → 模型能力）
Niko 的每次回复是一段“演出脚本”：说话、换表情、做小动作、走动、给出选项等，由程序逐步演出。脚本有两档：

| 档位 | 能做什么 | 适合 |
|---|---|---|
| 基础 | 说话、表情、小动作、走动、转身、音效、等待、选项、记住一件事、关闭对话框 | 本地小模型（Ollama 等） |
| 完整 | 基础档的全部，再加上条件（`if`、`when`）、变量与 `${}` 插值、请玩家输入（`ask`）、等待点击、重复 | Claude 等能力较强的模型 |

- 选择 Claude 时默认是完整档，其他接口默认是基础档；手动选过以后以你的选择为准。
- 模型写出的脚本不合格时，程序会请它修正（最多再请求两次），仍不合格就退回成普通的一句话，不会弹出报错。
- OpenAI 兼容接口有“JSON 模式”选项：接口支持 `response_format` 时打开它，能让小模型更稳定地输出 JSON。接口不支持时会自动去掉并提示你关闭。

## 调试命令
| 命令 | 作用 |
|---|---|
| `NikoDesktop.exe --ask "文字" [--show-prompt]` | 不开窗口，问一句话，输出脚本 JSON 和诊断；加 `--show-prompt` 同时输出系统提示 |
| `NikoDesktop.exe --validate 文件.json [basic\|full]` | 按模型来源校验一个脚本文件，列出全部问题；退出码 0 表示没有错误 |
| `NikoDesktop.exe --run-script 文件.json [--quit]` | 正常启动 Niko 并立即演出这段脚本（允许 `ai_say`）；`--quit` 在演完几秒后退出 |
| `NikoDesktop.exe --render 输出.png` | 把对话框和行走帧画到一张图里，用来检查布局 |

`docs/examples/` 里有示例脚本。环境变量 `NIKO_DATA_DIR` 可以把数据文件夹换到别处（测试时用，避免动到自己的设置和记忆）；`NIKO_DEBUG=1` 会把调试日志写到数据文件夹里的 `debug.log`。

## 署名
素材来自 OneShot © Future Cat（作者名单见游戏目录的 `CREDITS.txt`）。游戏自述文件写明：注明出处即欢迎视频、直播和同人创作。AI 模式下的台词由 AI 生成，不代表原作者。

脚本里的表达式由 [Jint](https://github.com/sebastienros/jint)（BSD-2-Clause，4.18.1）求值，语法由它依赖的 [Acornima](https://github.com/adams85/acornima)（BSD-3-Clause）解析；只用于表达式，不运行任意脚本。

## 许可
本项目代码以 [MIT 协议](LICENSE) 发布。MIT 协议仅适用于本仓库的代码，不适用于 OneShot 的任何素材；游戏素材版权归 Future Cat 所有，需自行获取正版游戏。
