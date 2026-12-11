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
    private readonly ToolStripMenuItem _appsSubMenu;
    private readonly Dictionary<string, ToolStripMenuItem> _appMenuItems = new(StringComparer.OrdinalIgnoreCase);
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
    private string _activeAppId = string.Empty;
    private string _currentAppDisplayName = "通话录音";
    private string _currentSessionTitle = "通话录音";
    private DateTime _recordingStartedAt;

    private DateTime? _callSignalFirstSeen;
    private string? _pendingAppId;
    private DateTime? _callSignalLostAt;

    private string? _lastNotificationTargetPath;

    public TrayApplicationContext(AppConfig config)
    {
        _config = config;
        _uiCtx = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _detector = new WeChatCallDetector(_config);
        _postProcessor = new PostProcessor(_config, OnTranscribingBusyChanged, OnPostProcessCompleted);

        Directory.CreateDirectory(_config.OutputDirectory);

        if (_config.AutoStartOnBoot && !AutoStartManager.IsEnabled())
        {
            AutoStartManager.SetEnabled(true);
        }

        _idleIcon = CreateStatusIcon(Color.FromArgb(7, 193, 96));           // Green: idle
        _recordingIcon = CreateStatusIcon(Color.FromArgb(230, 57, 70));     // Red: recording
        _transcribingIcon = CreateStatusIcon(Color.FromArgb(33, 150, 243)); // Blue: transcribing

        _statusItem = new ToolStripMenuItem("状态：待机中（监听通话与会议软件）") { Enabled = false };
        _manualToggleItem = new ToolStripMenuItem("手动开始测试录音", null, (_, _) => ToggleManualRecording());

        _appsSubMenu = BuildAppsSubMenu();

        _autoTranscribeItem = new ToolStripMenuItem("结束后自动本地转录 (SenseVoice)")
        {
            Checked = _config.AutoTranscribe,
            CheckOnClick = true
        };
        _autoTranscribeItem.Click += (_, _) =>
        {
            _config.AutoTranscribe = _autoTranscribeItem.Checked;
            _config.Save();
        };

        _processLoopbackItem = new ToolStripMenuItem("仅录目标软件声音（隔离其他软件杂音）")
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
        menu.Items.Add(_appsSubMenu);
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
            Text = "通话与会议自动录音 - 待机中",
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

        int enabledCount = AppProfiles.All.Count(p => _config.IsAppEnabled(p.Id));
        Logger.Info($"WeChatCallRecorder started. Apps={enabledCount}/{AppProfiles.All.Count}, Output={_config.OutputDirectory}, AutoTranscribe={_config.AutoTranscribe}, ProcessLoopback={_config.UseProcessLoopback}");

        ShowToast(
            "通话与会议自动录音已就绪",
            $"正在后台静默监听 {enabledCount} 款国内外通话与会议软件（微信/腾讯会议/飞书/钉钉/Zoom/Teams 等）。",
            ToolTipIcon.Info,
            _config.OutputDirectory);
    }

    private ToolStripMenuItem BuildAppsSubMenu()
    {
        var sub = new ToolStripMenuItem();

        var enableAll = new ToolStripMenuItem("全部开启", null, (_, _) =>
        {
            foreach (var p in AppProfiles.All)
            {
                _config.SetAppEnabled(p.Id, true);
                if (_appMenuItems.TryGetValue(p.Id, out var item)) item.Checked = true;
            }
            _config.Save();
            UpdateAppsSubMenuTitle(sub);
        });

        var wechatOnly = new ToolStripMenuItem("仅监听微信", null, (_, _) =>
        {
            foreach (var p in AppProfiles.All)
            {
                bool on = p.Id == "wechat";
                _config.SetAppEnabled(p.Id, on);
                if (_appMenuItems.TryGetValue(p.Id, out var item)) item.Checked = on;
            }
            _config.Save();
            UpdateAppsSubMenuTitle(sub);
        });

        sub.DropDownItems.Add(enableAll);
        sub.DropDownItems.Add(wechatOnly);

        AddCategoryGroup(sub, AppProfiles.CategoryDomestic);
        AddCategoryGroup(sub, AppProfiles.CategoryInternational);

        UpdateAppsSubMenuTitle(sub);
        return sub;
    }

    private void AddCategoryGroup(ToolStripMenuItem sub, string category)
    {
        sub.DropDownItems.Add(new ToolStripSeparator());
        sub.DropDownItems.Add(new ToolStripMenuItem($"── {category} ──") { Enabled = false });

        foreach (var profile in AppProfiles.All.Where(p => p.Category == category))
        {
            var item = new ToolStripMenuItem(profile.MenuLabel)
            {
                Checked = _config.IsAppEnabled(profile.Id),
                CheckOnClick = true
            };
            var capturedId = profile.Id;
            item.Click += (_, _) =>
            {
                _config.SetAppEnabled(capturedId, item.Checked);
                _config.Save();
                UpdateAppsSubMenuTitle(sub);
            };
            _appMenuItems[profile.Id] = item;
            sub.DropDownItems.Add(item);
        }
    }

    private void UpdateAppsSubMenuTitle(ToolStripMenuItem sub)
    {
        int enabledCount = AppProfiles.All.Count(p => _config.IsAppEnabled(p.Id));
        sub.Text = $"自动监听软件 ({enabledCount}/{AppProfiles.All.Count})";
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_activeRecorder != null)
        {
            UpdateStatusText();
            if (_isManualRecording) return;
        }

        CallDetectionSnapshot snap;
        try
        {
            snap = _detector.Probe(_activeRecorder != null ? _activeAppId : null);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Detector tick failed: {ex.Message}");
            return;
        }

        DateTime now = DateTime.UtcNow;

        if (_activeRecorder == null)
        {
            if (snap.ShouldStart)
            {
                if (_pendingAppId != snap.AppId)
                {
                    _pendingAppId = snap.AppId;
                    _callSignalFirstSeen = now;
                }
                else
                {
                    _callSignalFirstSeen ??= now;
                }

                if ((now - _callSignalFirstSeen.Value).TotalMilliseconds >= _config.StartDebounceMs)
                {
                    _callSignalFirstSeen = null;
                    _pendingAppId = null;
                    _callSignalLostAt = null;
                    StartRecording(snap, isManual: false);
                }
            }
            else
            {
                _callSignalFirstSeen = null;
                _pendingAppId = null;
            }
        }
        else if (!_isManualRecording)
        {
            bool sameAppContinuing = snap.ShouldContinue &&
                string.Equals(snap.AppId, _activeAppId, StringComparison.OrdinalIgnoreCase);

            if (sameAppContinuing)
            {
                _callSignalLostAt = null;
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

    private void StartRecording(CallDetectionSnapshot snap, bool isManual)
    {
        try
        {
            Directory.CreateDirectory(_config.OutputDirectory);

            _isManualRecording = isManual;
            _recordingStartedAt = DateTime.Now;
            _activeAppId = isManual ? "manual" : snap.AppId;
            _currentAppDisplayName = isManual
                ? "手动测试"
                : SanitizeFilename(string.IsNullOrWhiteSpace(snap.AppDisplayName) ? "通话录音" : snap.AppDisplayName);

            string detail = !isManual && !string.IsNullOrWhiteSpace(snap.SessionDetail)
                ? SanitizeFilename(snap.SessionDetail)
                : string.Empty;

            _currentSessionTitle = string.IsNullOrWhiteSpace(detail) ||
                string.Equals(detail, _currentAppDisplayName, StringComparison.OrdinalIgnoreCase)
                ? _currentAppDisplayName
                : $"{_currentAppDisplayName}_{detail}";

            string fileName = $"{_recordingStartedAt:yyyyMMdd_HHmmss}_{_currentSessionTitle}.wav";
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

            string triggerMode = isManual
                ? "手动"
                : (snap.HasActiveMicSession ? "麦克风触发" : "会议旁听触发");
            string captureMode = useProcessLoopback ? $"仅录 {_currentAppDisplayName} 进程 + 麦克风" : "系统声音 + 麦克风";
            Logger.Info($"Recording started ({triggerMode}): {wavPath} | App={_activeAppId} | PID={snap.TargetProcessId} | {captureMode}");

            ShowToast(
                isManual ? "测试录音已开始" : $"{_currentAppDisplayName}自动录音已开始",
                $"标题：{_currentSessionTitle}\n模式：{captureMode}（左声道=我，右声道=对方）",
                ToolTipIcon.Info,
                _config.OutputDirectory);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to start recording", ex);
            _activeRecorder?.Dispose();
            _activeRecorder = null;
            _isManualRecording = false;
            _activeAppId = string.Empty;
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
        _activeAppId = string.Empty;

        TimeSpan duration = recorder.Stop();
        recorder.Dispose();

        _manualToggleItem.Text = "手动开始测试录音";
        _trayIcon.Icon = _isTranscribing ? _transcribingIcon : _idleIcon;
        UpdateStatusText();

        string wavPath = recorder.OutputWavPath;
        string durText = FormatDuration(duration);
        Logger.Info($"Recording stopped: {wavPath} | Duration={durText}");

        string suffix = _config.AutoTranscribe
            ? "后台正在使用本地 SenseVoice 模型自动生成文字稿，完成后将再次提示。"
            : "点击此处打开录音文件夹。";

        ShowToast(
            wasManual ? "测试录音已完成" : $"{_currentAppDisplayName}录音已完成",
            $"对象：{_currentSessionTitle} | 时长：{durText}\n{suffix}",
            ToolTipIcon.Info,
            _config.OutputDirectory);

        _postProcessor.Enqueue(new RecordingJob(
            wavPath,
            _currentAppDisplayName,
            _currentSessionTitle,
            _recordingStartedAt,
            duration));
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
                    "文字稿已生成（本地离线）",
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
            status = $"状态：正在录音 ({_currentSessionTitle} {elapsed})";
            trayTip = $"正在录音: {_currentAppDisplayName} ({elapsed})";
        }
        else if (_isTranscribing)
        {
            status = "状态：待机中（后台正在本地转录...）";
            trayTip = "通话与会议自动录音 - 后台转录中";
        }
        else
        {
            status = "状态：待机中（监听通话与会议软件）";
            trayTip = "通话与会议自动录音 - 待机中";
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
        return string.IsNullOrWhiteSpace(cleaned) ? "通话录音" : cleaned;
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
