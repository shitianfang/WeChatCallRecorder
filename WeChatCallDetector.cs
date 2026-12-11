using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatCallRecorder;

public sealed record CallDetectionSnapshot(
    bool ShouldStart,
    bool ShouldContinue,
    string AppId,
    string AppDisplayName,
    bool HasActiveMicSession,
    bool HasActiveRenderSession,
    bool HasCallWindow,
    uint TargetProcessId,
    string? CaptureDeviceId,
    string? RenderDeviceId,
    string? SessionDetail);

public sealed class WeChatCallDetector
{
    private readonly AppConfig _config;

    private sealed record ActiveAudioSession(uint Pid, string ProcessName, string? DeviceId);
    private sealed record VisibleWindowInfo(uint Pid, string ProcessName, string ClassName, string Title);

    public WeChatCallDetector(AppConfig config)
    {
        _config = config;
    }

    public CallDetectionSnapshot Probe(string? activeAppId = null)
    {
        var profiles = GetEnabledProfiles();
        var pidNameCache = new Dictionary<uint, string?>();

        List<ActiveAudioSession> captureSessions = new();
        List<ActiveAudioSession> renderSessions = new();

        try
        {
            var enumerator = WasapiInterop.CreateDeviceEnumerator();
            try
            {
                captureSessions = CollectActiveSessions(enumerator, WasapiInterop.EDataFlow.eCapture, pidNameCache);
                renderSessions = CollectActiveSessions(enumerator, WasapiInterop.EDataFlow.eRender, pidNameCache);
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

        // Collect all enabled process names so EnumWindows only inspects relevant windows
        var watchedProcNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profiles)
        {
            foreach (var name in p.ProcessNames) watchedProcNames.Add(name);
        }

        var windows = CollectWatchedWindows(watchedProcNames, pidNameCache);

        CallDetectionSnapshot? best = null;
        int bestScore = -1;

        foreach (var profile in profiles)
        {
            var procSet = new HashSet<string>(profile.ProcessNames, StringComparer.OrdinalIgnoreCase);

            var cap = captureSessions.FirstOrDefault(s => procSet.Contains(s.ProcessName));
            var ren = renderSessions.FirstOrDefault(s => procSet.Contains(s.ProcessName));

            bool hasMic = cap != null;
            bool hasRender = ren != null;

            // Only inspect windows if this profile has any audio activity (or is currently being recorded)
            bool hasWindow = false;
            uint winPid = 0;
            string? detail = null;

            if (hasMic || hasRender || string.Equals(profile.Id, activeAppId, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var w in windows)
                {
                    if (!procSet.Contains(w.ProcessName)) continue;

                    bool classMatch = profile.WindowClassHints.Length > 0 &&
                        profile.WindowClassHints.Any(h => w.ClassName.Contains(h, StringComparison.OrdinalIgnoreCase));
                    bool titleMatch = profile.WindowTitleHints.Length > 0 &&
                        profile.WindowTitleHints.Any(h => w.Title.Contains(h, StringComparison.OrdinalIgnoreCase));

                    if (classMatch || titleMatch)
                    {
                        hasWindow = true;
                        winPid = w.Pid;
                        detail = ExtractDetail(w.Title, profile);
                        break;
                    }
                }
            }

            bool shouldStart = hasMic || (profile.AllowListenOnlyByWindow && hasWindow && hasRender);
            bool shouldContinue = hasMic || (hasWindow && hasRender);

            if (!shouldStart && !shouldContinue) continue;

            // Scoring: prefer currently recording app (continuity), then active mic, then listen-only
            int score = 0;
            if (string.Equals(profile.Id, activeAppId, StringComparison.OrdinalIgnoreCase)) score += 100;
            if (hasMic) score += 20;
            if (hasRender) score += 5;
            if (hasWindow) score += 3;

            if (score > bestScore)
            {
                bestScore = score;
                uint rawPid = ren?.Pid ?? cap?.Pid ?? winPid;
                uint rootPid = rawPid != 0 ? ResolveRootTargetPid(rawPid, procSet) : 0;

                string displayName = profile.DisplayName;
                if (profile.Id == "browser_meeting" && !string.IsNullOrWhiteSpace(detail))
                {
                    // Detect specific web meeting brand if present
                    displayName = DetectWebMeetingName(detail) ?? profile.DisplayName;
                }

                best = new CallDetectionSnapshot(
                    ShouldStart: shouldStart,
                    ShouldContinue: shouldContinue,
                    AppId: profile.Id,
                    AppDisplayName: displayName,
                    HasActiveMicSession: hasMic,
                    HasActiveRenderSession: hasRender,
                    HasCallWindow: hasWindow,
                    TargetProcessId: rootPid,
                    CaptureDeviceId: cap?.DeviceId,
                    RenderDeviceId: ren?.DeviceId,
                    SessionDetail: detail);
            }
        }

        return best ?? new CallDetectionSnapshot(
            ShouldStart: false,
            ShouldContinue: false,
            AppId: string.Empty,
            AppDisplayName: "通话录音",
            HasActiveMicSession: false,
            HasActiveRenderSession: false,
            HasCallWindow: false,
            TargetProcessId: 0,
            CaptureDeviceId: null,
            RenderDeviceId: null,
            SessionDetail: null);
    }

    private List<AppProfile> GetEnabledProfiles()
    {
        var list = new List<AppProfile>();
        foreach (var profile in AppProfiles.All)
        {
            if (_config.IsAppEnabled(profile.Id))
            {
                list.Add(profile);
            }
        }

        if (_config.CustomTargetProcessNames.Count > 0)
        {
            foreach (var raw in _config.CustomTargetProcessNames)
            {
                string clean = raw.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(clean)) continue;
                list.Add(new AppProfile(
                    Id: $"custom_{clean.ToLowerInvariant()}",
                    DisplayName: clean,
                    MenuLabel: clean,
                    Category: "自定义",
                    ProcessNames: new[] { clean },
                    WindowClassHints: Array.Empty<string>(),
                    WindowTitleHints: Array.Empty<string>(),
                    GenericTitleNoise: new[] { clean },
                    AllowListenOnlyByWindow: false));
            }
        }

        return list;
    }

