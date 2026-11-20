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
    [ObservableProperty] private string stateColor = "#C5CCD1";
    [ObservableProperty] private string stateText = "连接中";
    [ObservableProperty] private int waiting;
    [ObservableProperty] private string waitText = "";
    [ObservableProperty] private string lastLine = "";
    [ObservableProperty] private string flagText = "";
    [ObservableProperty] private bool pageLoaded;
    [ObservableProperty] private long? groupId;
    [ObservableProperty] private string agentStatusText = "";
    [ObservableProperty] private string agentStatusFore = "#6A7E89";
    [ObservableProperty] private string agentStatusBack = "#00000000";
    [ObservableProperty] private string waitColor = "#D98100";

    private static readonly string[] AvatarPalette = ["#E5683F", "#3C8DDC", "#2FA37A", "#8A63D2", "#D9497A", "#C98A12", "#2A9DB0", "#5B6FD8"];

    /// <summary>头像上显示的店名首字。</summary>
    public string Initial => Name.Length == 0 ? "店" : char.IsSurrogate(Name[0]) && Name.Length > 1 ? Name[..2] : Name[..1];

    /// <summary>按店铺 ID 固定分配的头像颜色（每次启动都一样）。</summary>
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

    public void Update(ShopRow row, ShopInbox? inbox, ShopConnState? state, AgentStatus? agentStatus, bool loaded, DateTimeOffset now)
    {
        (AgentStatusText, AgentStatusFore, AgentStatusBack) = agentStatus switch
        {
            AgentStatus.Online => ("在线", "#1E8E4E", "#E6F6EC"),
            AgentStatus.Rest => ("小休", "#B26A00", "#FFF3DF"),
            AgentStatus.Offline => ("离线", "#6A7E89", "#EEF1F3"),
            _ => ("", "#6A7E89", "#00000000"),
        };
        Name = row.ShopName;
        Agent = row.Agent;
        Note = row.Note;
        GroupId = row.GroupId;
        (StateColor, StateText) = state switch
        {
            ShopConnState.Online => ("#2EB872", "在线"),
            ShopConnState.LoginExpired => ("#F0A020", "登录失效"),
            ShopConnState.Disconnected => ("#C5CCD1", "已断开"),
            _ => ("#C5CCD1", "连接中"),
        };
        Waiting = inbox?.WaitingBuyers ?? 0;
        WaitText = inbox?.OldestWaiting is { } oldest ? FormatWait(now - oldest) : "";
        WaitColor = inbox?.OldestWaiting is { } first && now - first >= TimeSpan.FromMinutes(3) ? "#E5483F" : "#D98100";
        LastLine = Waiting > 0 ? $"{inbox!.LastNick}{(inbox.LastNick == "" ? "" : "：")}{inbox.LastPreview}" : (row.Note == "" ? "" : row.Note);
        FlagText = inbox?.Flag switch
        {
            "maybe-missed" => "掉线期间可能有遗漏，请打开核对",
            "restart" => "重启前未处理，请核对",
            _ => "",
        };
        PageLoaded = loaded;
    }

    public static string FormatWait(TimeSpan span) => span.TotalMinutes switch
    {
        < 1 => "刚刚",
        < 60 => $"等 {(int)span.TotalMinutes} 分",
        < 1440 => $"等 {(int)span.TotalHours} 小时",
        _ => $"等 {(int)span.TotalDays} 天",
    };
}
