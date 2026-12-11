# WeChatCallRecorder

Windows 电脑端**全自动通话 & 会议双声道录音 + 本地离线文字转录**工具（支持微信、腾讯会议、飞书、钉钉、企业微信、QQ、WeLink、Zoom、Microsoft Teams、Google Meet 网页会议、Discord、Slack、Webex、Telegram、WhatsApp 等 15 款国内外主流软件）。

> Lightweight Windows tray utility that automatically records PC voice/video calls & online meetings (WeChat, Tencent Meeting, Feishu/Lark, DingTalk, Zoom, Teams, Google Meet, Discord, Slack, Webex, etc.) using native WASAPI Process Loopback and transcribes them offline with dual-channel speaker separation via SenseVoice-Small.

## 核心特性

- **零封号 / 零侵入风险**：不注入、不 Hook 任何软件进程内存，完全基于 Windows 系统公开音频 API（Core Audio / WASAPI）与窗口状态监测。
- **支持 15 款国内外通话与会议软件**（托盘右键可自由勾选开关，并支持自定义进程名）：
  - **国内常用**：微信（3.x `WeChat` / 4.x `Weixin`）、腾讯会议 / VooV Meeting、飞书 / Lark、钉钉、企业微信、QQ / TIM、华为 WeLink
  - **国际常用**：Zoom、Microsoft Teams、网页会议（Chrome / Edge / Firefox / Brave 中的 Google Meet / 腾讯会议网页版 / Zoom Web 等）、Discord、Slack Huddle、Cisco Webex、Telegram、WhatsApp
- **兼容“全程闭麦旁听”**：腾讯会议 / 飞书 / 钉钉 / 企业微信 / Zoom / Teams / Webex / 网页会议等支持「会议窗口 + 声音输出」触发，即使入会全程闭麦只听不说也能自动录音；微信 / QQ / Discord / Telegram / WhatsApp 采用麦克风触发，自动跳过响铃且避免刷聊天视频误触。
- **纯净无杂音（按进程树内录）**：调用 Windows 10/11 原生 **WASAPI Process Loopback**（自动追溯多进程软件的根进程树），只录目标通话/会议软件与本地麦克风，彻底隔离音乐、B站/YouTube 或系统提示音。
- **双声道天然区分说话人**：录制为 48kHz 立体声（**左声道 = 我 / 麦克风，右声道 = 对方 / 参会者**），挂断或散会后分声道离线识别再按时间轴合并，100% 精准区分自己与他人。
- **100% 本地离线，免配 API Key**：基于 `sherpa-onnx` 运行 **Silero VAD + 阿里 FunAudioLLM SenseVoice-Small (int8)**，中英文混说识别准确、自带标点，纯 CPU 推理极快且不占用独立显卡显存。
- **无感体验**：常驻右下角系统托盘、开机自启动、Windows 右下角弹窗通知（点击直接打开录音目录或文字稿）、自动用 FFmpeg 压缩为 M4A 省空间。

## 支持软件一览

| 分类 | 软件 | 自动识别进程 | 闭麦旁听支持 |
| :--- | :--- | :--- | :---: |
| 国内常用 | 微信 (3.x / 4.x) | `WeChat` / `Weixin` / `WeChatAppEx` | 通话中静音不断录 |
| 国内常用 | 腾讯会议 / VooV | `wemeetapp` / `WeMeet` / `VooVMeeting` | 支持 |
| 国内常用 | 飞书 / Lark | `Feishu` / `Lark` / `FeishuMeeting` | 支持 |
| 国内常用 | 钉钉 | `DingTalk` / `DingTalkMain` / `DingTalkMeeting` | 支持 |
| 国内常用 | 企业微信 | `WXWork` / `WXWorkWeb` | 支持 |
| 国内常用 | QQ / TIM | `QQ` / `QQNT` / `TIM` | 通话中静音不断录 |
| 国内常用 | 华为 WeLink | `WeLink` / `CloudLink` | 支持 |
| 国际常用 | Zoom | `Zoom` / `CptHost` / `ZoomWorkplace` | 支持 |
| 国际常用 | Microsoft Teams | `ms-teams` / `Teams` | 支持 |
| 国际常用 | 网页会议 (Google Meet 等) | `chrome` / `msedge` / `firefox` / `brave` / `arc` | 支持（匹配会议标题） |
| 国际常用 | Discord | `Discord` / `DiscordPTB` / `DiscordCanary` | 语音频道自动触发 |
| 国际常用 | Slack (Huddle) | `slack` | 支持 |
| 国际常用 | Cisco Webex | `CiscoCollabHost` / `atmgr` / `WebexHost` | 支持 |
| 国际常用 | Telegram | `Telegram` / `Unigram` | 通话中静音不断录 |
| 国际常用 | WhatsApp | `WhatsApp` | 通话中静音不断录 |

## 工作原理

