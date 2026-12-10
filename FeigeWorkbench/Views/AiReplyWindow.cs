using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FeigeCore.AiReply;
using FeigeCore.BreakReply;
using FeigeCore.Store;
using Microsoft.Win32;

namespace FeigeWorkbench.Views;

/// <summary>自动回复设置窗口（常规设置 / 关键词规则 / AI 回复 / 回复测试）。</summary>
internal sealed class AiReplyWindow : Window
{
    private static readonly string[] Hours = Enumerable.Range(0, 24).Select(h => h.ToString("00")).ToArray();
    private static readonly string[] Minutes = Enumerable.Range(0, 12).Select(m => (m * 5).ToString("00")).ToArray();
    private static readonly int[] MaxTurnChoices = [3, 6, 10, 15, 20];
    private static readonly (string Id, string Name)[] Providers =
    [
        ("qianwen", "阿里云百炼 (Qwen3.7-Flash)"),
        ("deepseek", "DeepSeek"),
        ("doubao", "火山方舟 (豆包)"),
        ("custom", "自定义兼容接口"),
    ];

    private sealed record ShopOption(string ShopId, string DisplayName);

    private sealed class RuleRowVm : INotifyPropertyChanged
    {
        private bool selected;
        private bool enabled;
        private string shopId = "";
        private string shopName = "全部店铺";
        private string keywords = "";
        private bool exactMatch;
        private string replies = "";

        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];

        public bool Selected { get => selected; set { selected = value; Notify(nameof(Selected)); } }
        public bool Enabled { get => enabled; set { enabled = value; Notify(nameof(Enabled)); } }
        public string ShopId { get => shopId; set { shopId = value; Notify(nameof(ShopId)); } }
        public string ShopName { get => shopName; set { shopName = value; Notify(nameof(ShopName)); } }
        public string Keywords { get => keywords; set { keywords = value; Notify(nameof(Keywords)); } }
        public bool ExactMatch { get => exactMatch; set { exactMatch = value; Notify(nameof(ExactMatch)); Notify(nameof(MatchTypeText)); } }
        public string MatchTypeText => ExactMatch ? "完全" : "包含";
        public string Replies { get => replies; set { replies = value; Notify(nameof(Replies)); } }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

        public static RuleRowVm From(KeywordRule r) => new()
        {
            Id = r.Id,
            Enabled = r.Enabled,
            ShopId = r.ShopId,
            ShopName = string.IsNullOrWhiteSpace(r.ShopName) ? "全部店铺" : r.ShopName,
            Keywords = r.Keywords,
            ExactMatch = r.ExactMatch,
            Replies = r.Replies,
        };

