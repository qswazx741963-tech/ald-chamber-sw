using System.Text;
using Ald.Comm;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 互鎖狀態頁（唯讀）：每個機台動作現在准不准、不准的原因（IPC 預檢 Interlocks.Check，跟主控板同規則），
/// 加上主控板那一層：安全線 / EMO / CDA、最後擋下的命令、被板內互鎖擋住的真空輸出、前級防回壓狀態。
/// 規則編號對照 docs/interlocks.md。
/// </summary>
public partial class MainWindow
{
    private sealed record IlRow(MachineAction Action, string Code, string Name, string Rule);

    private static readonly IlRow[] IlRows =
    {
        new(MachineAction.SlitValveOpen, "LL-01", "開 Slit valve", "PM 沒在製程 / RF / vent；LL 艙蓋關、LL 粗抽與洩壓閥關；Turbo GV 關；LL 與 PM 壓力條件（Config 互鎖參數）"),
        new(MachineAction.SlitValveClose, "LL-02", "關 Slit valve", "手臂不在 SV 路徑內"),
        new(MachineAction.Transfer, "LL-03", "傳片（送 / 取片）", "同 LL-01，另 PM 在交接位置（Heater 下位、Wafer lift 定位）、LL 沒有序列在跑"),
        new(MachineAction.ArmIntoPm, "LL-04", "手臂伸進 PM", "SV 全開、Z 軸下位、PM 在交接位置、PM 沒在製程"),
        new(MachineAction.ArmLoadlockSide, "LL-05", "手臂回 LL 側", "Z 軸下位"),
        new(MachineAction.ZMove, "LL-06", "Z 軸升降", "手臂在 PM 內時：PM 在交接位置且沒在製程"),
        new(MachineAction.LoadlockPump, "LL-07", "LL 抽氣", "SV 關、LL 艙蓋關、LL 洩壓閥關、Chamber 粗抽閥關（共用 Dry pump）"),
        new(MachineAction.LoadlockVent, "LL-08", "LL 洩壓", "SV 關、LL 粗抽閥關"),
        new(MachineAction.RfOn, "PM-01", "RF ON", "PEALD 模式；Lid / Lid cover 關；RF 線到位；SV 關、手臂在外"),
        new(MachineAction.AldStart, "PM-02", "ALD 開始", "SV 關、手臂在外"),
        new(MachineAction.ChamberVent, "PM-03/10", "PM 回填大氣", "SV 關、手臂在外；Turbo 停轉且 GV 關"),
        new(MachineAction.HeaterMove, "PM-04", "Heater module 升降", "手臂不在 PM 內"),
        new(MachineAction.WaferLiftMove, "PM-05", "Wafer lift 升降", "手臂沒在動、Heater module 在下位"),
        new(MachineAction.TurboGateOpen, "PM-06", "開 Turbo GV", "SV 關"),
    };

    private StackPanel? _ilRows;
    private TextBlock? _ilBoard;
    private DateTime _ilAt = DateTime.MinValue;