    private static List<ActiveAudioSession> CollectActiveSessions(
        WasapiInterop.IMMDeviceEnumerator enumerator,
        WasapiInterop.EDataFlow flow,
        Dictionary<uint, string?> pidNameCache)
    {
        var result = new List<ActiveAudioSession>();
        int hr = enumerator.EnumAudioEndpoints(flow, WasapiInterop.DEVICE_STATE_ACTIVE, out var collection);
        if (hr < 0 || collection == null) return result;

        try
        {
            if (collection.GetCount(out uint count) < 0) return result;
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
                            device.GetId(out string devId);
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
                                        pid != 0)
                                    {
                                        string? procName = GetProcessNameCached(pid, pidNameCache);
                                        if (!string.IsNullOrWhiteSpace(procName))
                                        {
                                            result.Add(new ActiveAudioSession(pid, procName, devId));
                                        }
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

        return result;
    }

    private static List<VisibleWindowInfo> CollectWatchedWindows(
        HashSet<string> watchedProcNames,
        Dictionary<uint, string?> pidNameCache)
    {
        var list = new List<VisibleWindowInfo>();
        if (watchedProcNames.Count == 0) return list;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return true;

            string? procName = GetProcessNameCached(pid, pidNameCache);
            if (string.IsNullOrWhiteSpace(procName) || !watchedProcNames.Contains(procName))
                return true;

            string title = GetWinTitle(hWnd);
            string className = GetWinClassName(hWnd);
            if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(className))
            {
                list.Add(new VisibleWindowInfo(pid, procName, className, title));
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static string? GetProcessNameCached(uint pid, Dictionary<uint, string?> cache)
    {
        if (cache.TryGetValue(pid, out var cached)) return cached;
        string? name = null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            name = proc.ProcessName;
        }
        catch
        {
            // Process may have exited
        }
        cache[pid] = name;
        return name;
    }

    private static string? ExtractDetail(string title, AppProfile profile)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        string trimmed = title.Trim();

        if (profile.GenericTitleNoise.Any(n => string.Equals(trimmed, n, StringComparison.OrdinalIgnoreCase)))
            return null;

        // Replace longest noise phrases first to avoid partial leftovers
        foreach (var noise in profile.GenericTitleNoise.OrderByDescending(s => s.Length))
        {
            trimmed = trimmed.Replace(noise, "", StringComparison.OrdinalIgnoreCase);
        }

        trimmed = trimmed.Trim(' ', '-', '_', '|', '：', ':', '·', '—');
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 32)
            return null;

        return trimmed;
    }

    private static string? DetectWebMeetingName(string titleOrDetail)
    {
        if (titleOrDetail.Contains("Google Meet", StringComparison.OrdinalIgnoreCase) ||
            titleOrDetail.Contains("Meet -", StringComparison.OrdinalIgnoreCase))
            return "GoogleMeet";
        if (titleOrDetail.Contains("Zoom", StringComparison.OrdinalIgnoreCase))
            return "Zoom网页会议";
        if (titleOrDetail.Contains("腾讯会议", StringComparison.OrdinalIgnoreCase))
            return "腾讯会议网页版";
        if (titleOrDetail.Contains("飞书", StringComparison.OrdinalIgnoreCase))
            return "飞书网页会议";
        if (titleOrDetail.Contains("Teams", StringComparison.OrdinalIgnoreCase))
            return "Teams网页会议";
        if (titleOrDetail.Contains("Webex", StringComparison.OrdinalIgnoreCase))
            return "Webex网页会议";
        return null;
    }

    private static uint ResolveRootTargetPid(uint pid, HashSet<string> sameAppProcesses)
    {
        try
        {
            var parentMap = BuildParentPidMap();
            var cache = new Dictionary<uint, string?>();
            uint current = pid;
            for (int depth = 0; depth < 8; depth++)
            {
                if (!parentMap.TryGetValue(current, out uint parent) || parent == 0 || parent == current)
                    break;
                string? parentName = GetProcessNameCached(parent, cache);
                if (string.IsNullOrWhiteSpace(parentName) || !sameAppProcesses.Contains(parentName))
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
