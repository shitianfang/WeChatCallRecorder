# WeChatCallRecorder

Windows 电脑端微信语音 / 视频通话**全自动双声道录音 + 本地离线文字转录**工具。

> Lightweight Windows tray utility that automatically records WeChat PC voice/video calls using native WASAPI Process Loopback (isolated from other apps) and transcribes them offline with speaker separation via SenseVoice-Small.

## 为什么做这个工具

- **零封号风险**：不注入、不 Hook 微信进程内存，完全基于 Windows 系统公开音频 API（Core Audio / WASAPI）和窗口状态检测。
- **纯净无杂音**：调用 Windows 10/11 原生 **WASAPI Process Loopback**（按进程树内录），只录微信进程（支持微信 3.x `WeChat.exe` 及微信 4.x `Weixin.exe` 多进程）与本地麦克风，边打电话边放音乐或弹系统提示音都不会混入。
- **双声道精准区分说话人**：录制为 48kHz 立体声（**左声道 = 我 / 麦克风，右声道 = 对方 / 微信**），挂断后分声道离线识别再按时间轴合并，天然 100% 区分 `我` 与 `对方`。
- **100% 本地离线，免配 API Key**：基于 `sherpa-onnx` 运行 **Silero VAD + 阿里 FunAudioLLM SenseVoice-Small (int8)**，中英文混说识别准确、自带标点，纯 CPU 推理极快且不占用独立显卡显存。
- **开箱无感体验**：常驻右下角系统托盘、支持开机自启动、Windows 右下角弹窗通知（点击直接打开录音目录或文字稿）、支持自动用 FFmpeg 压缩为 M4A 省空间。

## 工作原理

```text
微信接通通话 (检测到微信进程开启麦克风会话)
   │
   ├─► 左声道: WASAPI 麦克风采集 (我)
   ├─► 右声道: WASAPI Process Loopback 按进程树内录 (对方)
   │      └─► 20ms 时间轴锁步混音对齐，输出无损立体声 WAV
   ▼
微信挂断通话 (会话结束 + 防抖确认)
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

双击运行 `setup.bat`（会自动编译程序、安装 `sherpa-onnx` 并下载本地离线模型至 `models/` 目录）。

或手动执行：

```powershell
dotnet build WeChatCallRecorder.csproj -c Release
pip install -r requirements.txt
python transcriber.py --setup
```

### 2. 启动运行

双击运行 `启动微信通话录音.bat`（或直接运行 `bin\Release\net8.0-windows\WeChatCallRecorder.exe`）。

启动后会在 Windows 右下角系统托盘出现图标：
- **绿色图标**：待机中，静默监听微信通话
- **红色图标**：正在录音
- **蓝色图标**：挂断后正在后台本地转录

右键托盘图标支持：
- **手动开始测试录音**：无需真的拨打电话即可快速测试双声道录音与本地转录
- **打开录音文件夹**：默认保存至 `文档\WeChatCallRecordings`
- **功能开关**：通话后自动本地转录、仅录微信进程声音、自动压缩 M4A、开机自动启动
- **查看运行日志**：排查设备或转录状态

## 转录输出示例

```markdown
# 微信通话记录 - 微信通话

- **通话时间**：2026-01-15 14:30:00
- **通话时长**：03:42
- **录音文件**：[20260115_143000_微信通话.m4a](./20260115_143000_微信通话.m4a)
- **本地模型**：SenseVoice-Small (int8, 离线转录耗时 8.2s)

## 对话文字稿

- **[00:01] 对方**：喂，你好，能听清楚吗？
- **[00:03] 我**：听得很清楚，没问题。
```

## 配置文件说明

首次启动会在程序同目录自动生成 `config.json`（已被 `.gitignore` 忽略，不会被提交）：

| 配置项 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `OutputDirectory` | `文档\WeChatCallRecordings` | 录音与文字稿保存路径 |
| `AutoStartOnBoot` | `true` | 是否写入当前用户开机自启项 (`HKCU\...\Run`) |
| `AutoTranscribe` | `true` | 挂断后是否自动在后台本地转录 |
| `UseProcessLoopback` | `true` | 是否仅录微信进程声音（关闭则录全部系统声音） |
| `ConvertToM4a` | `true` | 转录完成后是否用 FFmpeg 压缩为 128kbps 立体声 M4A |
| `KeepWavAfterConvert` | `false` | 转为 M4A 后是否保留原始无损 WAV |
| `StartDebounceMs` | `1500` | 检测到微信占用麦克风后的开录防抖时间（毫秒） |
| `StopDebounceMs` | `3500` | 挂断后的停录防抖时间（毫秒，防蓝牙切换误断） |
| `PythonExecutable` | `"python"` | Python 可执行文件路径（可填绝对路径） |
| `TargetProcessNames` | `["WeChat", "Weixin", "WeChatAppEx"]` | 监听的微信相关进程名 |

## 免责声明与合规提示

- 本项目仅供个人学习、备忘与效率提升使用，所有录音与语音识别均在本地完成，不上传任何数据到第三方服务器。
- 请务必遵守所在国家及地区的法律法规，**在对他人通话进行录音、保存或分享前，请依法告知并征得对方同意**，尊重他人隐私权。

## License

[MIT](./LICENSE)
