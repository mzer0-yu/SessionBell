# SessionBell · 会话铃

一款免费的 Windows 桌面工具。Codex 一轮结束后，会话铃用本机语音先报会话名，再用一句话交代本轮结果。

版本历史见[更新记录](CHANGELOG.md)。

- 半透明黑色单行面板。长按或右键扬声器按钮，主条切换成横向音量滑条，可连续拖动。鼠标移出主条、按 Esc 或切到其他窗口时退出调节。单击扬声器按钮切换静音。悬浮窗默认 80% 不透明。

修改安装目录下的 `opacity.txt`，填入 1 到 100 的整数（例如 `80`）。保存后约一秒生效。文件缺失或数值无效时使用 80%。
- 右键点击悬浮条可收起到系统托盘或退出。点击托盘图标可重新打开悬浮条。
- 悬浮条的右键菜单向屏幕工作区空余较多的一侧展开，靠上时向下，靠下时向上。
- 悬浮条保持固定宽度，会话名、音量和重放在同一行。自动播报结束后，标题保留到回复已读。长标题可悬停查看全名。自动播报和重放都可暂停并从原位置继续。
- 重放上一条实际播完的通知。录音和会话名一起保存在本机，下一条成功播报会替换它。
- 会话铃只为未归档的主会话自动提醒。会话信息、队列、已读回执或 Goal 的本地数据暂时不可用时，后台会重试最多两分钟再决定是否播报。归档会清除该会话的未读标题。
- 本轮结果在播报前已读时跳过。途中收到已读回执时，可在主条或托盘的右键菜单中选择立即停止、500 毫秒淡出（默认）、1 秒淡出或继续播完。设置保存在 `read-stop.txt` 中，值分别为 `0`、`500`、`1000`、`continue`。缺少新设置时，旧 `stop-on-read.txt` 的 `0` 仍表示继续播完。手动重放不受该设置影响。
- 摘要取自当前回复正文首句。语音合成在本机完成，无需额外模型调用。

## 从源码安装

需要 Windows 10 或 11、Windows PowerShell、.NET Framework 4.8 兼容编译器和 Node.js 24 LTS。默认使用 Windows 已安装的语音，优先选择普通话。想用普通话播报时，可先在 Windows 语言设置里安装中文语音包。

```powershell
.\install.ps1
```

安装脚本将程序放到 `dist/runtime`，自动接入本机 Codex 的 `config.toml` 并打开悬浮窗。已有通知命令会继续收到事件。重复运行会复用已安装的程序和配置。首次接入时，若 Codex 已打开，重新打开 Codex 后再验证播报。加入 `-NoLaunch` 可先完成安装，稍后手动打开 `dist/runtime/desktop-pet/VoicePet.exe`。

打开悬浮窗会启动独立的播报进程。Windows 通知因内容过长未送达时，后台可从本地会话记录补发新产生的未读完成提醒。在 Codex 中完成一轮任务并保留未读状态，即可验证自动播报。

在需要精确播报结果的 Codex 用户或项目指令中，可以加入这句话。

> 普通最终回复的第一句用简短的中文说明本轮做了什么、结果怎样，建议在 60 字以内。首句直接写进正文。

## 手动构建和配置

运行 `build.ps1` 可只构建程序。将脚本输出的 `notify = [...]` 放入 Codex 用户配置的顶层。需要手动串接原通知命令时，在 Node.js 和 `notify.cjs` 路径之后，依次补上 Codex 的 `session_index.jsonl` 路径、原通知程序和它的参数。省略索引路径时，默认从 `CODEX_HOME` 或 `~/.codex` 查找。

同一会话还有 Codex 待执行指令时，SessionBell 会略过中途的完成事件。队列清空后，最后一轮的回复若还未查看，才会播报会话名和结果。持续 Goal 进入受阻状态，或轮末明确请用户回复时，也会提醒接手。自动续跑的普通中间轮次保持静默。

多个会话同时完成时，已就绪的提醒逐条播放。仍在等标题或状态的会话可以稍后补报。

后台重新启动时会补查最近两分钟尚未提醒的会话，并短期保留已经处理的轮次，避免重启后重复播报。

安装目录的 `announcement-diagnostics.json` 最多保留最近 64 条处理结果，记录时间、匿名标识和播放或跳过状态。

## 可选本地模型

仓库包含 M5‑TTS、FireRedTTS3、Qwen3‑TTS 和 Kokoro 的适配脚本。基础播报使用 Windows Speech，安装可选模型时再提供对应的推理环境和权重。

| 入口 | 所需文件 |
| --- | --- |
| `model-auditions/speak.py` | `venv/Scripts/python.exe`、`reference.wav` 和 `reference.txt`。M5‑TTS 还需要 `M5-TTS/` 和 `models/M5-TTS-50M-ONNX/`，准备好后在模型目录创建 `.ready`。FireRedTTS3 需要 `audio-cpp/audiocpp_cli.exe` 和脚本指定的 GGUF 权重。两个适配器都通过 `qwen/ffmpeg.exe` 转成播放格式。 |
| `qwen/speak.py` | `venv/Scripts/python.exe`、`build-cpu/Release/qwen-tts.exe`、`models/` 下脚本指定的两份 GGUF 权重和 `ffmpeg.exe`。 |
| `kokoro/speak.py` | `venv/Scripts/python.exe`（含 `sherpa_onnx`、`numpy`）及 `kokoro-int8-multi-lang-v1_1/`。 |

路径相对于各适配脚本；`qwen/ffmpeg.exe` 路径相对于构建输出目录。若要用 FireRedTTS3，在构建输出目录的 `engine.txt` 写入 `FireRedTTS3`。第三方运行时、模型、权重和参考声音适用各自的授权。

## 许可

SessionBell 的自有源码采用 [MIT 许可证](LICENSE)。
