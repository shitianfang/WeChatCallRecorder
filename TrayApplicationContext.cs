using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace WeChatCallRecorder;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly WeChatCallDetector _detector;
    private readonly PostProcessor _postProcessor;
    private readonly NotifyIcon _trayIcon;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly SynchronizationContext _uiCtx;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _manualToggleItem;
    private readonly ToolStripMenuItem _autoTranscribeItem;
    private readonly ToolStripMenuItem _processLoopbackItem;
    private readonly ToolStripMenuItem _convertM4aItem;
    private readonly ToolStripMenuItem _autoStartItem;

    private readonly Icon _idleIcon;
    private readonly Icon _recordingIcon;
    private readonly Icon _transcribingIcon;

    private DualChannelRecorder? _activeRecorder;
    private bool _isManualRecording;
    private bool _isTranscribing;
    private string _currentContact = "微信通话";
    private DateTime _recordingStartedAt;

    private DateTime? _callSignalFirstSeen;
    private DateTime? _callSignalLostAt;

    private string? _lastNotificationTargetPath;

    public TrayApplicationContext(AppConfig config)
    {
        _config = config;
        _uiCtx = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _detector = new WeChatCallDetector(_config);
        _postProcessor = new PostProcessor(_config, OnTranscribingBusyChanged, OnPostProcessCompleted);

        Directory.CreateDirectory(_config.OutputDirectory);

        // Sync Windows auto-start registry on startup if enabled in config
        if (_config.AutoStartOnBoot && !AutoStartManager.IsEnabled())
        {
            AutoStartManager.SetEnabled(true);
        }

        _idleIcon = CreateStatusIcon(Color.FromArgb(7, 193, 96));         // WeChat green
        _recordingIcon = CreateStatusIcon(Color.FromArgb(230, 57, 70));   // Recording red
        _transcribingIcon = CreateStatusIcon(Color.FromArgb(33, 150, 243)); // Transcribing blue

        _statusItem = new ToolStripMenuItem("状态：待机中（自动监听微信通话）") { Enabled = false };
        _manualToggleItem = new ToolStripMenuItem("手动开始测试录音", null, (_, _) => ToggleManualRecording());

        _autoTranscribeItem = new ToolStripMenuItem("通话后自动本地转录 (SenseVoice)")
        {
            Checked = _config.AutoTranscribe,
            CheckOnClick = true
        };
        _autoTranscribeItem.Click += (_, _) =>
        {
            _config.AutoTranscribe = _autoTranscribeItem.Checked;
            _config.Save();
        };

        _processLoopbackItem = new ToolStripMenuItem("仅录微信进程声音（隔离其他软件杂音）")
        {
            Checked = _config.UseProcessLoopback,
            CheckOnClick = true
        };
        _processLoopbackItem.Click += (_, _) =>
        {
            _config.UseProcessLoopback = _processLoopbackItem.Checked;
            _config.Save();
        };

        _convertM4aItem = new ToolStripMenuItem("录音自动压缩为 M4A（省空间）")
        {
            Checked = _config.ConvertToM4a,
            CheckOnClick = true
        };
        _convertM4aItem.Click += (_, _) =>
        {
            _config.ConvertToM4a = _convertM4aItem.Checked;
            _config.Save();
        };

        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            Checked = AutoStartManager.IsEnabled(),
            CheckOnClick = true
        };
        _autoStartItem.Click += (_, _) =>
        {
            bool ok = AutoStartManager.SetEnabled(_autoStartItem.Checked);
            if (!ok)
            {
                _autoStartItem.Checked = AutoStartManager.IsEnabled();
            }
            _config.AutoStartOnBoot = _autoStartItem.Checked;
            _config.Save();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_manualToggleItem);
        menu.Items.Add(new ToolStripMenuItem("打开录音文件夹", null, (_, _) => OpenPath(_config.OutputDirectory)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoTranscribeItem);
        menu.Items.Add(_processLoopbackItem);
        menu.Items.Add(_convertM4aItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("查看运行日志", null, (_, _) => OpenPath(Logger.LogPath)));
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => ExitApplication()));

        _trayIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "微信通话自动录音 - 待机中",
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.DoubleClick += (_, _) => OpenPath(_config.OutputDirectory);
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            var target = _lastNotificationTargetPath ?? _config.OutputDirectory;
            OpenPath(target);
        };

        _pollTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();

        Logger.Info($"WeChatCallRecorder started. Output={_config.OutputDirectory}, AutoTranscribe={_config.AutoTranscribe}, ProcessLoopback={_config.UseProcessLoopback}");

        ShowToast(
            "微信通话自动录音已就绪",
            "正在后台静默监听微信语音/视频通话，通话接通时将自动开始录音。",
            ToolTipIcon.Info,
            _config.OutputDirectory);
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_activeRecorder != null)
        {
            UpdateStatusText();
            if (_isManualRecording) return;
        }

        WeChatCallSnapshot snap;
        try
        {
            snap = _detector.Probe();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Detector tick failed: {ex.Message}");
            return;
        }

        // Start signal: WeChat actively opened a Microphone Capture session (means call actually connected, skips ringtone!)
        bool startActive = snap.HasActiveMicSession;

        // Continue signal: keep recording while WeChat uses Mic OR (call window open AND WeChat audio render active, e.g. user muted mic in-app)
        bool continueActive = snap.HasActiveMicSession || (snap.HasCallWindow && snap.HasActiveRenderSession);

        DateTime now = DateTime.UtcNow;

        if (_activeRecorder == null)
        {
            if (startActive)
            {
                _callSignalFirstSeen ??= now;
                if ((now - _callSignalFirstSeen.Value).TotalMilliseconds >= _config.StartDebounceMs)
                {
                    _callSignalFirstSeen = null;
                    _callSignalLostAt = null;
                    StartRecording(snap, isManual: false);
                }
            }
            else
            {
                _callSignalFirstSeen = null;
            }
        }
        else if (!_isManualRecording)
        {
            if (continueActive)
            {
                _callSignalLostAt = null;
                if (!string.IsNullOrWhiteSpace(snap.ContactName) && _currentContact == "微信通话")
                {
                    _currentContact = SanitizeFilename(snap.ContactName);
                }
            }
            else
            {
                _callSignalLostAt ??= now;
                if ((now - _callSignalLostAt.Value).TotalMilliseconds >= _config.StopDebounceMs)
                {
                    _callSignalLostAt = null;
                    StopRecording();
                }
            }
        }
    }

    private void ToggleManualRecording()
    {
        if (_activeRecorder == null)
        {
            var snap = _detector.Probe();
            StartRecording(snap, isManual: true);
        }
        else
        {
            StopRecording();
        }
    }

    private void StartRecording(WeChatCallSnapshot snap, bool isManual)
    {
        try
        {
            Directory.CreateDirectory(_config.OutputDirectory);

            _isManualRecording = isManual;
            _recordingStartedAt = DateTime.Now;
            _currentContact = isManual
                ? "手动测试"
                : SanitizeFilename(string.IsNullOrWhiteSpace(snap.ContactName) ? "微信通话" : snap.ContactName);

            string fileName = $"{_recordingStartedAt:yyyyMMdd_HHmmss}_{_currentContact}.wav";
            string wavPath = Path.Combine(_config.OutputDirectory, fileName);

            bool useProcessLoopback = _config.UseProcessLoopback && snap.TargetProcessId != 0;
            _activeRecorder = new DualChannelRecorder(
                wavPath,
                snap.TargetProcessId,
                useProcessLoopback,
                snap.CaptureDeviceId,
                snap.RenderDeviceId);

            _activeRecorder.Start();

            _manualToggleItem.Text = "停止当前录音";
            _trayIcon.Icon = _recordingIcon;
            UpdateStatusText();

            string modeDesc = useProcessLoopback ? "仅录微信进程 + 麦克风" : "系统声音 + 麦克风";
            Logger.Info($"Recording started ({(isManual ? "Manual" : "Auto")}): {wavPath} | PID={snap.TargetProcessId} | {modeDesc}");

            ShowToast(
                isManual ? "测试录音已开始" : "微信通话自动录音已开始",
                $"对象：{_currentContact}\n模式：{modeDesc}（左声道=自己，右声道=对方）",
                ToolTipIcon.Info,
                _config.OutputDirectory);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to start recording", ex);
            _activeRecorder?.Dispose();
            _activeRecorder = null;
            _isManualRecording = false;
            ShowToast("启动录音失败", ex.Message, ToolTipIcon.Error, Logger.LogPath);
        }
    }

    private void StopRecording()
    {
        if (_activeRecorder == null) return;

        var recorder = _activeRecorder;
        _activeRecorder = null;
        bool wasManual = _isManualRecording;
        _isManualRecording = false;

        TimeSpan duration = recorder.Stop();
        recorder.Dispose();

        _manualToggleItem.Text = "手动开始测试录音";
        _trayIcon.Icon = _isTranscribing ? _transcribingIcon : _idleIcon;
        UpdateStatusText();

        string wavPath = recorder.OutputWavPath;
        string durText = FormatDuration(duration);
        Logger.Info($"Recording stopped: {wavPath} | Duration={durText}");

        string suffix = _config.AutoTranscribe
            ? "后台正在使用本地模型自动生成文字稿，完成后将再次提示。"
            : "点击此处打开录音文件夹。";

        ShowToast(
            wasManual ? "测试录音已完成" : "微信通话录音已完成",
            $"对象：{_currentContact} | 时长：{durText}\n{suffix}",
            ToolTipIcon.Info,
            _config.OutputDirectory);

        _postProcessor.Enqueue(new RecordingJob(wavPath, _currentContact, _recordingStartedAt, duration));
    }

    private void OnTranscribingBusyChanged(bool busy)
    {
        _uiCtx.Post(_ =>
        {
            _isTranscribing = busy;
            if (_activeRecorder == null)
            {
                _trayIcon.Icon = busy ? _transcribingIcon : _idleIcon;
            }
            UpdateStatusText();
        }, null);
    }

    private void OnPostProcessCompleted(PostProcessResult result)
    {
        _uiCtx.Post(_ =>
        {
            if (result.Transcribed && !string.IsNullOrWhiteSpace(result.TranscriptPath))
            {
                ShowToast(
                    "通话文字稿已生成（本地离线）",
                    $"文件：{Path.GetFileName(result.TranscriptPath)}\n点击此处直接查看对话记录。",
                    ToolTipIcon.Info,
                    result.TranscriptPath);
            }
            else if (_config.AutoTranscribe && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ShowToast(
                    "录音已保存，但本地转录失败",
                    $"{TrimForToast(result.ErrorMessage)}\n音频已保存在录音目录，点击查看日志。",
                    ToolTipIcon.Warning,
                    Logger.LogPath);
            }
        }, null);
    }

    private void UpdateStatusText()
    {
        string status;
        string trayTip;

        if (_activeRecorder != null)
        {
            string elapsed = FormatDuration(_activeRecorder.Elapsed);
            status = $"状态：正在录音 ({_currentContact} {elapsed})";
            trayTip = $"正在录音: {_currentContact} ({elapsed})";
        }
        else if (_isTranscribing)
        {
            status = "状态：待机中（后台正在本地转录...）";
            trayTip = "微信通话自动录音 - 后台转录中";
        }
        else
        {
            status = "状态：待机中（自动监听微信通话）";
            trayTip = "微信通话自动录音 - 待机中";
        }

        _statusItem.Text = status;
        _trayIcon.Text = trayTip.Length > 63 ? trayTip[..63] : trayTip;
    }

    private void ShowToast(string title, string message, ToolTipIcon icon, string? clickTargetPath)
    {
        _lastNotificationTargetPath = clickTargetPath;
        _trayIcon.BalloonTipTitle = title;
        _trayIcon.BalloonTipText = message;
        _trayIcon.BalloonTipIcon = icon;
        _trayIcon.ShowBalloonTip(5000);
    }

    private static string FormatDuration(TimeSpan ts)
    {
        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss")
            : ts.ToString(@"mm\:ss");
    }

    private static string SanitizeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "微信通话" : cleaned;
    }

    private static string TrimForToast(string text)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > 100 ? singleLine[..100] + "..." : singleLine;
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (Directory.Exists(path) || File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open path '{path}': {ex.Message}");
        }
    }

    private static Icon CreateStatusIcon(Color fill)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using (var brush = new SolidBrush(fill))
        {
            g.FillEllipse(brush, 2, 2, 28, 28);
        }
        using (var white = new SolidBrush(Color.White))
        using (var pen = new Pen(Color.White, 2.4f))
        {
            // Minimalist microphone glyph
            g.FillRectangle(white, 13, 8, 6, 10);
            g.FillEllipse(white, 13, 6, 6, 6);
            g.FillEllipse(white, 13, 14, 6, 6);
            g.DrawArc(pen, 10, 12, 12, 10, 0, 180);
            g.DrawLine(pen, 16, 22, 16, 26);
            g.DrawLine(pen, 12, 26, 20, 26);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void ExitApplication()
    {
        _pollTimer.Stop();
        if (_activeRecorder != null)
        {
            StopRecording();
        }
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _idleIcon.Dispose();
        _recordingIcon.Dispose();
        _transcribingIcon.Dispose();
        _postProcessor.Dispose();
        Logger.Info("WeChatCallRecorder exited.");
        ExitThread();
    }
}
