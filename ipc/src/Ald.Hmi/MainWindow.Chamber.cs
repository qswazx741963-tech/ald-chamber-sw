using System.Text;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// Loadlock / PM 分頁最上方的 Chamber 狀態列、PM「手動操作 | 製程監看」切換、Chamber 維修狀態（規格書 3.1、3.3）。
/// 維修中的 PM：Sequence 不會用它、Go Online 擋下；只有 OFFLINE + 工程師能切，原因與設定者存檔並寫 Event Log。
/// </summary>
public partial class MainWindow
{
    private ChamberMaintStore? _chamber;
    private bool _pmMonitor;
    private bool _wasRunning;
    private ProcessRecipe? _runRecipe;

    private static readonly IBrush ChipOk = new SolidColorBrush(Color.Parse("#2E9E4F"));
    private static readonly IBrush ChipRun = new SolidColorBrush(Color.Parse("#1565C0"));
    private static readonly IBrush ChipMaint = new SolidColorBrush(Color.Parse("#E65100"));

    private void WireChamber()
    {
        if (_m is null) return;
        _chamber = new ChamberMaintStore(_m.Config.Recovery.ChamberStatePath);
        if (_chamber.Note.Length > 0) _alarmLog?.Add("Chamber", "Warning", _chamber.Note, evt: "EVENT");
        C<Button>("BtnPmManual").Click += (_, _) => _pmMonitor = false;
        C<Button>("BtnPmMonitor").Click += (_, _) => _pmMonitor = true;
        C<Button>("BtnSumLl").Click += (_, _) => GoTab("Loadlock");
        C<Button>("BtnSumPm").Click += (_, _) => GoTab("PM Chamber");
        C<Button>("BtnPmMaint").Click += async (_, _) =>
        {
            var e = ChamberMaintStore.SwitchProblems(_role, _mode, Busy);
            if (e.Count > 0) { _status = "不能切換 PM 維修狀態：" + string.Join("；", e); return; }
            bool on = !_chamber.State.PmMaintenance;
            string? reason = on
                ? await Ask("PM 設為維修", "設為維修後，Sequence 不會用 PM、也不能 Go Online，直到結束維修。手動操作仍可用（工程師）。\n請填維修原因（會記在 Event Log）：", input: "維修原因，例如：換 O-ring、清腔")
                : await Ask("PM 結束維修", $"目前維修原因：{_chamber.State.Reason}（{_chamber.State.By} {_chamber.State.SinceUtc?.ToLocalTime():MM-dd HH:mm}）\n確認維修已完成、腔體已復原（建議先做漏率測試）。");
            if (reason is null) return;
            try
            {
                _chamber.Set(on, reason, _user ?? "");
                _status = on ? $"PM 設為維修：{reason}" : "PM 結束維修";
                _alarmLog?.Add(OpSource, on ? "Warning" : "Info", _status, evt: "OPERATOR");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException) { _status = $"PM 維修狀態切換失敗：{ex.Message}"; }
        };
    }

    private void RenderChamber(MachineSnapshot s)
    {
        if (_m is null) return;
        string run = RunningText(out var step);
        // 開始跑製程時 PM 分頁自動切到製程監看
        bool running = SequenceRunning;
        if (running && !_wasRunning) _pmMonitor = true;
        _wasRunning = running;

        // Loadlock 狀態列
        var (llState, llH) = LlStateText(s);
        C<Border>("BdLlChip").Background = llH == Health.Alarm ? HAlarm : XferRunning ? ChipRun : llH == Health.Warning ? HWarn : ChipOk;
        C<TextBlock>("TxtLlChip").Text = llState;
        C<TextBlock>("TxtLlBar").Text =
            $"壓力 {LlP(s)}  │ 晶圓 {WaferText(_wafers?.Loadlock, _wafers?.LoadlockId ?? "", LlStage)}  │ SV {SvText[(int)s.SlitValve % 6]}  │ 手臂 {s.ArmPosSteps}{(s.ArmMoving ? " 移動中" : "")}";
        C<TextBlock>("TxtLlLock").Text = LoadlockLockText();
        C<WrapPanel>("PnlLlButtons").IsEnabled = LoadlockOpAllowed;

        // PM 狀態列：狀態 / 配方 / 步驟 / 剩餘 / 晶圓
        var (pmState, pmH) = PmStateText(s, run);
        bool maint = _chamber?.State.PmMaintenance == true;
        C<Border>("BdPmChip").Background = pmH == Health.Alarm ? HAlarm : maint ? ChipMaint : run.Length > 0 || _heatJob?.State == SequencerState.Running ? ChipRun : pmH == Health.Warning ? HWarn : ChipOk;
        C<TextBlock>("TxtPmChip").Text = pmState.Length > 14 ? pmState[..14] + "…" : pmState;
        var bar = new StringBuilder();
        if (run.Length > 0) bar.Append($"配方 {_runRecipe?.Name ?? run}  │ 步驟 {Short(step, 28)}  │ ");
        if (Remaining() is { } left) bar.Append($"剩餘 {left:hh\\:mm\\:ss}  │ ");
        if (_heatJob?.State == SequencerState.Running) bar.Append(HeatJobText() + "  │ ");
        bar.Append($"晶圓 {WaferText(_wafers?.Pm, _wafers?.PmId ?? "", PmStage)}  │ {PmP(s)} Torr");
        if (maint) bar.Append($"  │ 維修：{_chamber!.State.Reason}（{_chamber.State.By}）");
        C<TextBlock>("TxtPmBar").Text = bar.ToString();
        var bm = C<Button>("BtnPmMaint");
        bm.Content = maint ? "結束維修…" : "設為維修…";
        bm.IsEnabled = ChamberMaintStore.SwitchProblems(_role, _mode, Busy).Count == 0;
        ToolTip.SetTip(bm, bm.IsEnabled ? null : "需要工程師、OFFLINE、沒有流程");
        C<Button>("BtnPmManual").Classes.Set("on", !_pmMonitor);
        C<Button>("BtnPmMonitor").Classes.Set("on", _pmMonitor);
        var sel = new SolidColorBrush(Color.Parse("#E4EAF1"));
        var unsel = new SolidColorBrush(Color.Parse("#46607A"));
        foreach (var (n, on) in new[] { ("BtnPmManual", !_pmMonitor), ("BtnPmMonitor", _pmMonitor) })
        {
            var b = C<Button>(n);
            b.FontWeight = on ? FontWeight.Bold : FontWeight.Normal;
            b.Background = on ? sel : unsel;
            b.Foreground = on ? Brushes.Black : Brushes.White;
        }
        C<Grid>("PnlPmManual").IsVisible = !_pmMonitor;
        C<Grid>("PnlPmMonitor").IsVisible = _pmMonitor;
        if (_pmMonitor) RenderMonitor(s);
    }

