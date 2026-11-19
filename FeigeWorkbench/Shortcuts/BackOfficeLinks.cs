using FeigeCore.Store;

namespace FeigeWorkbench.Shortcuts;

/// <summary>商家后台快捷入口。网址存在设置里（键 backOfficeLinks），平台改版时可改而不用发新版。</summary>
internal static class BackOfficeLinks
{
    public sealed record Link(string Name, string Url);

    public static readonly Link[] Defaults =
    [
        new("订单管理", "https://fxg.jinritemai.com/ffa/morder/order/list"),
        new("售后管理", "https://fxg.jinritemai.com/ffa/merchant-aftersale-workbench/aftersale/list"),
        new("评价管理", "https://fxg.jinritemai.com/ffa/maftersale/comment/review-overview"),
        new("商品管理", "https://fxg.jinritemai.com/ffa/g/list"),
    ];

    public static IReadOnlyList<Link> Load(SettingsRepository settings) =>
        settings.Get("backOfficeLinks", Defaults) is { Length: > 0 } links ? links : Defaults;
}