    private void WireInterlock()
    {
        var root = new DockPanel();
        var head = new StackPanel { Spacing = 4, Margin = new(0, 0, 0, 6) };
        head.Children.Add(new TextBlock { Text = "互鎖狀態（唯讀，每秒更新）", FontSize = 18, FontWeight = FontWeight.Bold });
        head.Children.Add(new TextBlock
        {
            Text = "共通條件：所有控制板在線、不在安全狀態（關 SV 例外）；Loadlock 動作另外要 LL 通訊正常、沒有 LL 警報。互鎖實際由主控板執行，這頁是 IPC 端用同一套規則算出來的結果。規則細節見 docs/interlocks.md；門檻在 Config → 互鎖參數（原廠服務）。",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray,
        });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var board = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F1F4F8")), BorderBrush = new SolidColorBrush(Color.Parse("#B8C4D0")), BorderThickness = new(1),
            Padding = new(10, 6), Margin = new(0, 6, 0, 0),
        };
        _ilBoard = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 13, TextWrapping = TextWrapping.Wrap };
        board.Child = _ilBoard;
        DockPanel.SetDock(board, Dock.Bottom);
        root.Children.Add(board);

        var hdr = IlGrid("狀態", "編號", "動作", "條件", "目前結果", true);
        DockPanel.SetDock(hdr, Dock.Top);
        root.Children.Add(hdr);
        _ilRows = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = _ilRows, Background = Brushes.White });
        C<Border>("HostIl").Child = root;
    }

    private static Grid IlGrid(string a, string b, string c, string d, string e, bool head)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("70,100,170,*,360"), Background = head ? new SolidColorBrush(Color.Parse("#2B3D50")) : null };
        string[] t = { a, b, c, d, e };
        for (int i = 0; i < 5; i++)
        {
            var tb = new TextBlock { Text = t[i], Margin = new(8, 5), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            if (head) { tb.Foreground = Brushes.White; tb.FontWeight = FontWeight.Bold; }
            if (!head && i == 3) { tb.Foreground = Brushes.Gray; tb.FontSize = 12; }
            Grid.SetColumn(tb, i);
            g.Children.Add(tb);
        }
        return g;
    }

    private void RenderInterlock(MachineSnapshot s)
    {
        if (_ilRows is null || !C<Border>("HostIl").IsEffectivelyVisible || DateTime.Now - _ilAt < TimeSpan.FromSeconds(1)) return;
        _ilAt = DateTime.Now;
        _ilRows.Children.Clear();
        var ok = new SolidColorBrush(Color.Parse("#1F8A3A"));
        var no = new SolidColorBrush(Color.Parse("#B03030"));
        foreach (var r in IlRows)
        {
            var res = s.Connected ? Interlocks.Check(r.Action, s) : InterlockResult.Deny("主控板未連線");
            var g = IlGrid(res.Allowed ? "● 准" : "● 不准", r.Code, r.Name, r.Rule, res.Allowed ? "可以執行" : res.Reason, false);
            ((TextBlock)g.Children[0]).Foreground = res.Allowed ? ok : no;
            ((TextBlock)g.Children[0]).FontWeight = FontWeight.Bold;
            if (!res.Allowed) ((TextBlock)g.Children[4]).Foreground = no;
            _ilRows.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.Parse("#E3E8EE")), BorderThickness = new(0, 0, 0, 1), Child = g });
        }

        var b = new StringBuilder("主控板層：");
        if (!s.Connected) b.Append("未連線（主控板自己會進安全狀態）");
        else
        {
            b.Append($"系統狀態 {s.SysState}{(s.SafeState ? "（安全狀態）" : "")}   控制板在線 {string.Join(" ", s.SlotOnline.Select((x, i) => $"槽{i}{(x ? "✓" : "✗")}"))}\n");
            b.Append($"Turbo GV {(s.TurboGateClosed ? "關" : s.TurboGateOpened ? "開" : "動作中")}  Turbo {(s.TurboAtSpeed ? "全速" : "未全速")}  SV {SvText[(int)s.SlitValve % 6]}  手臂{(s.ArmClearOfSv ? "在外" : "在 SV 路徑 / PM 內")}  PM 交接位置 {(s.PmAtTransfer ? "是" : "否")}\n");
            b.Append($"前級防回壓：{s.ForelineState switch { 1 => "前級過高，已隔離 Turbo（製程照常）", 2 => "跳脫：已關 GV、停 Turbo", _ => "正常" }}" +
                     $"{(double.IsFinite(s.ForelineTorr) ? $"（{s.ForelineTorr:G3} Torr）" : "")}\n");
            b.Append($"被板內互鎖擋住的真空輸出：{(s.VacuumBlocked == 0 ? "無" : s.VacuumBlocked.ToString())}\n");
            b.Append($"主控板最後擋下：{(s.LastDenyBits == 0 ? "無" : DenyReasons.Describe(s.LastDenyBits))}");
        }
        _ilBoard!.Text = b.ToString();
    }
}
