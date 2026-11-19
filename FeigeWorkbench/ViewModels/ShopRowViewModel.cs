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

    public bool HasWaiting => Waiting > 0;
    partial void OnWaitingChanged(int value) => OnPropertyChanged(nameof(HasWaiting));

    public void Update(ShopRow row, ShopInbox? inbox, ShopConnState? state, bool loaded, DateTimeOffset now)
    {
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
