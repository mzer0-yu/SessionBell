# SessionBell · 会话铃

一款免费的 Windows 桌面工具。Codex 一轮结束后，会话铃用本机语音先报会话名，再用一句话交代本轮结果。

版本历史见[更新记录](CHANGELOG.md)。

- 半透明黑色单行面板，点击扬声器按钮会向屏幕空余的一侧弹出音量滑块，点击弹层内的百分比切换静音。悬浮窗默认 80% 不透明。

修改安装目录下的 `opacity.txt`，填入 1 到 100 的整数（例如 `80`）。保存后约一秒生效。文件缺失或数值无效时使用 80%。
- 右键点击悬浮条可收起到系统托盘或退出。点击托盘图标可重新打开悬浮条。
- 播放期间显示会话名，重放按钮在播放时切换为暂停，暂停后切换为继续。自动播报结束后，悬浮条会保留最新未读会话名，直到该回复已读。长标题可悬停查看全名。自动播报和重放都可暂停并从原位置继续。
- 重放上一条实际播完的通知。录音和会话名一起保存在本机，下一条成功播报会替换它。
- 会话铃只为未归档的主会话自动提醒。会话信息、队列、已读回执或 Goal 的本地数据暂时不可用时，后台会重试最多两分钟再决定是否播报。归档会清除该会话的未读标题。
- 本轮结果已读时跳过播报。安装目录下的 `stop-on-read.txt` 控制自动播报途中收到已读回执后的行为。`1`（默认）淡出停止，`0` 继续播完。保存后无需重启。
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
