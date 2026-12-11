using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatCallRecorder;

public sealed record WeChatCallSnapshot(
    bool HasActiveMicSession,
    bool HasActiveRenderSession,
    bool HasCallWindow,
    uint TargetProcessId,
    string? CaptureDeviceId,
    string? RenderDeviceId,
    string? ContactName);

public sealed class WeChatCallDetector
{
    private readonly AppConfig _config;
    private readonly HashSet<string> _targetNames;

    private static readonly string[] CallWindowClassHints =
    {
        "AudioWnd",
        "VoipTrayWnd",
        "ILinkVoipWnd",
        "WeChatVoip"
    };

    private static readonly string[] CallWindowTitleHints =
    {
        "微信音视频通话",
        "微信语音通话",
        "微信视频通话",
        "音视频通话",
        "语音通话",
        "视频通话",
        "多人通话",
        "Voice Call",
        "Video Call",
        "Group Call"
    };

    public WeChatCallDetector(AppConfig config)
    {
        _config = config;
        _targetNames = new HashSet<string>(
            config.TargetProcessNames.Select(n => n.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);
    }

    public WeChatCallSnapshot Probe()
    {
        uint micPid = 0;
        uint renderPid = 0;
        string? captureDeviceId = null;
        string? renderDeviceId = null;

        try
        {
            var enumerator = WasapiInterop.CreateDeviceEnumerator();
            try
            {
                (micPid, captureDeviceId) = FindActiveSessionPid(enumerator, WasapiInterop.EDataFlow.eCapture);
                (renderPid, renderDeviceId) = FindActiveSessionPid(enumerator, WasapiInterop.EDataFlow.eRender);
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Audio session probe error: {ex.Message}");
        }

        var (hasCallWindow, windowPid, contactName) = DetectCallWindow();

        // Pick the best target PID for Process Loopback:
        // Prefer the render PID (produces remote voice), fallback to mic PID or call window PID,
        // then walk up to the root WeChat/Weixin ancestor PID so PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        // captures audio across all sibling/child VoIP worker processes (important for multi-process WeChat 4.x Weixin.exe).
        uint rawPid = renderPid != 0 ? renderPid : (micPid != 0 ? micPid : windowPid);
        uint targetPid = rawPid != 0 ? ResolveRootTargetPid(rawPid) : 0;

        return new WeChatCallSnapshot(
            HasActiveMicSession: micPid != 0,
            HasActiveRenderSession: renderPid != 0,
            HasCallWindow: hasCallWindow,
            TargetProcessId: targetPid,
            CaptureDeviceId: captureDeviceId,
            RenderDeviceId: renderDeviceId,
            ContactName: contactName);
    }

    private (uint pid, string? deviceId) FindActiveSessionPid(
        WasapiInterop.IMMDeviceEnumerator enumerator,
        WasapiInterop.EDataFlow flow)
    {
        int hr = enumerator.EnumAudioEndpoints(flow, WasapiInterop.DEVICE_STATE_ACTIVE, out var collection);
        if (hr < 0 || collection == null) return (0, null);

        try
        {
            if (collection.GetCount(out uint count) < 0) return (0, null);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) < 0 || device == null) continue;
                try
                {
                    Guid iid = WasapiInterop.IID_IAudioSessionManager2;
                    if (device.Activate(ref iid, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var obj) < 0) continue;
                    if (obj is not WasapiInterop.IAudioSessionManager2 mgr) continue;
                    try
                    {
                        if (mgr.GetSessionEnumerator(out var sessionEnum) < 0 || sessionEnum == null) continue;
                        try
                        {
                            if (sessionEnum.GetCount(out int sCount) < 0) continue;
                            for (int s = 0; s < sCount; s++)
                            {
                                if (sessionEnum.GetSession(s, out var ctrl) < 0 || ctrl == null) continue;
                                try
                                {
                                    if (ctrl.GetState(out var state) < 0 || state != WasapiInterop.AudioSessionState.Active)
                                        continue;

                                    if (ctrl is WasapiInterop.IAudioSessionControl2 ctrl2 &&
                                        ctrl2.GetProcessId(out uint pid) >= 0 &&
                                        pid != 0 &&
                                        IsTargetWeChatProcess(pid))
                                    {
                                        device.GetId(out string devId);
                                        return (pid, devId);
                                    }
                                }
                                finally
                                {
                                    Marshal.ReleaseComObject(ctrl);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(sessionEnum);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(mgr);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        return (0, null);
    }

    private bool IsTargetWeChatProcess(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return _targetNames.Contains(proc.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    private uint ResolveRootTargetPid(uint pid)
    {
        try
        {
            var parentMap = BuildParentPidMap();
            uint current = pid;
            for (int depth = 0; depth < 8; depth++)
            {
                if (!parentMap.TryGetValue(current, out uint parent) || parent == 0 || parent == current)
                    break;
                if (!IsTargetWeChatProcess(parent))
                    break;
                current = parent;
            }
            return current;
        }
        catch
        {
            return pid;
        }
    }

    private static Dictionary<uint, uint> BuildParentPidMap()
    {
        var map = new Dictionary<uint, uint>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (Process32First(snap, ref entry))
            {
                do
                {
                    map[entry.th32ProcessID] = entry.th32ParentProcessID;
                }
                while (Process32Next(snap, ref entry));
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return map;
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private (bool hasCallWindow, uint pid, string? contactName) DetectCallWindow()
    {
        bool found = false;
        uint foundPid = 0;
        string? contactName = null;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || !IsTargetWeChatProcess(pid)) return true;

            string className = GetWinClassName(hWnd);
            string title = GetWinTitle(hWnd);

            bool classMatch = CallWindowClassHints.Any(h =>
                className.Contains(h, StringComparison.OrdinalIgnoreCase));
            bool titleMatch = CallWindowTitleHints.Any(h =>
                title.Contains(h, StringComparison.OrdinalIgnoreCase));

            if (classMatch || titleMatch)
            {
                found = true;
                foundPid = pid;
                contactName = ExtractContactNameFromTitle(title);
                return false; // stop enumeration
            }
            return true;
        }, IntPtr.Zero);

        return (found, foundPid, contactName);
    }

    private static string? ExtractContactNameFromTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        string trimmed = title.Trim();
        // Generic titles don't carry a contact name
        if (CallWindowTitleHints.Any(h => string.Equals(trimmed, h, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (trimmed is "微信" or "WeChat" or "Weixin")
            return null;

        // Sometimes titles look like "语音通话 - 张三" or "张三 - 语音通话"
        foreach (var hint in CallWindowTitleHints)
        {
            trimmed = trimmed.Replace(hint, "", StringComparison.OrdinalIgnoreCase);
        }
        trimmed = trimmed.Trim(' ', '-', '_', '|', '：', ':');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private static string GetWinTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWinClassName(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
