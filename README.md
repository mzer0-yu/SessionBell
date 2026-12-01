# SessionBell · 会话铃

一款免费的 Windows 桌面工具。Codex 一轮结束后，会话铃用本机语音先报会话名，再用一句话交代本轮结果。

版本历史见[更新记录](CHANGELOG.md)。

- 半透明黑色单行面板。鼠标在主条内可直接用滚轮调音量，每格 5 个百分点，移出时收起百分比。长按或右键扬声器按钮可切换成横向音量滑条。鼠标移出主条、按 Esc 或切到其他窗口时退出滑条界面。拖动中移出时，松手再退出。单击扬声器按钮切换静音。悬浮窗默认 80% 不透明。

在安装目录下，`opacity.txt` 控制悬浮条背景和描边，`foreground-opacity.txt` 控制 Logo、标题、按钮和调节音量时的滑条与数字。两个文件各填一个 1 到 100 的整数，默认均为 80%。保存后约一秒生效。单个文件缺失或数值无效时，该项使用默认值。

在安装目录下编辑 `layout.json` 可调整主条布局。数值以 96 DPI 的逻辑像素为单位，保存有效配置后约一秒生效。文件只填要覆盖的字段也可以，省略项沿用默认。窗口拖动不会写回文件。修改停靠设置会在当前屏幕重新停靠，启动时按鼠标所在屏幕定位。语法错误或控件重叠时沿用上一次有效布局。[布局默认值](desktop-pet/layout.json)

| 字段 | 含义 |
| --- | --- |
| `margin`、`barWidth`、`barHeight` | 主条留白和窗口尺寸 |
| `logoX`、`logoSize`、`logoOffsetY`、`titleX`、`titleRightExtension` | Logo 和会话标题位置 |
| `volumeX`、`volumeWidth`、`volumeIconOffset` | 音量按钮位置、点击区宽度和图标偏移。滚轮读数随图标对齐 |
| `replayX`、`replayWidth`、`replayIconOffset`、`buttonHeight`、`buttonOffsetY` | 重播按钮位置、点击区宽度、图标偏移和按钮行高度、纵向偏移 |
| `sliderInsetX`、`sliderInsetY`、`sliderReadoutWidth`、`menuGap` | 滑条和右键菜单留白 |
| `windowAnchor`、`screenMarginX`、`screenMarginY` | 停靠角与离工作区边缘的距离，支持 `top-left`、`top-right`、`bottom-left`、`bottom-right` |
- 右键点击悬浮条可收起到系统托盘或退出。点击托盘图标可重新打开悬浮条。
- 悬浮条的右键菜单向屏幕工作区空余较多的一侧展开，靠上时向下，靠下时向上。
- 悬浮条保持固定宽度，会话名、音量和重放在同一行。自动播报结束后，标题保留到回复已读。长标题可悬停查看全名。自动播报和重放都可暂停并从原位置继续。
- 重放上一条实际播完的通知。录音和会话名一起保存在本机，下一条成功播报会替换它。
- 会话铃只为未归档的主会话自动提醒。会话信息、队列、已读回执或 Goal 的本地数据暂时不可用时，后台会重试最多两分钟再决定是否播报。归档会清除该会话的未读标题。
- 本轮结果在播报前已读时跳过。途中收到已读回执时，可在主条或托盘的右键菜单中选择立即停止、500 毫秒淡出（默认）、1 秒淡出或继续播完。设置保存在 `read-stop.txt` 中，值分别为 `0`、`500`、`1000`、`continue`。缺少新设置时，旧 `stop-on-read.txt` 的 `0` 仍表示继续播完。手动重放不受该设置影响。
- 摘要取自当前回复正文首句。语音合成在本机完成，无需额外模型调用。
- 编辑同一 Codex 会话的草稿时，新自动播报会跳过，正在播放的播报会快速淡出。SessionBell 按会话 ID 检测本地草稿变化，活动标记只包含会话 ID 和过期时间。静止的旧草稿和其他会话的草稿不触发停播。
- 播报、提示音或重放期间，按 Esc 取消当前这条，暂停时也能取消。悬浮窗无需获得焦点，前台窗口照常接收 Esc。后续播报照常排队，重放仍使用上一条完整播完的通知。
- 中英文混合、数字、单位和停顿的处理见[播报读法规范](docs/speech-normalization.md)。
- 播报和重放前先响一声短提示音。安装目录下的 `chime-volume.txt` 独立控制提示音音量，填入 0 到 200 的整数，默认 50。设为 0 关闭提示音。修改后下次播放生效，悬浮条静音同时关闭提示音和语音。
- 默认 M5‑TTS 在后台预加载，并重复使用参考音色编码。会话状态确认期间可以预生成音频，确认后边合成边播放。服务未就绪或起播前失败时使用原有整句合成路径。正常播完才更新重放缓存。
- 后台收到队列文件更新后立即检查新通知，并在确认时间到期时复核会话。进入播放前仍会检查已读、草稿和新增待执行指令。
- 安装目录下的 `handoff-delay-ms.txt` 控制播报前的队列确认时间，默认 1800 毫秒。填入 0 到 2147483647 的整数。设为 0 时立即检查会话状态和队列。文件缺失或数值无效时使用默认值。保存后从下一条开始处理的通知起生效。
- 在悬浮条或托盘的右键菜单中，可用「播报前确认」选择 1600、1200、800 毫秒三档。菜单会显示当前值，手动填写的其他数值也会显示。
- 开启提示音时，合成器会在提示音播放期间继续缓冲语音。关闭提示音时使用完整的起播预缓冲。后台优先在现有进程内检查停播状态，检查通道不可用时回退到原有检查方式。
- 兼容的 M5 运行时仅在参考音频需要重采样时加载 SciPy。
- 本机可用 `model-auditions/m5_stream.py --prepare-depth-cache` 生成可选的 CPU 优化图，保存在 `model-auditions/cache/`。匹配当前模型和推理环境时，主干、深度推理和解码模块在播报时加载，结束后释放。推理图缓存缺失或无法加载时使用原模型。参考音色编码也保存在本机，源模型或参考音频更新后自动重新生成。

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
