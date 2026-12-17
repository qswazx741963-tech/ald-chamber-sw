using System.Text;
using Ald.Comm;
using Ald.Core;
using Ald.Data;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Ald.Hmi;

/// <summary>
/// 主畫面（底層版）：畫面只讀 MachineService.Snapshot（每 200 ms 更新一次），按鈕只呼叫 MachineService / ProcessSequencer。
/// 畫面不做任何卡控判斷以外的邏輯；被擋下的命令顯示原因。
/// </summary>
public partial class MainWindow : Window
{
    private readonly MachineService? _m;
    private readonly AlarmLog? _alarmLog;
    private readonly TrendLog? _trend;
    private ProcessSequencer? _seq;
    private string _status = "";
    private readonly string _recipeDir;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private static readonly string[] SvText = { "未知", "關", "開啟中", "開", "關閉中", "錯誤" };

    public MainWindow() : this(null, null, null, null, null, null, "recipes") { }

    public MainWindow(MachineService? machine, AlarmLog? alarmLog, TrendLog? trend, UserStore? users, MaintenanceStore? maint, RunLog? runs, string recipeDir)
    {
        AvaloniaXamlLoader.Load(this);
        _m = machine;
        _alarmLog = alarmLog;
        _trend = trend;
        _recipeDir = recipeDir;
        _users = users;
        _maint = maint;
        _runs = runs;
        Wire();
        WireAccess();
        WireTrend();
        WireTransfer();
        WireManual();
        WireOverviewClick();
        WireHeaterPage();
        WireRecipe();
        WireMfcSpecs();
        WireMaint();
        WireTower();
        WireBatch();
        WireEvents();
        WireHeater();
        WireHistory();
        WireHeader();
        WireMode();
        WireConfirm();
        WireChamber();
        WireCanister();
        WireConfig();
        WireInterlock();
        WireIo();
        WireSystem();
        WireRecovery();
        WireHeatProfile();
        WireAlarmHelp();
        _timer.Tick += (_, _) => Render();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private T C<T>(string name) where T : Control => this.FindControl<T>(name) ?? throw new InvalidOperationException(name);

    private void Wire()
    {
        if (_m is null) return;
        C<Button>("BtnReset").Click += async (_, _) => await Do("Reset", () => _m.ResetAsync(),
            detail: "解除安全狀態：先放開主控板安全線，再重置各執行板。請先確認現場沒有人員在機台內、異常原因已排除。");
        // 安全停止：不跳確認（SEMI S2：緊急停止不能多一道步驟）
        C<Button>("BtnSafe").Click += (_, _) => _ = Do("安全停止", () => { AbortAll(); _m.EnterSafe(); return Task.CompletedTask; }, confirm: false);
        C<Button>("BtnAbort").Click += (_, _) => AskAbort();
        C<Button>("BtnLlPump").Click += (_, _) => Ll(LoadlockCommand.Pump);
        C<Button>("BtnLlVent").Click += (_, _) => Ll(LoadlockCommand.Vent);
        C<Button>("BtnSvOpen").Click += (_, _) => Ll(LoadlockCommand.SvOpen);
        C<Button>("BtnSvClose").Click += (_, _) => Ll(LoadlockCommand.SvClose);
    }

    private async Task Do(string what, Func<Task> act, bool confirm = true, string? detail = null, bool danger = false)
    {
        if (confirm && !await Confirm(what, detail ?? "按「確定」送出命令。", danger)) { _status = $"{what}：已取消"; return; }
        try { await act(); _status = $"{what}：已送出"; _alarmLog?.Add(OpSource, "Info", what, evt: "OPERATOR"); }
        catch (Exception e) { _status = $"{what}：失敗（{e.Message}）"; }
    }

    private async void Ll(LoadlockCommand cmd, bool confirm = true)
    {
        if (_m is null) return;
        if (confirm && !await Confirm($"Loadlock {LlText(cmd)}", LlDetail(cmd))) { _status = $"Loadlock {LlText(cmd)}：已取消"; return; }
        var r = _m.Loadlock.Execute(cmd);
        _status = r.Allowed ? $"Loadlock {cmd}：已送出" : $"Loadlock {cmd} 被擋：{r.Reason}";
        _alarmLog?.Add(OpSource, "Info", _status, evt: "OPERATOR");
    }

    private AutoRunJob? _auto;
    private bool _runIsAuto;
    private bool SequenceRunning => _seq?.State == SequencerState.Running || _auto?.State == SequencerState.Running;
    private SequencerState? RunState => _runIsAuto ? _auto?.State : _seq?.State;
    private string RunStep => (_runIsAuto ? _auto?.Step : _seq?.Step) ?? "";

    private static string LlText(LoadlockCommand c) => c switch
    {
        LoadlockCommand.Pump => "抽氣", LoadlockCommand.Vent => "洩壓", LoadlockCommand.SvOpen => "開 SV", LoadlockCommand.SvClose => "關 SV",
        LoadlockCommand.RoughOn => "粗抽閥開", LoadlockCommand.RoughOff => "粗抽閥關", LoadlockCommand.VentOn => "洩壓閥開", LoadlockCommand.VentOff => "洩壓閥關",
        _ => c.ToString(),
    };

    private string LlDetail(LoadlockCommand c) => c switch
    {
        LoadlockCommand.Pump => "SLK 抽氣序列：Loadlock 抽到可以開 SV 的壓力。",
        LoadlockCommand.Vent => "SLK 洩壓序列：Loadlock 回到大氣，之後可以開蓋。",
        LoadlockCommand.SvOpen => "開 Slit valve（主控板檢查 LL / PM 壓差與 Turbo GV 條件，不合會擋下）。",
        LoadlockCommand.SvClose => "關 Slit valve（手臂要在 SV 外）。",
        _ => "按「確定」送出命令；主控板互鎖仍然有效。",
    };

    /// <summary>中止按鈕：危險動作確認（PM 有片 / 高溫要勾「我已確認」）。</summary>
    private async void AskAbort()
    {
        string run = RunningText(out var step);
        if (run.Length == 0 && _recovery?.State != SequencerState.Running && _heatJob?.State != SequencerState.Running) { AbortAll(); return; }
        bool danger = PmDangerous(out var why);
        if (!await Confirm("中止流程", $"中止「{(run.Length > 0 ? run : "目前動作")}」{(step.Length > 0 ? $"（{step}）" : "")}：停 ALD、關前驅物閥與 MFC，加熱與真空維持。\n" +
                "中止後會留下中斷點，可以用「一鍵復原」處理。" + (danger ? $"\n注意：{why}" : ""), danger: true, okText: "中止"))
            return;
        _alarmLog?.Add(OpSource, "Warning", $"中止流程：{run} {step}".Trim(), evt: "OPERATOR");
        AbortAll();
    }

    /// <summary>中止所有流程（安全停止、中止按鈕）。</summary>
    private void AbortAll() { _seq?.Abort(); _auto?.Abort(); _xfer?.Abort(); _leak?.Abort(); _batch?.Abort(); _recovery?.Abort(); _heatJob?.Abort(); }

    private void LogRun(string name, SequencerProgress p)
    {
        _status = $"{name}：{p.Step} {p.Message}";
        lock (_runLog) _runLog.Insert(0, $"{p.Time:HH:mm:ss} {p.Step} {p.Message}".TrimEnd());
        _alarmLog?.Add("流程", p.State == SequencerState.Failed ? "Alarm" : "Info", $"{name}：{p.Step} {p.Message}".Trim(), evt: "STEP");
    }

    /// <summary>自動跑片：送片 → 製程 → 取片 →（配方要求）回填。</summary>
    private async void RunAuto(ProcessRecipe r, string waferId = "")
    {
        if (_m is null || _wafers is null || Busy) { _status = "已有流程在執行"; return; }
        _needOp = false;
        _auto = new AutoRunJob(_m, _wafers, _m.Config.Transfer, _m.Config.Interlock.LoadlockZEnabled) { OnStall = StallAsk };
        _runIsAuto = true;
        _runName = $"自動跑片 {r.Name}";
        _runRecipe = r.Compile();
        lock (_runLog) _runLog.Clear();
        string fail = "";
        RunPosition? stopAt = null;
        var job = _auto;
        _auto.Progress += p =>
        {
            LogRun(_runName, p); TowerEvent(p, doneNeedsOperator: true);
            if (p.State is SequencerState.Failed or SequencerState.Aborted) { fail = $"{p.Step} {p.Message}".Trim(); stopAt = job.Current; }
        };
        _auto.Position += OnPosition;
        _alarmLog?.Add(OpSource, "Info", _runName, evt: "OPERATOR");
        long? id = RunStart("自動跑片", waferId, r);
        StartCheckpoint("自動跑片", r, waferId, id);
        if (waferId.Length > 0) _wafers.SetIds(waferId, null);
        await job.RunAsync(r);
        RunEnd(id, job.State, fail);
        // 開始前檢查沒過（還沒動機台）不留中斷點
        if (job.State == SequencerState.Failed && fail.StartsWith("檢查")) ClearCheckpoint();
        else EndCheckpoint(job.State, stopAt, fail);
    }

    /// <param name="waferId">null = 不記履歷、不寫中斷點（總覽的抽真空 / 回填）</param>
    /// <param name="from">一鍵復原的續跑位置</param>
    /// <param name="note">履歷種類加註（例如「續跑：Step 4 從 cycle 37」）</param>
    private async void RunRecipe(ProcessRecipe r, string? waferId = null, ResumeFrom? from = null, string note = "")
    {
        if (_m is null || Busy) { _status = "已有流程在執行"; return; }
        _needOp = false;
        _seq = new ProcessSequencer(_m) { CheckpointEveryCycles = _m.Config.Recovery.CheckpointEveryCycles, OnStall = StallAsk };
        _runIsAuto = false;
        _runName = r.Name + (from is null ? "" : "（續跑）");
        _runRecipe = r.Compile();
        lock (_runLog) _runLog.Clear();
        string fail = "";
        var seq = _seq;
        RunPosition? stopAt = null;
        seq.Progress += p =>
        {
            LogRun($"流程 {r.Name}", p); TowerEvent(p, doneNeedsOperator: false);
            if (p.State is SequencerState.Failed or SequencerState.Aborted) { fail = $"{p.Step} {p.Message}".Trim(); stopAt = seq.Current; }
        };
        long? id = waferId is null ? null : RunStart(note.Length > 0 ? $"製程（{note}）" : "製程", waferId, r);
        if (waferId is not null)
        {
            StartCheckpoint(note.Length > 0 ? "續跑" : "製程", r, waferId, id);
            seq.Position += OnPosition;
        }
        if (waferId is { Length: > 0 }) _wafers?.SetIds(null, waferId);
        await seq.RunAsync(r, from: from);
        RunEnd(id, seq.State, fail);
        if (waferId is not null)
        {
            if (seq.State == SequencerState.Failed && stopAt is null) ClearCheckpoint();   // 開始前檢查沒過
            else EndCheckpoint(seq.State, stopAt, fail);
        }
    }

    private static string P(double torr) => double.IsNaN(torr) ? "  ---   " : torr.ToString("0.00E+00");

    /// <summary>PM 互鎖壓力暫存器是整數 mTorr，低於 1 mTorr 讀到 0 → 顯示「&lt; 1E-03」而不是 0。</summary>
    private static string PmP(MachineSnapshot s)
        => s.ChamberPressureTorr == 0 ? "< 1.0E-03"
         : s.ChamberGaugeStatus == GaugeStatus.UnderRange ? "<" + P(s.ChamberPressureTorr)
         : P(s.ChamberPressureTorr);

    private void Render()
    {
        C<TextBlock>("TxtClock").Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (_m is null) { C<TextBlock>("TxtState").Text = "未設定主控板"; return; }
        var s = _m.Snapshot;
        RenderOverview(s);
        _ovRefresh?.Invoke(s);

        RenderAlarmList();
        RenderEvents();
        C<TextBlock>("TxtStatusBar").Text = _status;
        RenderManual(s);
        RenderRecipe();
        RenderAccess();
        RenderTrend();
        RenderTransfer(s);
        RenderMaint(s);
        RenderBatch();
        RenderHeater(s);
        RenderHeaterPage(s);
        RenderMode();
        RenderHistory();
        RenderTower(s);
        RenderChamber(s);
        RenderCanister();
        RenderConfig();
        RenderInterlock(s);
        RenderIo();
        RenderSystem();
        RenderRecovery();
        RenderHeatProfile();
    }
}
