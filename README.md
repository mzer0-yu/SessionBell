# SessionBell · 会话铃

一款免费的 Windows 桌面工具。Codex 一轮结束后，会话铃用本机语音先报会话名，再用一句话交代本轮结果。

- 深色单行面板，滑块实时调节播报音量，点击百分比切换静音。
- 重放上一条实际播完的通知。录音保存在本机，下一条播报会替换它。
- 本轮结果已读时跳过播报。自动播报中收到已读回执时，会淡出停止。
- 摘要取自当前回复正文首句。语音合成在本机完成，无需额外模型调用。

## 从源码使用

需要 Windows 10 或 11、Windows PowerShell、.NET Framework 4.8 兼容编译器和 Node.js 24 LTS。默认使用 Windows 已安装的语音，优先选择普通话。想用普通话播报时，可先在 Windows 语言设置里安装中文语音包。

```powershell
.\build.ps1
```

1. 将脚本输出的 `notify = [...]` 放入 Codex 用户配置 `~/.codex/config.toml` 的顶层。已有通知命令时，可按下节的方式串接。
2. 打开 `dist/SessionBell/desktop-pet/VoicePet.exe`。后台会在收到第一个完成事件时自动启动。
3. 在 Codex 中完成一轮任务。把会话留在未读状态可以验证自动播报。

在需要精确播报结果的 Codex 用户或项目指令中，可以加入这句话。

> 普通最终回复的第一句用简短的中文说明本轮做了什么、结果怎样，建议在 60 字以内。首句直接写进正文。

## 与现有通知命令串接

在构建脚本给出的 Node.js 和 `notify.cjs` 路径之后，依次补上 Codex 的 `session_index.jsonl` 路径、原通知程序和它的参数。SessionBell 会把完成事件传给原通知程序，同时把语音播报放入自己的队列。省略索引路径时，默认从 `CODEX_HOME` 或 `~/.codex` 查找。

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
