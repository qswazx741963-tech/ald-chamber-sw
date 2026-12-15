using Ald.Core;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 頂部列：執行狀態（登入者小字）、燈塔 + 消音圖示、各模組連線燈號（點一下跳出狀態視窗）、Reset / 安全停止、
/// 右上角下拉選單（各頁面 + 登入 / 登出，取代分頁標籤）；第二列整列顯示最近兩筆事件，可清除（只清畫面）。
/// 時間在左下角狀態列。
/// </summary>
public partial class MainWindow
{
    /// <summary>連線燈號的模組：名稱、警報來源（AlarmInfo.Source）、是否上線。</summary>
    private sealed record LinkModule(string Name, string[] Sources, Func<MachineSnapshot, bool> Online);

    private static readonly LinkModule[] Modules =
    {
        new("主控", new[] { "通訊", "主控板", "系統" }, s => s.Connected),
        new("製程", new[] { "製程板" }, s => s.Connected && s.SlotOnline.Length > 1 && s.SlotOnline[1]),
        new("加熱", new[] { "加熱板", "加熱" }, s => s.Connected && s.SlotOnline.Length > 2 && s.SlotOnline[2]),
        new("真空", new[] { "真空板", "真空" }, s => s.Connected && s.SlotOnline.Length > 3 && s.SlotOnline[3]),
        new("馬達", new[] { "馬達板", "馬達" }, s => s.Connected && s.SlotOnline.Length > 4 && s.SlotOnline[4]),
        new("LL", new[] { "Loadlock" }, s => s.Connected && s.LoadlockFresh),
    };

    private enum Health { Ok, Warning, Alarm, Offline }
    private static readonly IBrush HOk = new SolidColorBrush(Color.Parse("#3CC35A"));
    private static readonly IBrush HWarn = new SolidColorBrush(Color.Parse("#F2C230"));
    private static readonly IBrush HAlarm = new SolidColorBrush(Color.Parse("#E04040"));
    private static readonly IBrush HOff = new SolidColorBrush(Color.Parse("#6B7785"));

    private readonly List<Ellipse> _linkLamps = new();
    private DateTime _recentAt = DateTime.MinValue;
    private DateTime _logClearedAt = DateTime.MinValue;