```text
接通通话 / 进入会议 (麦克风会话开启 或 会议窗口+声音输出)
   │
   ├─► 左声道: WASAPI 麦克风采集 (我)
   ├─► 右声道: WASAPI Process Loopback 按进程树内录 (对方/参会者)
   │      └─► 20ms 时间轴锁步混音对齐，输出无损立体声 WAV
   ▼
挂断通话 / 离开会议 (会话结束 + 防抖确认)
   │
   ├─► 后台离线转录: Silero VAD + SenseVoice-Small (左右声道分离识别 → 按时间合并为 Markdown)
   ├─► 自动压缩: FFmpeg 将 WAV 转为立体声 M4A (可选保留 WAV)
   └─► Windows 右下角弹窗提示，点击直接打开文字稿
```

## 运行环境

- **系统**：Windows 10 (2004 / Build 20348+) 或 Windows 11（支持原生 WASAPI Process Loopback；低版本自动回退系统内录）
- **编译依赖**：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（零第三方 NuGet 依赖）
- **本地转录依赖**（可选，关闭自动转录可不装）：Python 3.9+（`numpy`、`sherpa-onnx`）
- **音频压缩依赖**（可选）：[FFmpeg](https://ffmpeg.org/)（添加到系统 `PATH` 后自动启用 M4A 压缩）

## 快速开始

### 1. 克隆并一键初始化

```bash
git clone https://github.com/shitianfang/WeChatCallRecorder.git
cd WeChatCallRecorder
```

双击运行 `setup.bat`（自动编译程序、安装 `sherpa-onnx` 并下载本地离线模型至 `models/` 目录）。

或手动执行：

```powershell
dotnet build WeChatCallRecorder.csproj -c Release
pip install -r requirements.txt
python transcriber.py --setup
```

### 2. 启动运行

双击运行 `启动微信通话录音.bat`（或直接运行 `bin\Release\net8.0-windows\WeChatCallRecorder.exe`）。

启动后会在 Windows 右下角系统托盘出现图标：
- **绿色图标**：待机中，静默监听通话与会议软件
- **红色图标**：正在录音
- **蓝色图标**：结束后正在后台本地转录

右键托盘图标支持：
- **自动监听软件 (15/15)**：逐一勾选或一键切换「全部开启 / 仅监听微信」
- **手动开始测试录音**：无需真的开会即可快速测试双声道录音与本地转录
- **打开录音文件夹**：默认保存至 `文档\WeChatCallRecordings`
- **功能开关**：结束后自动本地转录、仅录目标软件声音、自动压缩 M4A、开机自动启动
- **查看运行日志**：排查设备或转录状态

## 转录输出示例

```markdown
# 腾讯会议 - 录音文字稿

- **来源软件**：腾讯会议
- **开始时间**：2026-01-15 14:30:00
- **录音时长**：03:42
- **录音文件**：[20260115_143000_腾讯会议.m4a](./20260115_143000_腾讯会议.m4a)
- **本地模型**：SenseVoice-Small (int8, 离线转录耗时 8.2s)

## 对话文字稿

- **[00:01] 参会者**：大家好，我们开始今天的评审会。
- **[00:05] 我**：收到，画面和声音都很清楚。
```

## 配置文件说明

首次启动会在程序同目录自动生成 `config.json`（已被 `.gitignore` 忽略，不会被提交）：

| 配置项 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `OutputDirectory` | `文档\WeChatCallRecordings` | 录音与文字稿保存路径 |
| `AutoStartOnBoot` | `true` | 是否写入当前用户开机自启项 (`HKCU\...\Run`) |
| `AutoTranscribe` | `true` | 结束后是否自动在后台本地转录 |
| `UseProcessLoopback` | `true` | 是否仅录目标软件进程声音（关闭则录全部系统声音） |
| `ConvertToM4a` | `true` | 转录完成后是否用 FFmpeg 压缩为 128kbps 立体声 M4A |
| `KeepWavAfterConvert` | `false` | 转为 M4A 后是否保留原始无损 WAV |
| `StartDebounceMs` | `2000` | 检测到通话/会议信号后的开录防抖时间（毫秒） |
| `StopDebounceMs` | `3500` | 挂断/散会后的停录防抖时间（毫秒，防蓝牙切换误断） |
| `PythonExecutable` | `"python"` | Python 可执行文件路径（可填绝对路径） |
| `DisabledAppIds` | `[]` | 要禁用的内置软件 ID 列表（默认全部启用） |
| `CustomTargetProcessNames` | `[]` | 额外自定义监听进程名（如 `["MyMeetingApp"]`） |

## 免责声明与合规提示

- 本项目仅供个人学习、备忘与效率提升使用，所有录音与语音识别均在本地完成，不上传任何数据到第三方服务器。
- 请务必遵守所在国家及地区的法律法规，**在对他人通话或会议进行录音、保存或分享前，请依法告知并征得对方同意**，尊重他人隐私权。

## License

[MIT](./LICENSE)
