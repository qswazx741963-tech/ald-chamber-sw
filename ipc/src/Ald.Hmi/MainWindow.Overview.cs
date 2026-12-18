using System.Text;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 總覽（俯視圖 + 兩側資訊卡）。頂部列在 MainWindow.Header.cs。
/// </summary>
public partial class MainWindow
{
    private DateTime? _busySince;

    /// <summary>晶圓處理狀態（依晶圓編號，沒編號用 ""）：跑片開始 = 處理中，結束 = 完成 / 中止。</summary>
    private readonly Dictionary<string, WaferStage> _waferStages = new();
    private WaferStage StageOf(string id) => _waferStages.TryGetValue(id, out var st) ? st : WaferStage.Unprocessed;
    private WaferStage LlStage => StageOf(_wafers?.Loadlock == true ? _wafers.LoadlockId : "\0");
    private WaferStage PmStage => StageOf(_wafers?.Pm == true ? _wafers.PmId : "\0");
    private void SetWaferStage(string id, WaferStage st) { lock (_waferStages) _waferStages[id] = st; }

    private static string WaferText(bool? has, string id, WaferStage st) => has switch
    {
        true => $"{(id.Length > 0 ? id : "有片")}（{WaferColors.Text(st)}）",
        false => "無片",
        null => "不明",
    };

    private static string LlP(MachineSnapshot s) => s.LoadlockPressureUnderRange ? "< 1 Torr"
        : double.IsNaN(s.LoadlockPressureTorr) ? "--- Torr" : $"{s.LoadlockPressureTorr:0.0} Torr";

    /// <summary>Loadlock 狀態文字與燈號。</summary>
    private (string, Health) LlStateText(MachineSnapshot s)
    {
        var h = ModuleHealth(Modules.First(x => x.Name == "LL"), s, _m!.Alarms.Active);
        string t = !s.Connected || !s.LoadlockFresh ? "離線" : h == Health.Alarm ? "異常"
            : XferRunning ? "傳片中" : s.LoadlockBusy ? "動作中" : "待機";
        return (t, h == Health.Offline ? Health.Alarm : h);
    }

    /// <summary>PM 狀態文字與燈號：離線 / 異常 / 維修 / 製程中 / 待機。</summary>
    private (string, Health) PmStateText(MachineSnapshot s, string run)
    {
        var act = _m!.Alarms.Active;
        var h = Worst(new[] { "製程", "加熱", "真空", "馬達" }.Select(n => ModuleHealth(Modules.First(x => x.Name == n), s, act)));
        if (!s.Connected) return ("離線", Health.Offline);
        if (s.SafeState) return ("安全狀態（需 Reset）", Health.Alarm);
        if (h == Health.Alarm || h == Health.Offline) return ("異常", Health.Alarm);
        if (_chamber?.State.PmMaintenance == true) return ($"維修中（{_chamber.State.Reason}）", Health.Warning);
        if (_heatJob?.State == SequencerState.Running) return (_heatJob.Up ? "升溫中" : "降溫中", h);
        if (_recovery?.State == SequencerState.Running) return ("一鍵復原中", h);
        if (run.Length > 0) return (s.AldRunning ? "製程中（ALD）" : "執行中", h);
        return ("待機", h);
    }

    private string RunningText(out string step)
    {
        step = "";
        if (BatchRunning) { step = _batch!.Step; return $"批次（第 {_batch.Current + 1} 片）"; }
        if (SequenceRunning) { step = RunStep; return _runName; }
        if (XferRunning) { step = _xfer!.Step; return "傳片"; }
        if (LeakRunning) { step = _leak!.Step; return "漏率測試"; }
        if (CanActive) { step = _can!.Current.Title; return $"換鋼瓶（{_can.Port.Title}）"; }
        return "";
    }

