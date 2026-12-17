using Ald.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 傳片頁：晶圓位置（軟體追蹤）、送片 / 取片（TransferSequencer）、中止、工程師修正位置。
/// 傳片與配方流程互斥；傳片中手動操作頁也鎖住。
/// </summary>
public partial class MainWindow
{
    private WaferMap? _wafers;
    private TransferSequencer? _xfer;
    private readonly List<string> _xferLog = new();
    private int _xferLogShown = -1;
    private static readonly bool?[] WaferChoices = { true, false, null };

    private bool XferRunning => _xfer?.State == SequencerState.Running;
    private bool Busy => SequenceRunning || XferRunning || LeakRunning || BatchRunning || CanRunning;

    private void WireTransfer()
    {
        if (_m is null) return;
        _wafers = WaferMap.Load(_m.Config.Transfer.WaferMapPath);
        _wafers.Changed += w => _alarmLog?.Add("晶圓", "Info",
            $"Loadlock {WaferMap.Text(w.Loadlock)}、PM {WaferMap.Text(w.Pm)}（{w.Note}）", evt: "WAFER");

        C<Button>("BtnXferLoad").Click += (_, _) => RunTransfer(TransferDirection.LoadToPm);
        C<Button>("BtnXferUnload").Click += (_, _) => RunTransfer(TransferDirection.UnloadToLoadlock);
        C<Button>("BtnXferAbort").Click += (_, _) => _xfer?.Abort();

        foreach (var n in new[] { "CmbWaferLl", "CmbWaferPm" })
            C<ComboBox>(n).ItemsSource = WaferChoices.Select(WaferMap.Text).ToList();
        C<ComboBox>("CmbWaferLl").SelectedIndex = Array.IndexOf(WaferChoices, _wafers.Loadlock);
        C<ComboBox>("CmbWaferPm").SelectedIndex = Array.IndexOf(WaferChoices, _wafers.Pm);
        C<Button>("BtnWaferSet").Click += (_, _) =>
        {
            var ll = WaferChoices[Math.Max(0, C<ComboBox>("CmbWaferLl").SelectedIndex)];
            var pm = WaferChoices[Math.Max(0, C<ComboBox>("CmbWaferPm").SelectedIndex)];
            Cmd($"晶圓位置設為 Loadlock {WaferMap.Text(ll)}、PM {WaferMap.Text(pm)}", () => _wafers.Set(ll, pm, $"{_user} 手動設定"));
        };
    }

    /// <summary>Loadlock 壓力到這個值以上才算在大氣（放片 / 取片登記用）。</summary>
    private const double AtmTorr = 600;

    /// <summary>
    /// 放片 / 取片登記不能按的原因（2026-12-17）：人員手動把片放進 / 拿出 Loadlock 後告訴系統。
    /// 只管 Loadlock；要 LL 在大氣、SV 關、手臂在原位（SV 外）。ONLINE 只在批次提示換片時用批次的「確認」。
    /// </summary>
    private List<string> WaferRegWhy(MachineSnapshot s, bool put)
    {
        var why = new List<string>();
        if (_wafers is null) { why.Add("晶圓位置還沒載入"); return why; }
        if (_mode == ControlMode.Online) { why.Add(BatchWaiting ? "批次等待換片：換好後按下方「確認（已換片）」" : "ONLINE（生產模式）：只在批次提示換片時登記"); return why; }
        if (!Can(Permission.Transfer)) { why.Add("需要操作員以上權限，請先登入"); return why; }
        if (Busy) why.Add("流程執行中");
        if (!s.LoadlockFresh) why.Add("Loadlock 未連線");
        else
        {
            if (s.LoadlockBusy || s.LoadlockPressureUnderRange || double.IsNaN(s.LoadlockPressureTorr) || s.LoadlockPressureTorr < AtmTorr)
                why.Add("Loadlock 不在大氣（請先 LL 洩壓）");
            if (s.SlitValve != LoadlockSv.Closed) why.Add("SV 沒有關");
            if (!s.ArmClearOfSv) why.Add("手臂不在原位");
        }
        if (put && _wafers.Loadlock == true) why.Add("Loadlock 已經登記有片");
        if (!put && _wafers.Loadlock == false) why.Add("Loadlock 已經是無片");
        return why;
    }

    /// <summary>主頁傳片小窗：晶圓狀態、送片 / 取片、放片 / 取片登記（點主頁圖上的 LL / PM / SV，或傳片卡的「放片 / 取片登記…」）。</summary>
    private void OpenWaferPopup(Control anchor)
    {
        if (_m is null || _wafers is null) return;
        _ovFly?.Hide();
        var m = _m;
        var panel = new StackPanel { Spacing = 6, MinWidth = 280, MaxWidth = 360 };
        var fly = new Flyout { Content = panel };
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, FontFamily = new Avalonia.Media.FontFamily("Consolas, DejaVu Sans Mono, monospace") };
        panel.Children.Add(new TextBlock { Text = "傳片 / 晶圓", FontWeight = FontWeight.Bold, FontSize = 15 });
        panel.Children.Add(state);

