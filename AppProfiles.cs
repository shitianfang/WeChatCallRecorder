namespace WeChatCallRecorder;

public sealed record AppProfile(
    string Id,
    string DisplayName,
    string MenuLabel,
    string Category,
    string[] ProcessNames,
    string[] WindowClassHints,
    string[] WindowTitleHints,
    string[] GenericTitleNoise,
    bool AllowListenOnlyByWindow);

public static class AppProfiles
{
    public const string CategoryDomestic = "国内常用";
    public const string CategoryInternational = "国际常用";

    public static readonly IReadOnlyList<AppProfile> All = new AppProfile[]
    {
        // ==================== 国内常用 ====================
        new(
            Id: "wechat",
            DisplayName: "微信通话",
            MenuLabel: "微信 (WeChat / Weixin)",
            Category: CategoryDomestic,
            ProcessNames: new[] { "WeChat", "Weixin", "WeChatAppEx" },
            WindowClassHints: new[] { "AudioWnd", "VoipTrayWnd", "ILinkVoipWnd", "WeChatVoip" },
            WindowTitleHints: new[]
            {
                "微信音视频通话", "微信语音通话", "微信视频通话",
                "音视频通话", "语音通话", "视频通话", "多人通话",
                "Voice Call", "Video Call", "Group Call"
            },
            GenericTitleNoise: new[]
            {
                "微信音视频通话", "微信语音通话", "微信视频通话",
                "音视频通话", "语音通话", "视频通话", "多人通话",
                "Voice Call", "Video Call", "Group Call",
                "微信", "WeChat", "Weixin"
            },
            AllowListenOnlyByWindow: false // Start on MicActive to skip incoming ringtone
        ),
        new(
            Id: "wemeet",
            DisplayName: "腾讯会议",
            MenuLabel: "腾讯会议 (VooV Meeting)",
            Category: CategoryDomestic,
            ProcessNames: new[] { "wemeetapp", "WeMeet", "VooVMeeting" },
            WindowClassHints: new[] { "WemeetMeeting", "MeetingWnd" },
            WindowTitleHints: new[] { "腾讯会议", "VooV Meeting", "会议中", "Meeting" },
            GenericTitleNoise: new[] { "腾讯会议", "VooV Meeting", "会议中", "Meeting" },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "feishu",
            DisplayName: "飞书会议",
            MenuLabel: "飞书 (Lark)",
            Category: CategoryDomestic,
            ProcessNames: new[] { "Feishu", "Lark", "FeishuMeeting", "LarkMeeting" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[]
            {
                "飞书会议", "视频会议", "语音通话", "视频通话",
                "Lark Meeting", "Video Meeting", "Voice Call", "Video Call"
            },
            GenericTitleNoise: new[]
            {
                "飞书会议", "视频会议", "语音通话", "视频通话",
                "Lark Meeting", "Video Meeting", "Voice Call", "Video Call",
                "飞书", "Lark"
            },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "dingtalk",
            DisplayName: "钉钉会议",
            MenuLabel: "钉钉 (DingTalk)",
            Category: CategoryDomestic,
            ProcessNames: new[] { "DingTalk", "DingTalkMain", "DingTalkMeeting" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[]
            {
                "钉钉会议", "视频会议", "语音会议", "语音通话", "视频通话",
                "DingTalk Meeting"
            },
            GenericTitleNoise: new[]
            {
                "钉钉会议", "视频会议", "语音会议", "语音通话", "视频通话",
                "DingTalk Meeting", "钉钉", "DingTalk"
            },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "wecom",
            DisplayName: "企业微信",
            MenuLabel: "企业微信 (WXWork)",
            Category: CategoryDomestic,
            ProcessNames: new[] { "WXWork", "WXWorkWeb" },
            WindowClassHints: new[] { "WWVoip", "AudioWnd" },
            WindowTitleHints: new[]
            {
                "企业微信会议", "腾讯会议", "视频会议", "语音通话", "视频通话",
                "语音会议", "Meeting"
            },
            GenericTitleNoise: new[]
            {
                "企业微信会议", "腾讯会议", "视频会议", "语音通话", "视频通话",
                "语音会议", "Meeting", "企业微信", "WXWork"
            },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "qq",
            DisplayName: "QQ通话",
            MenuLabel: "QQ / TIM",
            Category: CategoryDomestic,
            ProcessNames: new[] { "QQ", "QQNT", "TIM" },
            WindowClassHints: new[] { "TXGuiFoundation" },
            WindowTitleHints: new[]
            {
                "语音通话", "视频通话", "群语音", "群视频", "屏幕共享",
                "Voice Call", "Video Call"
            },
            GenericTitleNoise: new[]
            {
                "语音通话", "视频通话", "群语音", "群视频", "屏幕共享",
                "Voice Call", "Video Call", "QQ", "TIM"
            },
            AllowListenOnlyByWindow: false
        ),
        new(
            Id: "welink",
            DisplayName: "WeLink会议",
            MenuLabel: "华为 WeLink",
            Category: CategoryDomestic,
            ProcessNames: new[] { "WeLink", "CloudLink" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "会议", "通话", "Meeting", "Call" },
            GenericTitleNoise: new[] { "WeLink", "CloudLink", "会议", "通话", "Meeting", "Call" },
            AllowListenOnlyByWindow: true
        ),

        // ==================== 国际常用 ====================
        new(
            Id: "zoom",
            DisplayName: "Zoom会议",
            MenuLabel: "Zoom",
            Category: CategoryInternational,
            ProcessNames: new[] { "Zoom", "CptHost", "ZoomWorkplace" },
            WindowClassHints: new[] { "ZPContentViewWndClass", "ConfMultiTabContentWndClass" },
            WindowTitleHints: new[] { "Zoom Meeting", "Zoom Webinar", "Zoom 会议", "Zoom 网络研讨会" },
            GenericTitleNoise: new[] { "Zoom Meeting", "Zoom Webinar", "Zoom 会议", "Zoom 网络研讨会", "Zoom" },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "teams",
            DisplayName: "Teams会议",
            MenuLabel: "Microsoft Teams",
            Category: CategoryInternational,
            ProcessNames: new[] { "ms-teams", "Teams" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Meeting", "Call", "会议", "通话" },
            GenericTitleNoise: new[] { "Meeting", "Call", "会议", "通话", "Microsoft Teams" },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "browser_meeting",
            DisplayName: "网页会议",
            MenuLabel: "网页会议 (Google Meet / 浏览器会议)",
            Category: CategoryInternational,
            ProcessNames: new[] { "chrome", "msedge", "firefox", "brave", "arc" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[]
            {
                "Google Meet", "Meet -", "腾讯会议", "飞书会议", "Zoom Meeting",
                "Microsoft Teams", "Webex", "Jitsi Meet", "Whereby", "Gather"
            },
            GenericTitleNoise: new[]
            {
                "Google Meet", "Google Chrome", "Microsoft Edge", "Mozilla Firefox", "Brave", "Arc"
            },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "discord",
            DisplayName: "Discord语音",
            MenuLabel: "Discord",
            Category: CategoryInternational,
            ProcessNames: new[] { "Discord", "DiscordPTB", "DiscordCanary" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Discord" },
            GenericTitleNoise: new[] { "Discord" },
            AllowListenOnlyByWindow: false // Avoid false triggers on embedded chat videos
        ),
        new(
            Id: "slack",
            DisplayName: "Slack通话",
            MenuLabel: "Slack (Huddle)",
            Category: CategoryInternational,
            ProcessNames: new[] { "slack" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Huddle", "抱团" },
            GenericTitleNoise: new[] { "Huddle", "抱团", "Slack" },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "webex",
            DisplayName: "Webex会议",
            MenuLabel: "Cisco Webex",
            Category: CategoryInternational,
            ProcessNames: new[] { "CiscoCollabHost", "atmgr", "WebexHost", "ptoneclk" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Webex", "Meeting", "会议" },
            GenericTitleNoise: new[] { "Webex", "Cisco Webex", "Meeting", "会议" },
            AllowListenOnlyByWindow: true
        ),
        new(
            Id: "telegram",
            DisplayName: "Telegram通话",
            MenuLabel: "Telegram",
            Category: CategoryInternational,
            ProcessNames: new[] { "Telegram", "Unigram" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Call", "Voice Chat", "Video Chat", "通话", "语音聊天", "视频聊天" },
            GenericTitleNoise: new[] { "Telegram", "Unigram", "Call", "通话" },
            AllowListenOnlyByWindow: false
        ),
        new(
            Id: "whatsapp",
            DisplayName: "WhatsApp通话",
            MenuLabel: "WhatsApp",
            Category: CategoryInternational,
            ProcessNames: new[] { "WhatsApp" },
            WindowClassHints: Array.Empty<string>(),
            WindowTitleHints: new[] { "Voice call", "Video call", "语音通话", "视频通话" },
            GenericTitleNoise: new[] { "WhatsApp", "Voice call", "Video call", "语音通话", "视频通话" },
            AllowListenOnlyByWindow: false
        )
    };
}