        public KeywordRule ToModel() => new()
        {
            Id = Id,
            Enabled = Enabled,
            ShopId = ShopId,
            ShopName = string.IsNullOrWhiteSpace(ShopName) ? "全部店铺" : ShopName,
            Keywords = Keywords.Trim(),
            ExactMatch = ExactMatch,
            Replies = Replies.Trim(),
        };
    }

    private readonly HttpClient http;
    private readonly IReadOnlyList<ShopRow> allShops;
    private readonly List<ShopOption> shopOptions;
    private readonly List<ShopAiProfile> overrides;
    private readonly ObservableCollection<RuleRowVm> ruleRows = [];
    private readonly ICollectionView ruleView;

    // ── 顶栏总开关 & Tab 1 控件 ──
    private readonly CheckBox enabled = new() { Content = "启用自动回复", FontWeight = FontWeights.SemiBold };
    private readonly RadioButton modeRestOnly = new() { Content = "仅休息时段启用", GroupName = "AiTimeMode", Margin = new Thickness(0, 0, 28, 0) };
    private readonly RadioButton modeAllDay = new() { Content = "全天启用（休息时段自动切换休息话术）", GroupName = "AiTimeMode" };
    private readonly StackPanel periodRows = new();
    private readonly CheckBox restPureComfortCheck = new() { Content = "休息时段仅发休息留言话术（不启用关键词与 AI 问答）", Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox pureAiModeCheck = new()
    {
        Content = "纯 AI 全程回复模式（跳过关键词匹配与转人工停回，强制找人工/情绪激动也由 AI 全程多样化礼貌安抚，不限轮数）",
        FontWeight = FontWeights.SemiBold,
    };
    private readonly CheckBox pureAiRestCheck = new()
    {
        Content = "休息时段结合休息时间回复（自动带入几点恢复上班；取消勾选则全天按正常在岗口径回复，不提休息）",
        Margin = new Thickness(24, 7, 0, 0),
    };
    private readonly CheckBox enableKeywordRulesCheck = new() { Content = "启用关键词匹配", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private readonly TextBlock liveStageBadge = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private readonly CheckBox comfortCheck = new() { Content = "转人工或等待时发送安抚话术" };
    private readonly TextBox handoffTextBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 44, Tag = "多条用 # 分隔随机发送" };
    private readonly TextBox restComfortBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 44, Tag = "多条用 # 分隔随机发送" };
    private readonly CheckBox useAiFallbackCheck = new() { Content = "未匹配关键词时使用 AI 回复", Margin = new Thickness(0, 0, 24, 0) };
    private readonly CheckBox sendUnmatchedCheck = new() { Content = "未开 AI 时在岗也发安抚话术（休息时段默认发休息留言）" };

    private readonly CheckBox trafficGuardCheck = new() { Content = "拦截站外导流词" };
    private readonly TextBox trafficKwBox = new() { Tag = "多个词用 # 分隔" };
    private readonly TextBox trafficReplyBox = new() { Tag = "多条用 # 分隔随机发送" };

    private readonly CheckBox emojiReplyCheck = new() { Content = "仅发表情自动回表情", Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBox emojiReplyBox = new() { Tag = "如：[微笑] # [玫瑰]" };

    private readonly CheckBox mediaReplyCheck = new() { Content = "纯图片/视频引导打字描述", Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBox mediaReplyBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 42, Tag = "多条用 # 分隔随机发送" };

    private readonly CheckBox goodsCardReplyCheck = new() { Content = "仅发商品卡片自动迎客回复（纯 AI 模式下由 AI 结合商品标题迎客）", Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBox goodsCardReplyBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 42, Tag = "多条用 # 分隔随机发送" };

    private readonly CheckBox phoneInterceptCheck = new() { Content = "包含手机号时转人工" };
    private readonly TextBox exactHandoffBox = new() { Tag = "单发短词用 # 分隔，如：人工 # 真人" };
    private readonly TextBox handoffKwBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 58, Tag = "关键词用 # 分隔" };

    // ── Tab 2 控件 ──
    private readonly ComboBox addShopBox = new() { Width = 140, DisplayMemberPath = "DisplayName" };
    private readonly ComboBox addMatchBox = new() { Width = 92, ItemsSource = new[] { "包含匹配", "完全匹配" }, SelectedIndex = 0 };
    private readonly TextBox addKwBox = new() { Tag = "# 表“或”，+ 表“且”（例：质量#品质 + 好吗）" };
    private readonly TextBox addReplyBox = new() { Tag = "回复内容，多条用 # 分隔随机发送" };
    private readonly TextBox ruleSearchBox = new() { Width = 200, Tag = "搜索关键词或回复" };
    private readonly TextBlock ruleCountLabel = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85)), Margin = new Thickness(8, 0, 0, 0), FontSize = 12 };
    private readonly DataGrid ruleGrid = new();

    // ── Tab 3 控件 ──
    private readonly ComboBox providerBox = new();
    private readonly TextBox baseUrlBox = new() { Tag = "https://..." };
    private readonly TextBox modelBox = new() { Tag = "如 qwen3.7-flash" };
    private readonly PasswordBox apiKeyBox = new();
    private readonly Button testBtn = new() { Content = "测试连接", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock testState = new() { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    private readonly TextBox mainGoodsBox = new() { Tag = "留空则结合买家商品卡片标题回答" };
    private readonly TextBox shipFromBox = new() { Tag = "留空默认多合作仓就近发货" };
    private readonly TextBox shipTimeBox = new() { Tag = "如：现货48小时内发出" };
    private readonly TextBox extraRulesBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48, Tag = "留空默认普通地区包邮、择优发合作快递、支持7天无理由" };
    private readonly TextBox faqBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 68, Tag = "每行一条常见问答（可选）" };
    private readonly ComboBox shopPickBox = new() { Width = 240, DisplayMemberPath = "ShopName" };
    private readonly StackPanel overridesPanel = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly ComboBox maxTurnsBox = new() { Width = 72 };
    private readonly TextBox promptExtraBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 44, Tag = "额外约束或语气要求（可选）" };

    // ── Tab 4 控件 ──
    private readonly ComboBox simShopBox = new() { Width = 180, DisplayMemberPath = "DisplayName" };
    private readonly ComboBox simTimeBox = new() { Width = 130, ItemsSource = new[] { "在岗时段", "休息时段" }, SelectedIndex = 0 };
    private readonly ScrollViewer simScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly StackPanel simChatPanel = new() { Margin = new Thickness(16) };
    private readonly TextBox simInputBox = new() { Padding = new Thickness(10, 6, 10, 6), Tag = "输入买家消息，按 Enter 发送测试" };
    private readonly Button simSendBtn = new() { Content = "发送", Width = 80, Margin = new Thickness(8, 0, 0, 0) };
    private readonly List<MessageRow> simHistory = [];
    private bool simPaused;
    private bool simLastWasRest;
    private string simLastComfort = "";
    private int simFollowUpCount;
    private readonly TabControl tabs = new();

    private readonly bool initialManualRest;
    private string currentProvider;
    private bool initializing = true;

    public AiReplySettings? Result { get; private set; }
    public string? ApiKeyResult { get; private set; }

    public AiReplyWindow(AiReplySettings s, string existingApiKey, IReadOnlyList<ShopRow> shops, HttpClient http)
    {
        this.http = http;
        allShops = shops;
        shopOptions = [new ShopOption("", "全部店铺"), .. shops.Select(x => new ShopOption(x.ShopId, x.ShopName))];
        overrides = s.ShopOverrides.ToList();
        initialManualRest = s.ManualRestMode;
        currentProvider = string.IsNullOrWhiteSpace(s.Provider) ? "qianwen" : s.Provider;

        if (Application.Current?.TryFindResource("SwitchCheckBox") is Style switchStyle)
            enabled.Style = switchStyle;
        if (Application.Current?.TryFindResource("SearchBox") is Style searchStyle)
            ruleSearchBox.Style = searchStyle;
        if (Application.Current?.TryFindResource("AccentButton") is Style accentStyle)
            simSendBtn.Style = accentStyle;

        foreach (var r in s.EffectiveKeywordRules())
            ruleRows.Add(RuleRowVm.From(r));

        ruleView = CollectionViewSource.GetDefaultView(ruleRows);
        ruleView.Filter = FilterRuleRow;

        Title = "自动回复设置";
        Width = 940;
        Height = 760;
        MinWidth = 800;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));

        LoadFieldsFromSettings(s, existingApiKey);

        var outer = new DockPanel();
        outer.Children.Add(BuildFooter());

        // 顶栏叠加总开关在 Tab 栏右侧
        var mainGrid = new Grid();
        tabs.Items.Add(new TabItem { Header = "常规设置", Content = BuildTab1General() });
        tabs.Items.Add(new TabItem { Header = "关键词规则", Content = BuildTab2KeywordRules() });
        tabs.Items.Add(new TabItem { Header = "AI 回复", Content = BuildTab3AiConfig() });
        tabs.Items.Add(new TabItem { Header = "回复测试", Content = BuildTab4Simulator() });
        mainGrid.Children.Add(tabs);

        var switchHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 11, 20, 0),
        };
        switchHost.Child = enabled;
        mainGrid.Children.Add(switchHost);

        outer.Children.Add(mainGrid);
        Content = outer;
        UpdateRuleCountLabel();
        ResetSimWelcome();
        initializing = false;
        UpdateLiveStageBadge();
    }

    private void LoadFieldsFromSettings(AiReplySettings s, string existingApiKey)
    {
        enabled.IsChecked = s.Enabled;
        modeAllDay.IsChecked = s.AllDay;
        modeRestOnly.IsChecked = !s.AllDay;
        restPureComfortCheck.IsChecked = s.RestPureComfortMode && !s.PureAiMode;
        pureAiModeCheck.IsChecked = s.PureAiMode;
        pureAiRestCheck.IsChecked = s.PureAiUseRestSchedule;
        pureAiRestCheck.Visibility = s.PureAiMode ? Visibility.Visible : Visibility.Collapsed;
        enableKeywordRulesCheck.IsChecked = s.EnableKeywordRules;

        enabled.Checked += (_, _) => UpdateLiveStageBadge();
        enabled.Unchecked += (_, _) => UpdateLiveStageBadge();
        modeAllDay.Checked += (_, _) => UpdateLiveStageBadge();
        modeRestOnly.Checked += (_, _) => UpdateLiveStageBadge();
        restPureComfortCheck.Checked += (_, _) =>
        {
            if (!initializing && restPureComfortCheck.IsChecked == true) pureAiModeCheck.IsChecked = false;
            UpdateLiveStageBadge();
        };
        restPureComfortCheck.Unchecked += (_, _) => UpdateLiveStageBadge();
        pureAiModeCheck.Checked += (_, _) =>
        {
            pureAiRestCheck.Visibility = Visibility.Visible;
            if (!initializing)
            {
                restPureComfortCheck.IsChecked = false;
                useAiFallbackCheck.IsChecked = true;
            }
            UpdateLiveStageBadge();
        };
        pureAiModeCheck.Unchecked += (_, _) =>
        {
            pureAiRestCheck.Visibility = Visibility.Collapsed;
            UpdateLiveStageBadge();
        };

        var (periods, _) = BreakSchedule.Parse(s.Periods);
        foreach (var p in periods) AddPeriodRow(p);
        if (periods.Count == 0)
        {
            AddPeriodRow(new BreakPeriod(new TimeOnly(12, 0), new TimeOnly(14, 0)));
            AddPeriodRow(new BreakPeriod(new TimeOnly(18, 0), new TimeOnly(19, 0)));
            AddPeriodRow(new BreakPeriod(new TimeOnly(22, 0), new TimeOnly(8, 0)));
        }

        comfortCheck.IsChecked = s.SendHandoffComfort;
        handoffTextBox.Text = s.HandoffText;
        restComfortBox.Text = s.RestComfortText;
        useAiFallbackCheck.IsChecked = s.UseAiFallback;
        sendUnmatchedCheck.IsChecked = s.SendUnmatchedFallback;

        trafficGuardCheck.IsChecked = s.EnableTrafficGuard;
        trafficKwBox.Text = s.TrafficKeywords;
        trafficReplyBox.Text = s.TrafficReplies;

        emojiReplyCheck.IsChecked = s.EnableEmojiReply;
        emojiReplyBox.Text = s.EmojiReplies;

        mediaReplyCheck.IsChecked = s.EnableMediaReply;
        mediaReplyBox.Text = s.MediaReplies;

        goodsCardReplyCheck.IsChecked = s.EnableGoodsCardReply;
        goodsCardReplyBox.Text = s.GoodsCardReplies;

        phoneInterceptCheck.IsChecked = s.InterceptPhoneNumber;
        exactHandoffBox.Text = s.ExactHandoffWordsText;
        handoffKwBox.Text = s.HandoffKeywordsText;

        providerBox.ItemsSource = Providers.Select(p => p.Name).ToArray();
        var pIdx = Array.FindIndex(Providers, p => p.Id == currentProvider);
        providerBox.SelectedIndex = pIdx >= 0 ? pIdx : 0;
        providerBox.SelectionChanged += Provider_Changed;

        baseUrlBox.Text = s.BaseUrl;
        modelBox.Text = s.Model;
        apiKeyBox.Password = existingApiKey;

        mainGoodsBox.Text = s.MainGoods;
        shipFromBox.Text = s.ShipFrom;
        shipTimeBox.Text = s.ShipTime;
        extraRulesBox.Text = s.ExtraRules;
        faqBox.Text = s.Faq;

        maxTurnsBox.ItemsSource = MaxTurnChoices.Contains(s.MaxConsecutiveReplies)
            ? MaxTurnChoices
            : MaxTurnChoices.Append(s.MaxConsecutiveReplies).Order().ToArray();
        maxTurnsBox.SelectedItem = Math.Max(1, s.MaxConsecutiveReplies);
        promptExtraBox.Text = s.SystemPromptExtra;

        shopPickBox.ItemsSource = allShops;
        if (allShops.Count > 0) shopPickBox.SelectedIndex = 0;
        RenderOverrides();
    }

    private Border BuildFooter()
    {
        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 10, 20, 10),
        };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 84, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "保存", IsDefault = true, Width = 92 };
        save.Click += (_, _) => Save();
        rightBtns.Children.Add(cancel);
        rightBtns.Children.Add(save);
        footer.Child = rightBtns;
        DockPanel.SetDock(footer, Dock.Bottom);
        return footer;
    }

    // ─────────────────── Tab 1：常规设置 ───────────────────

    private UIElement BuildTab1General()
    {
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 20), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };

        var card1 = new StackPanel();
        var hdr1 = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(liveStageBadge, Dock.Right);
        hdr1.Children.Add(liveStageBadge);
        hdr1.Children.Add(new TextBlock
        {
            Text = "生效时段",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        card1.Children.Add(hdr1);

        var modeRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        modeRow.Children.Add(modeRestOnly);
        modeRow.Children.Add(modeAllDay);
        card1.Children.Add(modeRow);
        card1.Children.Add(FieldLabel("客服休息时段", top: 0));
        card1.Children.Add(periodRows);
        var periodBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var addPeriod = new Button { Content = "＋ 添加时段", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0) };
        addPeriod.Click += (_, _) => { AddPeriodRow(new BreakPeriod(new TimeOnly(18, 0), new TimeOnly(19, 0))); UpdateLiveStageBadge(); };
        var presetPeriod = new Button { Content = "填入三班休息（12-14 / 18-19 / 22-10）", Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
        presetPeriod.Click += (_, _) =>
        {
            periodRows.Children.Clear();
            AddPeriodRow(new BreakPeriod(new TimeOnly(12, 0), new TimeOnly(14, 0)));
            AddPeriodRow(new BreakPeriod(new TimeOnly(18, 0), new TimeOnly(19, 0)));
            AddPeriodRow(new BreakPeriod(new TimeOnly(22, 0), new TimeOnly(10, 0)));
            UpdateLiveStageBadge();
        };
        periodBtns.Children.Add(addPeriod);
        periodBtns.Children.Add(presetPeriod);
        card1.Children.Add(periodBtns);
        card1.Children.Add(restPureComfortCheck);
        var pureAiInner = new StackPanel();
        pureAiInner.Children.Add(pureAiModeCheck);
        pureAiInner.Children.Add(pureAiRestCheck);
        var pureAiBox = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(12, 9, 12, 9),
            Background = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = pureAiInner,
        };
        card1.Children.Add(pureAiBox);
        body.Children.Add(WrapCard(card1));

        var card2 = Card("兜底与转人工话术", "多条用 # 分隔可随机轮换");
        card2.Children.Add(comfortCheck);
        card2.Children.Add(FieldLabel("在岗安抚话术"));
        card2.Children.Add(handoffTextBox);
        card2.Children.Add(FieldLabel("休息留言话术"));
        card2.Children.Add(restComfortBox);
        card2.Children.Add(Divider());
        var fallbackRow = new WrapPanel { Orientation = Orientation.Horizontal };
        fallbackRow.Children.Add(useAiFallbackCheck);
        fallbackRow.Children.Add(sendUnmatchedCheck);
        card2.Children.Add(fallbackRow);
        body.Children.Add(WrapCard(card2));

        var card3 = Card("特殊消息");
        card3.Children.Add(trafficGuardCheck);
        var tfGrid = TwoColGrid(FieldBlock("导流敏感词", trafficKwBox), FieldBlock("拒绝回复语", trafficReplyBox));
        tfGrid.Margin = new Thickness(24, 6, 0, 0);
        card3.Children.Add(tfGrid);

        card3.Children.Add(emojiReplyCheck);
        var emWrap = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        emWrap.Children.Add(emojiReplyBox);
        card3.Children.Add(emWrap);

        card3.Children.Add(mediaReplyCheck);
        var mdWrap = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        mdWrap.Children.Add(mediaReplyBox);
        card3.Children.Add(mdWrap);

        card3.Children.Add(goodsCardReplyCheck);
        var gcWrap = new StackPanel { Margin = new Thickness(24, 6, 0, 0) };
        gcWrap.Children.Add(goodsCardReplyBox);
        card3.Children.Add(gcWrap);
        body.Children.Add(WrapCard(card3));

        var card4 = new StackPanel();
        var hdr4 = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var resetGuardBtn = new Button { Content = "恢复默认", Padding = new Thickness(10, 2, 10, 2), MinHeight = 26, FontSize = 12 };
        DockPanel.SetDock(resetGuardBtn, Dock.Right);
        resetGuardBtn.Click += (_, _) =>
        {
            phoneInterceptCheck.IsChecked = true;
            exactHandoffBox.Text = AiReplySettings.DefaultExactHandoffWords;
            handoffKwBox.Text = AiReplySettings.DefaultHandoffKeywords;
        };
        hdr4.Children.Add(resetGuardBtn);
        hdr4.Children.Add(new TextBlock
        {
            Text = "转人工触发词",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        card4.Children.Add(hdr4);
        card4.Children.Add(phoneInterceptCheck);
        card4.Children.Add(FieldLabel("单发完全匹配词"));
        card4.Children.Add(exactHandoffBox);
        card4.Children.Add(FieldLabel("包含触发关键词"));
        card4.Children.Add(handoffKwBox);
        body.Children.Add(WrapCard(card4));

        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    // ─────────────────── Tab 2：关键词规则 ───────────────────

    private UIElement BuildTab2KeywordRules()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };

        // 顶部紧凑新增卡片
        var addBoxBorder = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var addGrid = new Grid();
        addGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        addGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        addGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        addShopBox.ItemsSource = shopOptions;
        addShopBox.SelectedIndex = 0;

        var row0 = new DockPanel();
        row0.Children.Add(addShopBox);
        addMatchBox.Margin = new Thickness(8, 0, 8, 0);
        row0.Children.Add(addMatchBox);
        row0.Children.Add(addKwBox);
        Grid.SetRow(row0, 0);
        addGrid.Children.Add(row0);

        var row2 = new DockPanel();
        var addBtn = new Button { Content = "＋ 添加", Width = 86, Margin = new Thickness(8, 0, 0, 0) };
        if (Application.Current?.TryFindResource("AccentButton") is Style accentStyle)
            addBtn.Style = accentStyle;
        DockPanel.SetDock(addBtn, Dock.Right);
        addBtn.Click += (_, _) => QuickAddRule();
        row2.Children.Add(addBtn);
        row2.Children.Add(addReplyBox);
        Grid.SetRow(row2, 2);
        addGrid.Children.Add(row2);

        addBoxBorder.Child = addGrid;
        DockPanel.SetDock(addBoxBorder, Dock.Top);
        root.Children.Add(addBoxBorder);

        // 工具栏
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(ruleSearchBox, Dock.Right);
        toolbar.Children.Add(ruleSearchBox);
        ruleSearchBox.TextChanged += (_, _) => { ruleView.Refresh(); UpdateRuleCountLabel(); };

        var leftTools = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button ToolBtn(string label, Action onClick)
        {
            var b = new Button { Content = label, Padding = new Thickness(10, 4, 10, 4), MinHeight = 30, Margin = new Thickness(0, 0, 6, 0), FontSize = 12.5 };
            b.Click += (_, _) => onClick();
            return b;
        }
        leftTools.Children.Add(enableKeywordRulesCheck);
        leftTools.Children.Add(ToolBtn("全选", () => { foreach (var r in VisibleRuleRows()) r.Selected = true; }));
        leftTools.Children.Add(ToolBtn("反选", () => { foreach (var r in VisibleRuleRows()) r.Selected = !r.Selected; }));
        leftTools.Children.Add(ToolBtn("启用", () => { foreach (var r in SelectedRuleRows()) r.Enabled = true; UpdateRuleCountLabel(); }));
        leftTools.Children.Add(ToolBtn("停用", () => { foreach (var r in SelectedRuleRows()) r.Enabled = false; UpdateRuleCountLabel(); }));
        leftTools.Children.Add(ToolBtn("删除", DeleteSelectedRules));
        leftTools.Children.Add(ToolBtn("上移", () => MoveSelectedRule(-1)));
        leftTools.Children.Add(ToolBtn("下移", () => MoveSelectedRule(1)));
        leftTools.Children.Add(ToolBtn("导入", ImportRulesFromFile));
        leftTools.Children.Add(ToolBtn("导出", ExportRulesToFile));
        leftTools.Children.Add(ToolBtn("恢复默认", ResetDefaultRules));
        leftTools.Children.Add(ruleCountLabel);
        toolbar.Children.Add(leftTools);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        // 表格
        ruleGrid.ItemsSource = ruleView;
        ruleGrid.AutoGenerateColumns = false;
        ruleGrid.CanUserAddRows = false;
        ruleGrid.CanUserDeleteRows = false;
        ruleGrid.CanUserSortColumns = false;
        ruleGrid.SelectionMode = DataGridSelectionMode.Single;
        ruleGrid.MouseDoubleClick += (_, _) =>
        {
            if (ruleGrid.SelectedItem is RuleRowVm vm) EditRuleDialog(vm);
        };

        ruleGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "选",
            Binding = new Binding(nameof(RuleRowVm.Selected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = 44,
        });
        ruleGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "启用",
            Binding = new Binding(nameof(RuleRowVm.Enabled)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = 52,
        });
        ruleGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "店铺",
            Binding = new Binding(nameof(RuleRowVm.ShopName)),
            IsReadOnly = true,
            Width = 110,
        });
        ruleGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "匹配",
            Binding = new Binding(nameof(RuleRowVm.MatchTypeText)),
            IsReadOnly = true,
            Width = 64,
        });
        ruleGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "关键词",
            Binding = new Binding(nameof(RuleRowVm.Keywords)),
            IsReadOnly = true,
            Width = new DataGridLength(1.05, DataGridLengthUnitType.Star),
        });
        ruleGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "回复内容",
            Binding = new Binding(nameof(RuleRowVm.Replies)),
            IsReadOnly = true,
            Width = new DataGridLength(1.65, DataGridLengthUnitType.Star),
        });

        var editCol = new DataGridTemplateColumn { Header = "", Width = 68 };
        var btnFactory = new FrameworkElementFactory(typeof(Button));
        btnFactory.SetValue(ContentControl.ContentProperty, "编辑");
        btnFactory.SetValue(Control.PaddingProperty, new Thickness(8, 2, 8, 2));
        btnFactory.SetValue(FrameworkElement.MinHeightProperty, 26.0);
        btnFactory.SetValue(Control.FontSizeProperty, 12.0);
        btnFactory.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, _) =>
        {
            if ((s as FrameworkElement)?.DataContext is RuleRowVm vm) EditRuleDialog(vm);
        }));
        editCol.CellTemplate = new DataTemplate { VisualTree = btnFactory };
        ruleGrid.Columns.Add(editCol);

        var gridBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
            ClipToBounds = true,
            Child = ruleGrid,
        };
        ruleGrid.BorderThickness = new Thickness(0);
        root.Children.Add(gridBorder);
        return root;
    }

    private bool FilterRuleRow(object obj)
    {
        if (obj is not RuleRowVm vm) return false;
        var q = ruleSearchBox.Text.Trim();
        if (q == "") return true;
        return vm.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               vm.Replies.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               vm.ShopName.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private IEnumerable<RuleRowVm> VisibleRuleRows() => ruleView.Cast<RuleRowVm>();
    private List<RuleRowVm> SelectedRuleRows() => ruleRows.Where(r => r.Selected).ToList();

    private void UpdateRuleCountLabel() =>
        ruleCountLabel.Text = $"{ruleRows.Count(r => r.Enabled)} / {ruleRows.Count} 条已启用";

    private void QuickAddRule()
    {
        var kw = addKwBox.Text.Trim();
        var rep = addReplyBox.Text.Trim();
        if (kw == "" || rep == "")
        {
            MessageBox.Show(this, "请填写关键词和回复内容。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var shopOpt = addShopBox.SelectedItem as ShopOption ?? shopOptions[0];
        var vm = new RuleRowVm
        {
            Enabled = true,
            ShopId = shopOpt.ShopId,
            ShopName = shopOpt.DisplayName,
            ExactMatch = addMatchBox.SelectedIndex == 1,
            Keywords = kw,
            Replies = rep,
        };
        ruleRows.Insert(0, vm);
        ruleGrid.SelectedItem = vm;
        addKwBox.Clear();
        addReplyBox.Clear();
        UpdateRuleCountLabel();
    }

    private void EditRuleDialog(RuleRowVm vm)
    {
        var dlg = new Window
        {
            Title = "编辑规则",
            Owner = this,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily,
            Background = Brushes.White,
        };
        var sp = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        var shopCb = new ComboBox { ItemsSource = shopOptions, DisplayMemberPath = "DisplayName" };
        var sIdx = shopOptions.FindIndex(x => x.ShopId == vm.ShopId);
        shopCb.SelectedIndex = sIdx >= 0 ? sIdx : 0;

        var matchCb = new ComboBox { ItemsSource = new[] { "包含匹配", "完全匹配" }, SelectedIndex = vm.ExactMatch ? 1 : 0 };
        var topRow = TwoColGrid(FieldBlock("适用店铺", shopCb), FieldBlock("匹配方式", matchCb));
        sp.Children.Add(topRow);

        var kwTb = new TextBox { Text = vm.Keywords, Tag = "# 表“或”，+ 表“且”" };
        var repTb = new TextBox { Text = vm.Replies, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, Tag = "多条用 # 分隔随机发送" };
        var enCheck = new CheckBox { Content = "启用此规则", IsChecked = vm.Enabled, Margin = new Thickness(0, 12, 0, 0) };

        sp.Children.Add(FieldLabel("关键词")); sp.Children.Add(kwTb);
        sp.Children.Add(FieldLabel("回复内容")); sp.Children.Add(repTb);
        sp.Children.Add(enCheck);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "保存", IsDefault = true, Width = 80 };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(kwTb.Text) || string.IsNullOrWhiteSpace(repTb.Text))
            {
                MessageBox.Show(dlg, "关键词和回复内容不能为空。", dlg.Title);
                return;
            }
            dlg.DialogResult = true;
        };
        btns.Children.Add(cancel); btns.Children.Add(ok);
        sp.Children.Add(btns);
        dlg.Content = sp;

        if (dlg.ShowDialog() != true) return;
        var pickedShop = shopCb.SelectedItem as ShopOption ?? shopOptions[0];
        vm.ShopId = pickedShop.ShopId;
        vm.ShopName = pickedShop.DisplayName;
        vm.ExactMatch = matchCb.SelectedIndex == 1;
        vm.Keywords = kwTb.Text.Trim();
        vm.Replies = repTb.Text.Trim();
        vm.Enabled = enCheck.IsChecked == true;
        UpdateRuleCountLabel();
    }

    private void DeleteSelectedRules()
    {
        var targets = SelectedRuleRows();
        if (targets.Count == 0 && ruleGrid.SelectedItem is RuleRowVm single) targets = [single];
        if (targets.Count == 0) return;
        if (MessageBox.Show(this, $"删除选中的 {targets.Count} 条规则？", Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        foreach (var t in targets) ruleRows.Remove(t);
        UpdateRuleCountLabel();
    }

    private void MoveSelectedRule(int delta)
    {
        if (ruleGrid.SelectedItem is not RuleRowVm vm) return;
        var idx = ruleRows.IndexOf(vm);
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= ruleRows.Count) return;
        ruleRows.Move(idx, next);
        ruleGrid.SelectedItem = vm;
    }

    private void ImportRulesFromFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入规则",
            Filter = "规则文件 (*.json;*.txt;*.tsv)|*.json;*.txt;*.tsv|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var imported = KeywordRuleEngine.ImportRules(File.ReadAllText(dlg.FileName));
            if (imported.Count == 0)
            {
                MessageBox.Show(this, "未读取到有效规则。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var existingSet = ruleRows.Select(r => (r.ShopId, r.ExactMatch, r.Keywords)).ToHashSet();
            var added = 0;
            foreach (var r in imported)
            {
                if (!existingSet.Add((r.ShopId, r.ExactMatch, r.Keywords))) continue;
                ruleRows.Add(RuleRowVm.From(r));
                added++;
            }
            UpdateRuleCountLabel();
            MessageBox.Show(this, $"已导入 {added} 条新规则。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导入失败：{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportRulesToFile()
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出规则",
            FileName = $"自动回复规则_{DateTime.Now:yyyyMMdd}.json",
            Filter = "JSON 规则文件 (*.json)|*.json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var json = KeywordRuleEngine.ExportRulesJson(ruleRows.Select(r => r.ToModel()).ToList());
            File.WriteAllText(dlg.FileName, json);
            MessageBox.Show(this, $"已导出 {ruleRows.Count} 条规则。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ResetDefaultRules()
    {
        if (MessageBox.Show(this, "恢复为内置的 34 条默认规则？（将替换当前列表）",
                Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        ruleRows.Clear();
        foreach (var r in DefaultKeywordRules.Create()) ruleRows.Add(RuleRowVm.From(r));
        UpdateRuleCountLabel();
    }

    // ─────────────────── Tab 3：AI 回复 ───────────────────

    private UIElement BuildTab3AiConfig()
    {
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 20), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };

        var card1 = Card("模型接口");
        card1.Children.Add(TwoColGrid(FieldBlock("服务商", providerBox), FieldBlock("模型名称", modelBox)));
        card1.Children.Add(FieldLabel("接口地址"));
        card1.Children.Add(baseUrlBox);
        card1.Children.Add(FieldLabel("API Key"));
        var keyDock = new DockPanel();
        testBtn.Click += async (_, _) => await TestAsync();
        DockPanel.SetDock(testBtn, Dock.Right);
        keyDock.Children.Add(testBtn);
        keyDock.Children.Add(apiKeyBox);
        card1.Children.Add(keyDock);
        card1.Children.Add(testState);
        body.Children.Add(WrapCard(card1));

        var card2 = Card("店铺资料");
        card2.Children.Add(FieldLabel("主营类目", top: 0));
        card2.Children.Add(mainGoodsBox);
        var shipGrid = TwoColGrid(FieldBlock("发货地", shipFromBox), FieldBlock("发货时效", shipTimeBox));
        shipGrid.Margin = new Thickness(0, 10, 0, 0);
        card2.Children.Add(shipGrid);
        card2.Children.Add(FieldLabel("快递与售后"));
        card2.Children.Add(extraRulesBox);
        card2.Children.Add(FieldLabel("补充问答"));
        card2.Children.Add(faqBox);

        card2.Children.Add(Divider());
        card2.Children.Add(FieldLabel("单店独立资料", top: 0));
        var shopOverrideBar = new StackPanel { Orientation = Orientation.Horizontal };
        shopOverrideBar.Children.Add(shopPickBox);
        var addOverrideBtn = new Button { Content = "设置该店资料…", Margin = new Thickness(8, 0, 0, 0), IsEnabled = allShops.Count > 0 };
        addOverrideBtn.Click += (_, _) => EditShopOverride();
        shopOverrideBar.Children.Add(addOverrideBtn);
        card2.Children.Add(shopOverrideBar);
        card2.Children.Add(overridesPanel);
        body.Children.Add(WrapCard(card2));

        var card3 = Card("更多选项");
        var turnRow = new StackPanel { Orientation = Orientation.Horizontal };
        turnRow.Children.Add(new TextBlock { Text = "单会话连续自动回复上限：", VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0x40, 0x54)) });
        turnRow.Children.Add(maxTurnsBox);
        turnRow.Children.Add(new TextBlock { Text = " 轮", VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85)) });
        card3.Children.Add(turnRow);
        card3.Children.Add(FieldLabel("附加规则"));
        card3.Children.Add(promptExtraBox);
        body.Children.Add(WrapCard(card3));

        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    // ─────────────────── Tab 4：回复测试 ───────────────────

    private UIElement BuildTab4Simulator()
    {
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var clearBtn = new Button { Content = "清空", Padding = new Thickness(12, 4, 12, 4) };
        DockPanel.SetDock(clearBtn, Dock.Right);
        clearBtn.Click += (_, _) => ResetSimWelcome();
        topBar.Children.Add(clearBtn);

        simShopBox.ItemsSource = shopOptions;
        simShopBox.SelectedIndex = shopOptions.Count > 1 ? 1 : 0;

        var leftCfg = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftCfg.Children.Add(simShopBox);
        simTimeBox.Margin = new Thickness(8, 0, 12, 0);
        leftCfg.Children.Add(simTimeBox);
        foreach (var sample in new[] { "在吗", "不好的话可以仅退款吗", "质量怎么样", "加个微信", "[图片]", "长宽高多少", "详情没写", "人呢", "人工" })
        {
            var s = sample;
            var chip = new Button { Content = s, Padding = new Thickness(9, 2, 9, 2), MinHeight = 26, Margin = new Thickness(0, 0, 5, 0), FontSize = 12 };
            chip.Click += async (_, _) => { simInputBox.Text = s; await RunSimTurnAsync(); };
            leftCfg.Children.Add(chip);
        }
        topBar.Children.Add(leftCfg);
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        var inputBar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        simSendBtn.Click += async (_, _) => await RunSimTurnAsync();
        simInputBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                await RunSimTurnAsync();
            }
        };
        DockPanel.SetDock(simSendBtn, Dock.Right);
        inputBar.Children.Add(simSendBtn);
        inputBar.Children.Add(simInputBox);
        DockPanel.SetDock(inputBar, Dock.Bottom);
        root.Children.Add(inputBar);

        var chatFrame = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
        };
        simScroll.Content = simChatPanel;
        chatFrame.Child = simScroll;
        root.Children.Add(chatFrame);

        return root;
    }

    private void ResetSimWelcome()
    {
        simHistory.Clear();
        simPaused = false;
        simLastWasRest = false;
        simLastComfort = "";
        simFollowUpCount = 0;
        simChatPanel.Children.Clear();
    }

    private async Task RunSimTurnAsync()
    {
        var msg = simInputBox.Text.Trim();
        if (msg == "" || !simSendBtn.IsEnabled) return;
        simInputBox.Clear();

        AddSimBubble(isBuyer: true, msg, $"买家  {DateTime.Now:HH:mm:ss}");

        var draft = BuildDraftSettings(showError: false) ?? new AiReplySettings();
        var shopOpt = simShopBox.SelectedItem as ShopOption ?? shopOptions[0];
        var shopId = shopOpt.ShopId;
        var shopName = shopOpt.ShopId == "" ? "示例店铺" : shopOpt.DisplayName;
        var isRestSim = simTimeBox.SelectedIndex == 1;
        var comfortRaw = isRestSim ? draft.RestComfortText : draft.HandoffText;
        var comfortPicked = draft.SendHandoffComfort ? KeywordRuleEngine.PickRandomReply(comfortRaw, avoidPrevious: simLastComfort) : "（静默转人工）";
        var comfortTag = isRestSim ? "休息留言" : "转人工安抚";

        if (!draft.PureAiMode && simPaused)
        {
            var crossedToRest = isRestSim && !simLastWasRest;
            if (!crossedToRest && simFollowUpCount >= 2)
            {
                AddSimNotice("已达催促补发上限（2 次），保留红标等待真人客服回复（点右上角「清空」可重测）");
                return;
            }
            var followText = comfortPicked;
            if (!isRestSim && string.Equals(followText, simLastComfort, StringComparison.Ordinal))
                followText = "亲实在抱歉让您久等啦，人工客服正在加急核实中，马上就来回复您哈~";
            simLastWasRest = isRestSim;
            simLastComfort = followText;
            if (!crossedToRest) simFollowUpCount++;
            AddSimBubble(isBuyer: false, followText,
                crossedToRest ? "跨入休息时段自动补发休息话术" : $"等待超时买家催问跟进（第 {simFollowUpCount}/2 次 · 实际运行需间隔 ≥45s）",
                isWarn: true);
            return;
        }

        var sw = Stopwatch.StartNew();
        var decision = KeywordRuleEngine.EvaluatePipeline(draft, shopId, shopName, [msg], inRestPeriod: isRestSim);
        simHistory.Add(new MessageRow("sim-" + simHistory.Count, nameof(SenderKind.Buyer), msg, DateTimeOffset.Now));

        switch (decision.Kind)
        {
            case LocalRuleKind.WaitMoreInput:
                AddSimNotice($"等待买家继续输入（{decision.MatchedSource}）");
                return;

            case LocalRuleKind.Handoff:
                simPaused = true;
                simLastWasRest = isRestSim;
                simLastComfort = comfortPicked;
                AddSimBubble(isBuyer: false, comfortPicked, $"{decision.MatchedSource} · {comfortTag}", isWarn: true);
                return;

            case LocalRuleKind.DirectReply:
                simHistory.Add(new MessageRow("sim-" + simHistory.Count, nameof(SenderKind.Automatic), decision.ReplyText, DateTimeOffset.Now));
                if (isRestSim && decision.MatchedSource.Contains("休息")) simLastComfort = decision.ReplyText;
                AddSimBubble(isBuyer: false, decision.ReplyText, $"{decision.MatchedSource}（{sw.ElapsedMilliseconds}ms）",
                    jumpRule: decision.MatchedRule);
                return;
        }

        var apiKey = apiKeyBox.Password.Trim();
        if ((draft.UseAiFallback || draft.PureAiMode) && apiKey != "")
        {
            simSendBtn.IsEnabled = false;
            simSendBtn.Content = "生成中";
            try
            {
                var promptMsgs = AiReplyEngine.BuildMessages(draft, shopId, shopName, simHistory, [msg], inRestPeriod: isRestSim);
                var call = await AiChatClient.CompleteAsync(http, draft.BaseUrl, apiKey, draft.Model, promptMsgs, CancellationToken.None);
                if (!call.Ok)
                {
                    AddSimNotice($"AI 调用失败：{call.Error}");
                    return;
                }
                var parsed = AiReplyEngine.ParseReply(call.Reply, allowHandoff: !draft.PureAiMode);
                if (parsed.IsHandoff)
                {
                    if (draft.PureAiMode)
                    {
                        var fb = comfortPicked != "" ? comfortPicked : "亲别着急，您的情况已详细记录，马上为您核实跟进哈~";
                        simHistory.Add(new MessageRow("sim-" + simHistory.Count, nameof(SenderKind.Automatic), fb, DateTimeOffset.Now));
                        AddSimBubble(isBuyer: false, fb, $"纯AI兜底安抚（{call.Elapsed.TotalSeconds:N1}s）");
                        return;
                    }
                    simPaused = true;
                    simLastWasRest = isRestSim;
                    simLastComfort = comfortPicked;
                    AddSimBubble(isBuyer: false, comfortPicked, $"AI 判定转人工（{call.Elapsed.TotalSeconds:N1}s）· {comfortTag}", isWarn: true);
                    return;
                }
                simHistory.Add(new MessageRow("sim-" + simHistory.Count, nameof(SenderKind.Automatic), parsed.Text, DateTimeOffset.Now));
                AddSimBubble(isBuyer: false, parsed.Text, $"AI 回复 · {draft.Model}（{call.Elapsed.TotalSeconds:N1}s）");
            }
            finally
            {
                simSendBtn.IsEnabled = true;
                simSendBtn.Content = "发送";
            }
            return;
        }

        if ((draft.SendUnmatchedFallback || (isRestSim && draft.SendHandoffComfort)) && comfortPicked != "")
        {
            simPaused = true;
            simLastWasRest = isRestSim;
            simLastComfort = comfortPicked;
            AddSimBubble(isBuyer: false, comfortPicked, $"未匹配兜底 · {comfortTag}", isWarn: true);
        }
        else
        {
            AddSimNotice("未命中规则，不自动回复");
        }
    }

    private void AddSimBubble(bool isBuyer, string text, string header, bool isWarn = false, KeywordRule? jumpRule = null)
    {
        var box = new Border
        {
            MaxWidth = 540,
            HorizontalAlignment = isBuyer ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = isBuyer
                ? new SolidColorBrush(Color.FromRgb(0x16, 0x77, 0xFF))
                : isWarn
                    ? new SolidColorBrush(Color.FromRgb(0xFF, 0xFA, 0xEB))
                    : new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA)),
            BorderBrush = isBuyer
                ? Brushes.Transparent
                : isWarn
                    ? new SolidColorBrush(Color.FromRgb(0xFD, 0xE6, 0x8A))
                    : new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(13, 9, 13, 9),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var sp = new StackPanel();
        if (!isBuyer)
        {
            sp.Children.Add(new TextBlock
            {
                Text = header,
                FontSize = 11,
                Foreground = isWarn ? new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09)) : new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85)),
                Margin = new Thickness(0, 0, 0, 4),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        sp.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 13,
            Foreground = isBuyer ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        });
        if (jumpRule != null)
        {
            var jumpLink = new TextBlock
            {
                Text = "定位规则",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0x77, 0xFF)),
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            jumpLink.MouseLeftButtonUp += (_, _) =>
            {
                tabs.SelectedIndex = 1;
                ruleSearchBox.Clear();
                var target = ruleRows.FirstOrDefault(r => r.Id == jumpRule.Id);
                if (target != null)
                {
                    ruleGrid.SelectedItem = target;
                    ruleGrid.ScrollIntoView(target);
                }
            };
            sp.Children.Add(jumpLink);
        }
        box.Child = sp;
        simChatPanel.Children.Add(box);
        simScroll.ScrollToEnd();
    }

    private void AddSimNotice(string note)
    {
        simChatPanel.Children.Add(new TextBlock
        {
            Text = note,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0xA2, 0xB3)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(20, 2, 20, 10),
            TextWrapping = TextWrapping.Wrap,
        });
        simScroll.ScrollToEnd();
    }

    // ─────────────────── 公共事件与保存 ───────────────────

    private void Provider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (initializing || providerBox.SelectedIndex < 0) return;
        var oldPreset = AiChatClient.Preset(currentProvider);
        currentProvider = Providers[providerBox.SelectedIndex].Id;
        var nextPreset = AiChatClient.Preset(currentProvider);
        if (string.IsNullOrWhiteSpace(baseUrlBox.Text) || baseUrlBox.Text.Trim() == oldPreset.BaseUrl)
            baseUrlBox.Text = nextPreset.BaseUrl;
        if (string.IsNullOrWhiteSpace(modelBox.Text) || modelBox.Text.Trim() == oldPreset.DefaultModel)
            modelBox.Text = nextPreset.DefaultModel;
    }

    private async Task TestAsync()
    {
        testBtn.IsEnabled = false;
        testState.Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85));
        testState.Text = "连接中…";
        try
        {
            var r = await AiChatClient.TestConnectionAsync(http, baseUrlBox.Text, apiKeyBox.Password, modelBox.Text, CancellationToken.None);
            if (r.Ok)
            {
                var parsed = AiReplyEngine.ParseReply(r.Reply);
                testState.Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
                testState.Text = $"✓ 连接成功（{r.Elapsed.TotalSeconds:N1}s）：{parsed.Text}";
            }
            else
            {
                testState.Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x3F));
                testState.Text = $"✗ {r.Error}";
            }
        }
        finally
        {
            testBtn.IsEnabled = true;
        }
    }

    private void EditShopOverride(ShopAiProfile? existing = null)
    {
        string shopId, shopName;
        if (existing != null)
        {
            shopId = existing.ShopId;
            shopName = existing.ShopName;
        }
        else if (shopPickBox.SelectedItem is ShopRow row)
        {
            shopId = row.ShopId;
            shopName = row.ShopName;
            existing = overrides.FirstOrDefault(o => o.ShopId == shopId);
        }
        else return;

        var dlg = new Window
        {
            Title = $"单店资料 · {shopName}",
            Owner = this,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily,
            Background = Brushes.White,
        };
        var gBox = new TextBox { Text = existing?.MainGoods ?? "", Tag = "留空继承默认" };
        var fBox = new TextBox { Text = existing?.ShipFrom ?? "", Tag = "留空继承默认" };
        var tBox = new TextBox { Text = existing?.ShipTime ?? "", Tag = "留空继承默认" };
        var eBox = new TextBox { Text = existing?.ExtraRules ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56, Tag = "留空继承默认" };
        var sp = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        sp.Children.Add(FieldLabel("主营类目", top: 0)); sp.Children.Add(gBox);
        sp.Children.Add(TwoColGrid(FieldBlock("发货地", fBox), FieldBlock("发货时效", tBox)) is var g && (g.Margin = new Thickness(0, 10, 0, 0)) is var _ ? g : g);
        sp.Children.Add(FieldLabel("快递与售后")); sp.Children.Add(eBox);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 78, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "保存", IsDefault = true, Width = 78 };
        ok.Click += (_, _) => dlg.DialogResult = true;
        btns.Children.Add(cancel); btns.Children.Add(ok);
        sp.Children.Add(btns);
        dlg.Content = sp;

        if (dlg.ShowDialog() != true) return;
        overrides.RemoveAll(o => o.ShopId == shopId);
        if (!string.IsNullOrWhiteSpace(gBox.Text) || !string.IsNullOrWhiteSpace(fBox.Text) ||
            !string.IsNullOrWhiteSpace(tBox.Text) || !string.IsNullOrWhiteSpace(eBox.Text))
        {
            overrides.Add(new ShopAiProfile
            {
                ShopId = shopId,
                ShopName = shopName,
                MainGoods = gBox.Text.Trim(),
                ShipFrom = fBox.Text.Trim(),
                ShipTime = tBox.Text.Trim(),
                ExtraRules = eBox.Text.Trim(),
            });
        }
        RenderOverrides();
    }

    private void RenderOverrides()
    {
        overridesPanel.Children.Clear();
        foreach (var item in overrides.ToList())
        {
            var ov = item;
            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var dock = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(btns, Dock.Right);
            var edit = new Button { Content = "编辑", Padding = new Thickness(8, 2, 8, 2), MinHeight = 26, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) };
            edit.Click += (_, _) => EditShopOverride(ov);
            var del = new Button { Content = "移除", Padding = new Thickness(8, 2, 8, 2), MinHeight = 26, FontSize = 12 };
            del.Click += (_, _) => { overrides.Remove(ov); RenderOverrides(); };
            btns.Children.Add(edit);
            btns.Children.Add(del);
            dock.Children.Add(btns);

            var summary = string.Join(" · ", new[] { ov.MainGoods, ov.ShipFrom, ov.ShipTime }.Where(x => x != ""));
            dock.Children.Add(new TextBlock
            {
                Text = $"{ov.ShopName}   {summary}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            row.Child = dock;
            overridesPanel.Children.Add(row);
        }
    }

    private void UpdateLiveStageBadge()
    {
        if (initializing) return;
        var now = DateTimeOffset.Now;
        var periods = ReadPeriods();
        var inRest = initialManualRest || (periods.All(p => p.Start != p.End) && BreakSchedule.CurrentStart(periods, now) != null);
        var isOn = enabled.IsChecked == true;
        var allDay = modeAllDay.IsChecked == true;

        if (initialManualRest)
        {
            liveStageBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0x6B, 0x08));
            liveStageBadge.Text = $"当前 {now:HH:mm} · 临时休息值守中";
            return;
        }
        if (!isOn)
        {
            liveStageBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0xA2, 0xB3));
            liveStageBadge.Text = "未启用";
            return;
        }
        if (inRest)
        {
            liveStageBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0x6B, 0x08));
            liveStageBadge.Text = $"当前 {now:HH:mm} · 处于客服休息时段";
            return;
        }
        if (allDay)
        {
            liveStageBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
            liveStageBadge.Text = $"当前 {now:HH:mm} · 处于在岗辅助时段";
        }
        else
        {
            liveStageBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85));
            liveStageBadge.Text = $"当前 {now:HH:mm} · 在岗人工接待（到休息点自动开启）";
        }
    }

    private void AddPeriodRow(BreakPeriod p)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(TimeBox(Hours, p.Start.Hour.ToString("00")));
        row.Children.Add(new TextBlock { Text = " : ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(TimeBox(Minutes, (p.Start.Minute / 5 * 5).ToString("00")));
        row.Children.Add(new TextBlock { Text = "  —  ", VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray });
        row.Children.Add(TimeBox(Hours, p.End.Hour.ToString("00")));
        row.Children.Add(new TextBlock { Text = " : ", VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(TimeBox(Minutes, (p.End.Minute / 5 * 5).ToString("00")));
        var remove = new Button { Content = "移除", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2), MinHeight = 28, FontSize = 12 };
        remove.Click += (_, _) => { periodRows.Children.Remove(row); UpdateLiveStageBadge(); };
        row.Children.Add(remove);
        periodRows.Children.Add(row);
    }

    private List<BreakPeriod> ReadPeriods() =>
        periodRows.Children.OfType<StackPanel>().Select(r =>
        {
            var b = r.Children.OfType<ComboBox>().Select(c => int.Parse((string)c.SelectedItem)).ToArray();
            return new BreakPeriod(new TimeOnly(b[0], b[1]), new TimeOnly(b[2], b[3]));
        }).ToList();

    private AiReplySettings? BuildDraftSettings(bool showError)
    {
        var isOn = enabled.IsChecked == true;
        var allDay = modeAllDay.IsChecked == true;
        var pureAi = pureAiModeCheck.IsChecked == true;
        var periods = ReadPeriods();
        var useAi = pureAi || useAiFallbackCheck.IsChecked == true;

        if (periods.FirstOrDefault(p => p.Start == p.End) is { } same)
        {
            if (showError)
            {
                tabs.SelectedIndex = 0;
                MessageBox.Show(this, $"时段 {same.Start:HH\\:mm} 开始与结束时间不能相同", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return null;
        }
        if (isOn && !allDay && periods.Count == 0)
        {
            if (showError)
            {
                tabs.SelectedIndex = 0;
                MessageBox.Show(this, "请至少保留一段休息时间。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return null;
        }
        if (isOn && useAi)
        {
            if (string.IsNullOrWhiteSpace(apiKeyBox.Password))
            {
                if (showError)
                {
                    tabs.SelectedIndex = 2;
                    MessageBox.Show(this,
                        pureAi ? "开启「纯 AI 全程回复模式」需要先填写 API Key。" : "请填写 API Key，或在「常规设置」中取消勾选「未匹配关键词时使用 AI 回复」。",
                        Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return null;
            }
            try { _ = AiChatClient.EndpointOf(baseUrlBox.Text); }
            catch (ArgumentException ex)
            {
                if (showError)
                {
                    tabs.SelectedIndex = 2;
                    MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return null;
            }
            if (string.IsNullOrWhiteSpace(modelBox.Text))
            {
                if (showError)
                {
                    tabs.SelectedIndex = 2;
                    MessageBox.Show(this, "请填写模型名称。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return null;
            }
        }

        return new AiReplySettings
        {
            SchemaVersion = 3,
            Enabled = isOn,
            AllDay = allDay,
            ManualRestMode = initialManualRest,
            RestPureComfortMode = !pureAi && restPureComfortCheck.IsChecked == true,
            PureAiMode = pureAi,
            PureAiUseRestSchedule = pureAiRestCheck.IsChecked == true,
            Periods = BreakSchedule.Format(periods),

            InterceptPhoneNumber = phoneInterceptCheck.IsChecked == true,
            ExactHandoffWordsText = exactHandoffBox.Text.Trim(),
            HandoffKeywordsText = handoffKwBox.Text.Trim(),

            EnableTrafficGuard = trafficGuardCheck.IsChecked == true,
            TrafficKeywords = trafficKwBox.Text.Trim(),
            TrafficReplies = trafficReplyBox.Text.Trim(),

            EnableEmojiReply = emojiReplyCheck.IsChecked == true,
            EmojiReplies = emojiReplyBox.Text.Trim(),

            EnableMediaReply = mediaReplyCheck.IsChecked == true,
            MediaReplies = mediaReplyBox.Text.Trim(),

            EnableGoodsCardReply = goodsCardReplyCheck.IsChecked == true,
            GoodsCardReplies = goodsCardReplyBox.Text.Trim(),

            EnableKeywordRules = enableKeywordRulesCheck.IsChecked == true,
            KeywordRules = ruleRows.Select(r => r.ToModel()).ToList(),

            UseAiFallback = useAi,
            SendUnmatchedFallback = sendUnmatchedCheck.IsChecked == true,

            Provider = currentProvider,
            BaseUrl = baseUrlBox.Text.Trim(),
            Model = modelBox.Text.Trim(),
            MainGoods = mainGoodsBox.Text.Trim(),
            ShipFrom = shipFromBox.Text.Trim(),
            ShipTime = shipTimeBox.Text.Trim(),
            ExtraRules = extraRulesBox.Text.Trim(),
            Faq = faqBox.Text.Trim(),
            ShopOverrides = overrides.ToList(),
            SendHandoffComfort = comfortCheck.IsChecked == true,
            HandoffText = handoffTextBox.Text.Trim(),
            RestComfortText = restComfortBox.Text.Trim(),
            MaxConsecutiveReplies = maxTurnsBox.SelectedItem is int n ? n : 6,
            SystemPromptExtra = promptExtraBox.Text.Trim(),
        };
    }

    private void Save()
    {
        var built = BuildDraftSettings(showError: true);
        if (built == null) return;
        Result = built;
        ApiKeyResult = apiKeyBox.Password.Trim();
        DialogResult = true;
    }

    private static StackPanel Card(string title, string? rightHint = null)
    {
        var sp = new StackPanel();
        var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (!string.IsNullOrEmpty(rightHint))
        {
            var hint = new TextBlock
            {
                Text = rightHint,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x98, 0xA2, 0xB3)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(hint, Dock.Right);
            hdr.Children.Add(hint);
        }
        hdr.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x18, 0x22, 0x30)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        sp.Children.Add(hdr);
        return sp;
    }

    private static Border WrapCard(UIElement child) => new()
    {
        Background = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(20, 16, 20, 16),
        Margin = new Thickness(0, 0, 0, 12),
        Child = child,
    };

    private static Border Divider() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF7)),
        Margin = new Thickness(0, 14, 0, 14),
    };

    private static Grid TwoColGrid(UIElement left, UIElement right)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(left);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    private static StackPanel FieldBlock(string label, UIElement input)
    {
        var sp = new StackPanel();
        sp.Children.Add(FieldLabel(label, top: 0));
        sp.Children.Add(input);
        return sp;
    }

    private static TextBlock FieldLabel(string text, double top = 12) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0x40, 0x54)),
        Margin = new Thickness(0, top, 0, 5),
    };

    private ComboBox TimeBox(string[] items, string val)
    {
        var cb = new ComboBox { ItemsSource = items, SelectedItem = items.Contains(val) ? val : items[0], Width = 62 };
        cb.SelectionChanged += (_, _) => UpdateLiveStageBadge();
        return cb;
    }
}