        // 送片 / 取片（同傳片卡）
        var xfer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var load = new Button { Content = "送片 LL→PM", Background = new SolidColorBrush(Color.Parse("#2E7D32")), Foreground = Brushes.White };
        var unload = new Button { Content = "取片 PM→LL", Background = new SolidColorBrush(Color.Parse("#2E7D32")), Foreground = Brushes.White };
        load.Click += (_, _) => { fly.Hide(); RunTransfer(TransferDirection.LoadToPm); };
        unload.Click += (_, _) => { fly.Hide(); RunTransfer(TransferDirection.UnloadToLoadlock); };
        xfer.Children.Add(load); xfer.Children.Add(unload);
        panel.Children.Add(xfer);
        var xferWhy = new TextBlock { FontSize = 12, Foreground = HeatErrBg, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(xferWhy);

        // 放片 / 取片登記
        panel.Children.Add(new Separator());
        panel.Children.Add(new TextBlock { Text = "放片 / 取片登記（人員手動放進或拿出 Loadlock 後）", FontWeight = FontWeight.Bold });
        var idBox = new TextBox { Watermark = "晶圓編號（可空白），例如 W01", Width = 200 };
        var put = new Button { Content = "已放片", Background = new SolidColorBrush(Color.Parse("#1565C0")), Foreground = Brushes.White };
        var take = new Button { Content = "已取出" };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(idBox); row.Children.Add(put); row.Children.Add(take);
        panel.Children.Add(row);
        var regWhy = new TextBlock { FontSize = 12, Foreground = HeatErrBg, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(regWhy);
        var batchOk = new Button { Content = "確認（已換片）", Background = new SolidColorBrush(Color.Parse("#1565C0")), Foreground = Brushes.White };
        batchOk.Click += (_, _) =>
        {
            if (_batch is null || !_batch.WaitingOperator) return;
            _alarmLog?.Add(OpSource, "Info", $"批次人員確認：{_batch.Prompt}", evt: "OPERATOR");
            _batch.Confirm(); fly.Hide();
        };
        panel.Children.Add(batchOk);
        put.Click += (_, _) =>
        {
            string id = (idBox.Text ?? "").Trim();
            fly.Hide();
            Cmd($"放片登記：Loadlock 有片{(id.Length > 0 ? " " + id : "")}", () => _wafers.Set(true, _wafers.Pm, $"{_user} 放片登記", id));
        };
        take.Click += (_, _) => { fly.Hide(); Cmd("取片登記：Loadlock 無片", () => _wafers.Set(false, _wafers.Pm, $"{_user} 取片登記")); };

        var go = new Button { Content = "到 Loadlock 分頁操作 →" };
        go.Click += (_, _) => { fly.Hide(); GoTab("Loadlock"); };
        panel.Children.Add(go);

        _ovRefresh = s =>
        {
            state.Text = $"Loadlock {WaferText(_wafers.Loadlock, _wafers.LoadlockId, LlStage)}  {LlP(s)}\n"
                + $"PM       {WaferText(_wafers.Pm, _wafers.PmId, PmStage)}  {PmP(s)} Torr\n"
                + $"SV {SvText[(int)s.SlitValve % 6]}  手臂 {(s.ArmClearOfSv ? "原位" : $"{s.ArmPosSteps} step")}";
            load.IsEnabled = C<Button>("BtnXferLoad").IsEnabled;
            unload.IsEnabled = C<Button>("BtnXferUnload").IsEnabled;
            xferWhy.Text = C<TextBlock>("TxtXferWhy").Text;
            var wp = WaferRegWhy(s, true); var wt = WaferRegWhy(s, false);
            put.IsEnabled = wp.Count == 0; take.IsEnabled = wt.Count == 0;
            idBox.IsEnabled = put.IsEnabled;
            var w = wp.Count > 0 && wt.Count > 0 ? (_wafers.Loadlock == true ? wt : wp) : new List<string>();
            regWhy.Text = w.Count > 0 ? "現在不能登記：" + string.Join("；", w) : "";
            batchOk.IsVisible = BatchWaiting;
        };
        _ovRefresh(m.Snapshot);
        fly.Closed += (_, _) => { if (_ovFly == fly) { _ovFly = null; _ovRefresh = null; } };
        _ovFly = fly;
        fly.ShowAt(anchor, anchor is OverviewView);
    }

    private async void RunTransfer(TransferDirection dir)
    {
        if (_m is null || _wafers is null || Busy) { _status = "已有流程在執行"; return; }
        _xfer = new TransferSequencer(_m, _wafers, _m.Config.Transfer, _m.Config.Interlock.LoadlockZEnabled);
        lock (_xferLog) _xferLog.Clear();
        _needOp = false;
        _xfer.Progress += p =>
        {
            TowerEvent(p, doneNeedsOperator: dir == TransferDirection.UnloadToLoadlock);
            _status = $"傳片：{p.Step} {p.Message}";
            lock (_xferLog) _xferLog.Insert(0, $"{p.Time:HH:mm:ss} {p.Step} {p.Message}".TrimEnd());
            _alarmLog?.Add("傳片", p.State == SequencerState.Failed ? "Alarm" : "Info", $"{p.Step} {p.Message}".Trim(), evt: "STEP");
        };
        _alarmLog?.Add(OpSource, "Info", dir == TransferDirection.LoadToPm ? "送片 LL→PM" : "取片 PM→LL", evt: "OPERATOR");
        await _xfer.RunAsync(dir);
    }

    private void RenderTransfer(MachineSnapshot s)
    {
        if (_m is null || _wafers is null) return;
        // 晶圓顏色全機統一（規格書 3.5 #5）
        void Box(string border, string text, string where, bool? has, string id, WaferStage st)
        {
            var t = C<TextBlock>(text);
            t.Text = $"{where}\n{(has == true ? (id.Length > 0 ? id : "有片") + " " + WaferColors.Text(st) : WaferMap.Text(has))}";
            t.Foreground = has == false ? Brushes.Gray : Brushes.White;
            C<Border>(border).Background = has switch { true => WaferColors.For(st), false => Brushes.White, null => WaferColors.Unknown };
        }
        bool pmProc = SequenceRunning && _wafers.Pm == true;
        Box("BoxLl", "TxtWaferLl", "Loadlock", _wafers.Loadlock, _wafers.LoadlockId, LlStage);
        Box("BoxPm", "TxtWaferPm", "PM", _wafers.Pm, _wafers.PmId, pmProc ? WaferStage.Processing : PmStage);
        C<TextBlock>("TxtWaferSv").Text = s.SlitValve == LoadlockSv.Open ? "⇄ SV 開" : "｜ SV 關";
        C<TextBlock>("TxtWaferNote").Text = _wafers.Updated == default ? _wafers.Note : $"{_wafers.Updated:MM-dd HH:mm:ss} {_wafers.Note}";

        bool canRun = Can(Permission.Transfer) && !Busy && _mode == ControlMode.Offline;   // ONLINE 時從主頁 Sequence 執行
        var whyLoad = TransferSequencer.Precheck(TransferDirection.LoadToPm, s, _wafers).ToList();
        var whyUnload = TransferSequencer.Precheck(TransferDirection.UnloadToLoadlock, s, _wafers).ToList();
        C<Button>("BtnXferLoad").IsEnabled = canRun && whyLoad.Count == 0;
        C<Button>("BtnXferUnload").IsEnabled = canRun && whyUnload.Count == 0;
        C<Button>("BtnXferAbort").IsEnabled = XferRunning;
        // 兩個方向都不能按時說明原因（PM 有片看取片的原因，否則看送片的）
        var why = _wafers.Pm == true ? whyUnload : whyLoad;
        C<TextBlock>("TxtXferWhy").Text =
            _mode == ControlMode.Online ? "ONLINE（生產模式）：請從主頁 Sequence 送片 / 取片" :
            !Can(Permission.Transfer) ? "傳片需要操作員以上權限，請先登入" :
            SequenceRunning ? "配方流程執行中" :
            XferRunning || whyLoad.Count == 0 || whyUnload.Count == 0 ? "" :
            "現在不能傳片：" + string.Join("；", why);
        C<TextBlock>("TxtXferState").Text = _xfer is null ? "" : _xfer.State switch
        {
            SequencerState.Running => $"執行中：{_xfer.Step}",
            SequencerState.Done => "完成",
            SequencerState.Aborted => $"已中止（{_xfer.Step}）",
            SequencerState.Failed => $"失敗（{_xfer.Step}）",
            _ => "",
        };
        C<TextBlock>("TxtXferStatus").Text =
            $"PM {PmP(s)} Torr   LL {(s.LoadlockPressureUnderRange ? "< 1 Torr" : double.IsNaN(s.LoadlockPressureTorr) ? "---" : $"{s.LoadlockPressureTorr:0.0} Torr")}\n" +
            $"Turbo GV {(s.TurboGateOpened ? "開" : s.TurboGateClosed ? "關" : "動作中")}   SV {SvText[(int)s.SlitValve % 6]}\n" +
            $"手臂 {s.ArmPosSteps} step{(s.ArmMoving ? " 移動中" : "")}{(s.ArmClearOfSv ? "（在 SV 外）" : "")}   Z {s.ArmZ}\n" +
            $"Heater module {s.HeaterPosSteps} step {(s.HeaterDown ? "下位" : s.HeaterAtProcess ? "Process 位" : "")}\n" +
            $"Wafer lift {(s.WaferLiftUp ? "上" : s.WaferLiftDown ? "下" : "動作中")}";
        bool fix = Can(Permission.EditWaferMap) && !Busy;
        C<StackPanel>("PnlWaferEdit").IsEnabled = fix;
        C<TextBlock>("TxtWaferFixWhy").Text = fix ? "" : !Can(Permission.EditWaferMap) ? "需要工程師以上權限，且在 OFFLINE" : "流程執行中不能修正";

        lock (_xferLog)
            if (_xferLog.Count != _xferLogShown)
            {
                C<ListBox>("LstXferLog").ItemsSource = _xferLog.ToList();
                _xferLogShown = _xferLog.Count;
            }
    }
}