    private void WireHeader()
    {
        // 連線燈號
        var links = C<StackPanel>("PnlLinks");
        foreach (var mod in Modules)
        {
            var lamp = new Ellipse { Width = 12, Height = 12, Fill = HOff, VerticalAlignment = VerticalAlignment.Center };
            _linkLamps.Add(lamp);
            links.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 3,
                Children = { lamp, new TextBlock { Text = mod.Name, Foreground = Brushes.White, FontSize = 12, VerticalAlignment = VerticalAlignment.Center } },
            });
        }
        C<Button>("BtnLinks").Click += (_, _) => { C<Border>("PnlStatus").IsVisible = true; RenderStatusPopup(); };
        C<Button>("BtnStatusClose").Click += (_, _) => C<Border>("PnlStatus").IsVisible = false;
        C<Button>("BtnStatusAlarm").Click += (_, _) =>
        {
            C<Border>("PnlStatus").IsVisible = false;
            GoTab("警報");
        };

        C<Button>("BtnLogClear").Click += (_, _) => { _logClearedAt = DateTime.Now; _recentAt = DateTime.MinValue; };

        // 上方分頁（主頁面 / Loadlock / PM Chamber / 警報）
        var tabs = C<TabControl>("Tabs");
        var strip = C<StackPanel>("PnlTabs");
        foreach (var name in TopTabs)
        {
            var lamp = new Ellipse { Width = 10, Height = 10, Fill = HOff, VerticalAlignment = VerticalAlignment.Center };
            var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
            var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { lamp, text } } };
            b.Classes.Add("tab");
            b.Click += (_, _) => GoTab(name);
            strip.Children.Add(b);
            _tabBtns.Add((name, b, lamp, text));
        }

        // 右上角選單：少用的頁面分三組（登入 / 換使用者在頂部使用者鈕，不放這裡）
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var (group, pages) in MenuGroups)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = group, IsEnabled = false, FontSize = 12, FontWeight = FontWeight.Bold });
            foreach (var page in pages)
            {
                bool later = Tab(page) is null;   // 規格書已定、還沒做的頁面先列出來（灰）
                var mi = new MenuItem { Header = later ? $"    {page}（下一版）" : $"    {page}", FontSize = 15, MinWidth = 220, IsEnabled = !later, Tag = page };
                mi.Click += (_, _) => GoTab(page);
                menu.Items.Add(mi);
            }
        }
        menu.Opening += (_, _) =>
        {
            foreach (var mi in menu.Items.OfType<MenuItem>())
                if (mi.Tag is string page && Tab(page) is { } t)
                    mi.Header = (t == tabs.SelectedItem ? "▶ " : "    ") + page;
        };
        C<Button>("BtnMenu").Flyout = menu;
        C<Button>("BtnRecent").Click += (_, _) => GoTab("警報");
        tabs.SelectionChanged += (_, _) => UpdateMenuButton();
        UpdateMenuButton();
    }

    private static readonly string[] TopTabs = { "主頁面", "Loadlock", "PM Chamber", "警報" };
    private static readonly (string Group, string[] Pages)[] MenuGroups =
    {
        ("生產", new[] { "Recipe", "批次", "履歷", "趨勢", "Event Log" }),
        ("工程", new[] { "保養", "IO 監看", "互鎖狀態", "Config" }),
        ("系統", new[] { "系統", "使用者" }),
    };
    private readonly List<(string Name, Button Btn, Ellipse Lamp, TextBlock Text)> _tabBtns = new();

    /// <summary>切到某一頁（上方分頁或選單頁）。</summary>
    private void GoTab(string header)
    {
        if (Tab(header) is { } t) C<TabControl>("Tabs").SelectedItem = t;
    }

    private void UpdateMenuButton()
    {
        var cur = (C<TabControl>("Tabs").SelectedItem as TabItem)?.Header?.ToString() ?? "";
        bool top = TopTabs.Contains(cur);
        C<Button>("BtnMenu").Content = top ? "☰  選單  ▾" : $"☰  {cur}  ▾";
        foreach (var (name, b, _, _) in _tabBtns) b.Classes.Set("on", name == cur);
    }

    private static Health Worst(IEnumerable<Health> hs) => hs.Aggregate(Health.Ok, (a, b) =>
        a == Health.Alarm || b == Health.Alarm ? Health.Alarm : a == Health.Offline || b == Health.Offline ? Health.Offline
        : a == Health.Warning || b == Health.Warning ? Health.Warning : Health.Ok);

    /// <summary>分頁小燈與「警報 (n)」。</summary>
    private void RenderTabs(MachineSnapshot s, IReadOnlyCollection<ActiveAlarm> active)
    {
        Health H(string mod) => ModuleHealth(Modules.First(x => x.Name == mod), s, active);
        var pm = Worst(new[] { H("製程"), H("加熱"), H("真空"), H("馬達") });
        var all = !s.Connected ? Health.Offline : Worst(Modules.Select(m => ModuleHealth(m, s, active)));
        int unacked = active.Count(a => !a.Acked) + _m!.Alarms.Latched.Count + (_seqFault ? 1 : 0);
        bool unackedAlarm = active.Any(a => !a.Acked && a.Info.Level == AlarmLevel.Alarm) || _m.Alarms.Latched.Count > 0 || _seqFault;
        foreach (var (name, b, lamp, text) in _tabBtns)
        {
            var h = name switch
            {
                "主頁面" => all,
                "Loadlock" => H("LL"),
                "PM Chamber" => _chamber?.State.PmMaintenance == true && pm == Health.Ok ? Health.Warning : pm,
                _ => unackedAlarm ? Health.Alarm : unacked > 0 ? Health.Warning : active.Count > 0 ? Health.Warning : Health.Ok,
            };
            lamp.Fill = h == Health.Offline && !s.Connected && name != "主頁面" ? HOff : HealthBrush(h == Health.Offline ? Health.Alarm : h);
            if (name == "警報")
            {
                text.Text = unacked > 0 ? $"警報 ({unacked})" : active.Count > 0 ? $"警報 ({active.Count})" : "警報";
                b.Foreground = unacked > 0 ? Brushes.White : Brushes.Black;
                b.Background = unacked == 0 ? null : unackedAlarm ? HAlarm : new SolidColorBrush(Color.Parse("#C79A00"));
            }
            if (name == "PM Chamber") text.Text = _chamber?.State.PmMaintenance == true ? "PM Chamber（維修）" : "PM Chamber";
        }
    }

    private Health ModuleHealth(LinkModule mod, MachineSnapshot s, IReadOnlyCollection<ActiveAlarm> active)
    {
        if (!mod.Online(s)) return Health.Offline;
        var mine = active.Where(a => mod.Sources.Contains(a.Info.Source)).ToList();
        if (mine.Any(a => a.Info.Level == AlarmLevel.Alarm)) return Health.Alarm;
        if (mine.Any(a => a.Info.Level == AlarmLevel.Warning)) return Health.Warning;
        if (mod.Name == "加熱" && HeaterMismatch) return Health.Warning;
        return Health.Ok;
    }

    private static IBrush HealthBrush(Health h) => h switch { Health.Ok => HOk, Health.Warning => HWarn, Health.Alarm => HAlarm, _ => HOff };

    private void RenderHeader(MachineSnapshot s)
    {
        var active = _m!.Alarms.Active;
        for (int i = 0; i < Modules.Length; i++)
        {
            var h = ModuleHealth(Modules[i], s, active);
            // 離線：主控板離線顯示紅（整機斷線），其他模組在主控板離線時看不到狀態 → 灰
            _linkLamps[i].Fill = h == Health.Offline ? (i == 0 || s.Connected ? HAlarm : HOff) : HealthBrush(h);
        }
        bool anyProblem = active.Any(a => a.Info.Level >= AlarmLevel.Warning) || _m.Alarms.Latched.Count > 0 || _seqFault;
        C<Button>("BtnLinks").Background = anyProblem && Tower.BlinkOn(DateTime.Now, _m.Config.Tower)
            ? new SolidColorBrush(Color.Parse("#7A2E2E")) : new SolidColorBrush(Color.Parse("#2B3D50"));

        RenderTabs(s, active);

        // 第二列：有未確認的異常 / 警告時底色變紅 / 黃，第一行固定顯示最新那筆未確認（規格書 3.5 #1）
        var unacked = active.Where(a => !a.Acked).Concat(_m.Alarms.Latched).OrderByDescending(a => a.Info.Level).ThenByDescending(a => a.Since).FirstOrDefault();
        bool redRow = unacked?.Info.Level == AlarmLevel.Alarm || _seqFault;
        C<Border>("BdRecent").Background = redRow ? new SolidColorBrush(Color.Parse("#8B1E1E"))
            : unacked is not null ? new SolidColorBrush(Color.Parse("#7A6000")) : new SolidColorBrush(Color.Parse("#2B3D50"));
        if (_alarmLog is not null && DateTime.Now - _recentAt > TimeSpan.FromSeconds(1))
        {
            _recentAt = DateTime.Now;
            var lines = _alarmLog.Recent(2).Where(r => r.Time > _logClearedAt).Select(r =>
                $"{r.Time:HH:mm:ss} {(r.Level == "Alarm" ? "異常" : r.Level == "Warning" ? "警告" : "訊息")} {r.Source}：{r.Message}").ToList();
            if (unacked is not null)
                lines = new[] { $"● 未確認 {unacked.Since:HH:mm:ss} {(unacked.Info.Level == AlarmLevel.Alarm ? "異常" : "警告")} {unacked.Info.Source}：{unacked.Info.Message}（點這裡看警報）" }
                    .Concat(lines.Take(1)).ToList();
            else if (_seqFault) lines = new[] { "● 未確認：流程異常停止（點這裡看警報，處理後可用一鍵復原）" }.Concat(lines.Take(1)).ToList();
            C<TextBlock>("TxtRecent").Text = string.Join("\n", lines);
        }
        if (C<Border>("PnlStatus").IsVisible) RenderStatusPopup();
    }

    /// <summary>狀態視窗：每個模組一列（燈號、上線 / 離線、目前警報），再列流程異常與其他來源的警報。</summary>
    private void RenderStatusPopup()
    {
        if (_m is null) return;
        var s = _m.Snapshot;
        var active = _m.Alarms.Active;
        var latched = _m.Alarms.Latched;
        var rows = C<StackPanel>("PnlStatusRows");
        rows.Children.Clear();

        void Row(IBrush lamp, string name, string state, IEnumerable<string> lines)
        {
            var body = new StackPanel { Spacing = 2, MaxWidth = 560 };
            body.Children.Add(new TextBlock { Text = $"{name}　{state}", FontWeight = FontWeight.Bold, FontSize = 15 });
            foreach (var l in lines) body.Children.Add(new TextBlock { Text = l, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#404A55")) });
            rows.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#D5DDE6")), BorderThickness = new(0, 0, 0, 1), Padding = new(0, 4),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { new Ellipse { Width = 16, Height = 16, Fill = lamp, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 3, 0, 0) }, body },
                },
            });
        }
        static string Line(ActiveAlarm a, string tag = "") => $"{a.Since:HH:mm:ss} [{(a.Info.Level == AlarmLevel.Alarm ? "異常" : a.Info.Level == AlarmLevel.Warning ? "警告" : "訊息")}{tag}] {a.Info.Message}";

        var used = new HashSet<string>();
        foreach (var mod in Modules)
        {
            var h = ModuleHealth(mod, s, active);
            var mine = active.Where(a => mod.Sources.Contains(a.Info.Source)).OrderByDescending(a => a.Info.Level).Select(a => Line(a))
                .Concat(latched.Where(a => mod.Sources.Contains(a.Info.Source)).Select(a => Line(a, "，已消失未確認"))).ToList();
            foreach (var src in mod.Sources) used.Add(src);
            if (mod.Name == "加熱" && HeaterMismatch) mine.Add("加熱設定跟常駐設定不一樣（畫面上方黃條按「恢復」）：" + DiffText());
            string state = h switch
            {
                Health.Offline => mod.Name == "主控" ? "未連線" : s.Connected ? "離線" : "（主控板未連線，看不到）",
                Health.Alarm => "異常", Health.Warning => "警告", _ => mine.Count > 0 ? "正常（有未確認記錄）" : "正常",
            };
            Row(h == Health.Offline && mod.Name != "主控" && !s.Connected ? HOff : HealthBrush(h == Health.Offline ? Health.Alarm : h),
                mod.Name switch { "主控" => "主控板", "製程" => "製程板", "加熱" => "加熱板", "真空" => "真空板", "馬達" => "馬達板", _ => "Loadlock" },
                state, mine);
        }
        var other = active.Where(a => !used.Contains(a.Info.Source)).Select(a => Line(a))
            .Concat(latched.Where(a => !used.Contains(a.Info.Source)).Select(a => Line(a, "，已消失未確認")))
            .Concat(_seqFault ? new[] { "流程異常停止（未確認，詳見事件記錄）" } : Array.Empty<string>()).ToList();
        if (other.Count > 0) Row(HAlarm, "流程 / 其他", "", other);
    }
}