    private static string Short(string t, int n) => t.Length > n ? t[..n] + "…" : t;

    /// <summary>ALD 執行中估計剩餘時間（cycle 時間 × 剩下 cycle）。</summary>
    private TimeSpan? Remaining()
    {
        var s = _m!.Snapshot;
        var ald = _m.LastAld;
        if (!s.AldRunning || ald is not { Cycles: > 0 }) return null;
        double cycleMs = ald.Steps.Sum(x => (double)x.DurationMs);
        return TimeSpan.FromMilliseconds(Math.Max(0, ald.Cycles - s.AldCycle) * cycleMs);
    }

    private RunPosition? CurrentPosition => _runIsAuto ? _auto?.Current : _seq?.Current;

    /// <summary>製程監看：配方步驟表（目前步驟 ▶ 標示）、cycle 進度、SP / PV 表。</summary>
    private void RenderMonitor(MachineSnapshot s)
    {
        var r = _runRecipe;
        var pos = SequenceRunning ? CurrentPosition : null;
        C<TextBlock>("TxtMonHead").Text = r is null ? "目前沒有配方在跑（跑製程時會自動切到這裡）"
            : $"配方 {r.Name}{(SequenceRunning ? "" : "（上一次）")}　{(pos is null ? "" : $"Step {pos.Step + 1}/{r.Steps.Count}")}";
        var lst = C<ListBox>("LstMonSteps");
        if (r is not null)
        {
            var items = r.Steps.Select((st, i) =>
                $"{(pos?.Step == i ? "▶" : pos is not null && i < pos.Step ? "✓" : " ")} {i + 1,2} {st.Name,-10} {RecipeText.StepSummary(st)}").ToList();
            if (lst.ItemsSource is not List<string> old || !old.SequenceEqual(items)) lst.ItemsSource = items;
            if (pos is not null) lst.SelectedIndex = pos.Step;
            C<ProgressBar>("PrgMon").Value = pos is null ? 0 : 100.0 * pos.Step / Math.Max(1, r.Steps.Count);
        }
        else lst.ItemsSource = null;
        var ald = _m!.LastAld;
        C<TextBlock>("TxtMonCycle").Text = s.AldRunning && ald is not null
            ? $"ALD cycle {(pos?.AldCyclesDone > 0 && pos.Kind == StepKind.Ald ? pos.AldCyclesDone : s.AldCycle)} / {(pos?.AldCycles > 0 ? pos.AldCycles : ald.Cycles)}　剩餘約 {Remaining():hh\\:mm\\:ss}"
            : RunStep;

        var t = new StringBuilder();
        t.AppendLine("項目              設定        實際");
        var mfc = _m.Config.Mfc.Channels;
        for (int i = 0; i < 8; i++)
        {
            double sp = _m.MfcSetpoints[i];
            if (sp <= 0 && s.MfcValue[i] < 0.05) continue;
            t.AppendLine($"MFC{i + 1} {Short(mfc[i].Name, 10),-10} {sp,8:0.0}  {s.MfcValue[i],8:0.0} {mfc[i].Unit}");
        }
        var hc = _m.Config.Heaters.Channels;
        for (int i = 0; i < 16; i++)
        {
            if (_m.HeaterSetpoint(i) is not { } sp) continue;
            double pv = s.TempC[i];
            string mark = !double.IsNaN(pv) && Math.Abs(pv - sp) > _m.Config.Heaters.AtTempToleranceC ? " ⚠" : "";
            t.AppendLine($"{Short(hc[i].Name, 15),-15} {sp,8:0.0}  {(double.IsNaN(pv) ? "  斷線" : $"{pv,8:0.0}")} °C{mark}");
        }
        t.AppendLine($"PM 壓力                    {PmP(s)} Torr");
        t.AppendLine($"Foreline                   {P(s.ForelineTorr)} Torr");
        if (_m.Config.ThrottleValve.Enabled) t.AppendLine(ThrottleLine(s));
        if (GasLine(s) is { Length: > 0 } gl) t.AppendLine(gl);
        t.Append($"ALD 閥 {AldStepText.Valves(s.AldValves)}　PURGE {(s.AldPurgeOpen ? "開" : "關")}");
        C<TextBlock>("TxtMonSpPv").Text = t.ToString();
    }
}