    private void RenderOverview(MachineSnapshot s)
    {
        var m = _m!;
        string run = RunningText(out var step);
        C<TextBlock>("TxtState").Text = !s.Connected ? "未連線" : s.SafeState ? "安全狀態（需 Reset）"
            : run.Length > 0 ? $"執行中：{run}" : $"待機（{s.SysState}）";
        RenderHeader(s);

        // 經過時間
        if (Busy) _busySince ??= DateTime.Now; else _busySince = null;
        string llId = _wafers?.Loadlock == true ? _wafers.LoadlockId : "", pmId = _wafers?.Pm == true ? _wafers.PmId : "";
        string elapsed = _busySince is { } t0 ? (DateTime.Now - t0).ToString(@"hh\:mm\:ss") : "";

        // 腔體摘要（規格書 3.5 #4）：Loadlock、PM 各一列（狀態、晶圓、壓力），點一列跳到該分頁
        var (llState, llH) = LlStateText(s);
        var (pmState, pmH) = PmStateText(s, run);
        C<Ellipse>("LmpSumLl").Fill = HealthBrush(llH);
        C<Ellipse>("LmpSumPm").Fill = HealthBrush(pmH);
        C<TextBlock>("TxtSumLl").Text =
            $"Loadlock  {llState}\n晶圓 {WaferText(_wafers?.Loadlock, llId, LlStage)}  {LlP(s)}";
        C<TextBlock>("TxtSumPm").Text =
            $"PM        {pmState}\n晶圓 {WaferText(_wafers?.Pm, pmId, PmStage)}  {PmP(s)} Torr" +
            (run.Length > 0 ? $"\n{run}{(step.Length > 0 ? "：" + step : "")}" : "") +
            (elapsed.Length > 0 ? $"\n經過 {elapsed}" : "") +
            (BatchWaiting ? $"\n⚠ 等人員：{_batch!.Prompt}" : "");

        var ald = m.LastAld;
        var prg = C<ProgressBar>("PrgRun");
        if (s.AldRunning && ald is { Cycles: > 0 })
        {
            double cycleMs = ald.Steps.Sum(x => (double)x.DurationMs);
            int left = Math.Max(0, ald.Cycles - s.AldCycle);
            prg.Value = 100.0 * s.AldCycle / ald.Cycles;
            C<TextBlock>("TxtProgress").Text = $"ALD cycle {s.AldCycle} / {ald.Cycles}，剩餘約 {TimeSpan.FromMilliseconds(left * cycleMs):hh\\:mm\\:ss}";
        }
        else if (BatchRunning && _batch!.Results.Count > 0)
        {
            int done = _batch.Results.Count(x => x.State == BatchItemState.Done);
            prg.Value = 100.0 * done / _batch.Results.Count;
            C<TextBlock>("TxtProgress").Text = $"批次 {done} / {_batch.Results.Count} 片完成";
        }
        else { prg.Value = 0; C<TextBlock>("TxtProgress").Text = run.Length > 0 ? "" : "沒有流程在執行"; }

        // 加熱：只列有開的組（常駐設定），沒開的組不佔版面
        var h = new StringBuilder();
        var names = m.Config.Heaters.Channels;
        int off = 0;
        for (int i = 0; i < 16; i++)
        {
            var sp = m.HeaterSetpoint(i);
            if (sp is null) { off++; continue; }
            string t = double.IsNaN(s.TempC[i]) ? " 斷線" : $"{s.TempC[i],5:0.0}";
            string n = names[i].Name.Length > 12 ? names[i].Name[..12] : names[i].Name;
            h.AppendLine($"{n,-12} {t}/{sp,3:0} {s.HeaterDutyPct[i],3:0}%");
        }
        h.Append(off == 16 ? "全部未加熱" : $"（未開 {off} 組；實際/設定 °C 輸出）");
        C<TextBlock>("TxtHeat").Text = h.ToString();

        var mfc = m.Config.Mfc.Channels;
        int chuck = Math.Max(0, names.ToList().FindIndex(x => x.Name.StartsWith("CHUCK", StringComparison.OrdinalIgnoreCase)));
        var om = new OverviewModel(s, _wafers?.Loadlock, _wafers?.Pm,
            llId, pmId,
            s.AldRunning || s.SysState == SystemState.Process, XferRunning,
            mfc.Select(c => c.Name).ToArray(), mfc.Select(c => c.Unit).ToArray(), m.MfcSetpoints, _valveNames,
            m.Config.Process.AldValveCount,
            s.TempC.Length > chuck ? s.TempC[chuck] : double.NaN, m.HeaterSetpoint(chuck), LlStage, PmStage, m.Config.ThrottleValve.Enabled);
        // 三頁共用同一張圖（主頁 / Loadlock / PM），只畫看得到的那一張
        foreach (var n in new[] { "Ov", "OvLl", "OvPm" })
            if (C<OverviewView>(n) is { IsEffectivelyVisible: true } ov) ov.Update(om);
    }
}
