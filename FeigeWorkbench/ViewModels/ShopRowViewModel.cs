using CommunityToolkit.Mvvm.ComponentModel;
using FeigeCore.Inbox;
using FeigeCore.Store;

namespace FeigeWorkbench.ViewModels;

/// <summary>左侧店铺列表的一行。</summary>
public sealed partial class ShopRowViewModel : ObservableObject
{
    public ShopRowViewModel(string shopId) => ShopId = shopId;

    public string ShopId { get; }
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string agent = "";
    [ObservableProperty] private string note = "";
    [ObservableProperty] private string stateColor = "#CBD5E1";
    [ObservableProperty] private string stateText = "连接中";
    [ObservableProperty] private int waiting;
    [ObservableProperty] private string waitText = "";
    [ObservableProperty] private string lastLine = "";
    [ObservableProperty] private string flagText = "";
    [ObservableProperty] private bool pageLoaded;
    [ObservableProperty] private long? groupId;
    [ObservableProperty] private string agentStatusText = "";
    [ObservableProperty] private string agentStatusFore = "#667085";
    [ObservableProperty] private string agentStatusBack = "#00000000";
    [ObservableProperty] private string waitColor = "#D46B08";

    private static readonly string[] AvatarPalette =
        ["#2563EB", "#0D9488", "#7C3AED", "#DB2777", "#EA580C", "#0284C7", "#4F46E5", "#059669"];

    /// <summary>头像上显示的店名首字。</summary>
    public string Initial => Name.Length == 0 ? "店" : char.IsSurrogate(Name[0]) && Name.Length > 1 ? Name[..2] : Name[..1];

    /// <summary>按店铺 ID 固定分配的头像颜色。</summary>
    public string AvatarColor
    {
        get
        {
            uint h = 2166136261;
            foreach (var c in ShopId) h = (h ^ c) * 16777619;
            return AvatarPalette[h % (uint)AvatarPalette.Length];
        }
    }

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(Initial));

    public bool HasWaiting => Waiting > 0;
    partial void OnWaitingChanged(int value) => OnPropertyChanged(nameof(HasWaiting));

    public bool HasAgentBadge => AgentStatusText != "";
    partial void OnAgentStatusTextChanged(string value) => OnPropertyChanged(nameof(HasAgentBadge));

    public void Update(ShopRow row, ShopInbox? inbox, ShopConnState? state, AgentStatus? agentStatus, bool loaded, DateTimeOffset now)
    {
        // 正常在线时头像已有绿点，仅在小休/离线时显示状态签，保持列表清爽
        (AgentStatusText, AgentStatusFore, AgentStatusBack) = agentStatus switch
        {
            AgentStatus.Rest => ("小休", "#B54708", "#FEF0C7"),
            AgentStatus.Offline => ("离线", "#475467", "#F2F4F7"),
            _ => ("", "#667085", "#00000000"),
        };
        Name = row.ShopName;
        Agent = row.Agent;
        Note = row.Note;
        GroupId = row.GroupId;
        (StateColor, StateText) = state switch
        {
            ShopConnState.Online => ("#22C55E", "已连接"),
            ShopConnState.LoginExpired => ("#EF4444", "登录已过期"),
            ShopConnState.Disconnected => ("#F59E0B", "已断开（重连中）"),
            _ => ("#CBD5E1", "连接中"),
        };
        Waiting = inbox?.WaitingBuyers ?? 0;
        WaitText = inbox?.OldestWaiting is { } oldest ? FormatWait(now - oldest) : "";
        WaitColor = inbox?.OldestWaiting is { } first && now - first >= TimeSpan.FromMinutes(3) ? "#E5483F" : "#D46B08";
        LastLine = Waiting > 0 ? $"{inbox!.LastNick}{(inbox.LastNick == "" ? "" : "：")}{inbox.LastPreview}" : (row.Note == "" ? "" : row.Note);
        FlagText = inbox?.Flag switch
        {
            "maybe-missed" => "断线重连，请核对",
            "restart" => "待核对",
            _ => "",
        };
        PageLoaded = loaded;
    }

    public static string FormatWait(TimeSpan span) => span.TotalMinutes switch
    {
        < 1 => "刚刚",
        < 60 => $"{(int)span.TotalMinutes} 分钟",
        < 1440 => $"{(int)span.TotalHours} 小时",
        _ => $"{(int)span.TotalDays} 天",
    };
}
