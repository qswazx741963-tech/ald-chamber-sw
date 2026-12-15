using Ald.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 製程中斷點與一鍵復原（規格書 3.4）：
/// 跑製程時每換一步、ALD 每 N 個 cycle 寫中斷點檔；正常做完就刪掉。中斷（警報、中止、斷電、IPC 重開）後
/// 主頁面上方黃條「上次製程中斷：…」→ 一鍵復原視窗：四步自動做完，再選續跑 / 取片 / 留在 PM。
/// 續跑：非 ALD 步驟從頭重做；ALD 從中斷的 cycle 接著跑（限工程師，履歷標「續跑」）。一鍵復原 ONLINE 也能用。
/// </summary>
public partial class MainWindow
{
    private CheckpointStore? _ckptStore;
    private RunCheckpoint? _ckpt;          // 執行中或上次中斷的中斷點
    private bool _ckptRunning;             // 目前這份中斷點的流程還在跑
    private RecoveryJob? _recovery;
    private readonly List<(TextBlock Icon, TextBlock Msg)> _recRows = new();

    private void WireRecovery()
    {
        if (_m is null) return;
        _ckptStore = new CheckpointStore(_m.Config.Recovery.CheckpointPath);
        try { _ckpt = _ckptStore.Load(); }
        catch (FormatException e) { _alarmLog?.Add("復原", "Warning", e.Message, evt: "EVENT"); }
        if (_ckpt is not null)
            _alarmLog?.Add("復原", "Warning", $"開機發現上次製程沒有正常結束：{_ckpt.Text}（{_ckpt.UpdatedUtc.ToLocalTime():MM-dd HH:mm}）", evt: "EVENT");

        var steps = C<StackPanel>("PnlRecSteps");
        for (int i = 0; i < RecoveryJob.StepNames.Length; i++)
        {
            var icon = new TextBlock { Text = "○", FontSize = 18, Width = 26, VerticalAlignment = VerticalAlignment.Top };
            var name = new TextBlock { Text = $"{i + 1} {RecoveryJob.StepNames[i]}", FontWeight = FontWeight.Bold, Width = 130 };
            var msg = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#5A6B7D")), MaxWidth = 440 };
            steps.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, name, msg } });
            _recRows.Add((icon, msg));
        }

        C<Button>("BtnResumeOpen").Click += (_, _) => OpenRecovery();
        C<Button>("BtnRecClose").Click += (_, _) => C<Border>("PnlRecovery").IsVisible = false;
        C<Button>("BtnRecStop").Click += (_, _) => _recovery?.Abort();
        C<Button>("BtnRecRun").Click += async (_, _) =>
        {
            if (_recovery is null || !Can(Permission.Recovery) || Busy) return;
            _alarmLog?.Add(OpSource, "Info", $"一鍵復原開始：{_ckpt?.Text}", evt: "OPERATOR");
            var st = await _recovery.RunAsync();
            _alarmLog?.Add("復原", st == SequencerState.Done ? "Info" : "Warning",
                st == SequencerState.Done ? "一鍵復原四步完成，等人員選下一步" : $"一鍵復原停在：{string.Join("；", _recovery.Messages.Where(x => x.Length > 0).TakeLast(1))}", evt: "STEP");
        };
        C<Button>("BtnRecResume").Click += async (_, _) =>
        {
            if (_ckpt is null || _m is null) return;
            var from = _ckpt.ResumePoint;
            bool ald = _ckpt.StepKind == StepKind.Ald && from.AldCyclesDone > 0;
            if (!await Confirm("續跑", $"{_ckpt.Text}\n" + (ald
                    ? $"ALD 從 cycle {from.AldCyclesDone + 1} 接著跑到 {_ckpt.AldCycles}，之後照配方做完。這片履歷會標「續跑」。"
                    : $"從 Step {from.Step + 1} {_ckpt.StepName} 從頭重做，之後照配方做完。") +
                    "\n片留在 PM，做完後請用 Sequence 取片。")) return;
            ProcessRecipe r;
            try { r = _ckpt.Recipe(); }
            catch (Exception e) { _status = $"中斷點的配方讀不出來：{e.Message}"; return; }
            C<Border>("PnlRecovery").IsVisible = false;
            var note = ald ? $"續跑：Step {from.Step + 1} 從 cycle {from.AldCyclesDone}" : $"續跑：Step {from.Step + 1} 重做";
            _alarmLog?.Add(OpSource, "Info", $"{note}（{_ckpt.Text}）", evt: "OPERATOR");
            var wafer = _ckpt.WaferId;
            _recovery = null;
            RunRecipe(r, wafer, from, note);
        };
        C<Button>("BtnRecUnload").Click += async (_, _) =>
        {
            if (!await Confirm("取片回 Loadlock", "自動把 PM 裡的片送回 Loadlock（開 SV → 手臂伸入 → Lift 下降 → 退回 → 關 SV）。這片履歷維持「中止」。")) return;
            C<Border>("PnlRecovery").IsVisible = false;
            _alarmLog?.Add(OpSource, "Info", $"一鍵復原：取片回 Loadlock（{_ckpt?.Text}）", evt: "OPERATOR");
            ClearCheckpoint();
            RunTransfer(TransferDirection.UnloadToLoadlock);
        };
        C<Button>("BtnRecStay").Click += async (_, _) =>
        {
            if (!await Confirm("留在 PM", "停在安全狀態，之後手動處理；中斷點記錄會清除（Event Log 與履歷保留）。")) return;
            C<Border>("PnlRecovery").IsVisible = false;
            _alarmLog?.Add(OpSource, "Info", $"一鍵復原：留在 PM（{_ckpt?.Text}）", evt: "OPERATOR");
            ClearCheckpoint();
        };
    }

    private void OpenRecovery()
    {
        if (_m is null || _ckpt is null) return;
        if (_recovery is null || _recovery.State is SequencerState.Idle or SequencerState.Aborted)
            _recovery = new RecoveryJob(_m, _m.Config.Recovery,
                () => _m.Alarms.Active.Where(a => a.Info.Level == AlarmLevel.Alarm).Select(a => $"{a.Info.Source}：{a.Info.Message}").ToList(),
                () => _wafers?.Pm is null ? "PM 晶圓位置不明：請工程師看過實物後在 Loadlock 分頁修正，再按「再試」"
                    : _wafers.Loadlock is null ? "Loadlock 晶圓位置不明：請確認後在 Loadlock 分頁修正，再按「再試」" : null);
        C<Border>("PnlRecovery").IsVisible = true;
        RenderRecovery();
    }

    /// <summary>流程開始：建立中斷點檔。</summary>
    private void StartCheckpoint(string kind, ProcessRecipe r, string wafer, long? runId)
    {
        if (_ckptStore is null) return;
        _ckpt = RunCheckpoint.Start(kind, r, "", wafer, "", _user ?? "", runId);
        _ckptRunning = true;
        SaveCheckpoint();
    }

    private void OnPosition(RunPosition p)
    {
        if (_ckpt is null) return;
        _ckpt = _ckpt.At(p);
        SaveCheckpoint();
    }

    /// <summary>流程結束：做完就刪；沒做完記下真正停住的位置與原因（黃條出現）。</summary>
    private void EndCheckpoint(SequencerState st, RunPosition? at, string reason)
    {
        _ckptRunning = false;
        if (_ckpt is null) return;
        if (st == SequencerState.Done) { ClearCheckpoint(); return; }
        if (at is not null) _ckpt = _ckpt.At(at);
        _ckpt = _ckpt with { Reason = reason };
        SaveCheckpoint();
        _recovery = null;
    }

    private void SaveCheckpoint()
    {
        try { if (_ckpt is not null) _ckptStore?.Save(_ckpt); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _alarmLog?.Add("復原", "Warning", $"中斷點檔寫入失敗：{e.Message}", evt: "EVENT"); }
    }

    private void ClearCheckpoint()
    {
        _ckpt = null;
        _ckptRunning = false;
        _recovery = null;
        _ckptStore?.Clear();
    }

    private void RenderRecovery()
    {
        var bar = C<Border>("BarResume");
        bool show = _ckpt is not null && !_ckptRunning;
        bar.IsVisible = show;
        if (show)
            C<TextBlock>("TxtResume").Text = $"⚠ 上次製程中斷：{_ckpt!.Text}（{_ckpt.UpdatedUtc.ToLocalTime():MM-dd HH:mm}）" +
                (_ckpt.Reason.Length > 0 ? $"　原因：{_ckpt.Reason}" : "　（程式重開或斷電）");
        C<Button>("BtnResumeOpen").IsEnabled = Can(Permission.Recovery);
        if (!C<Border>("PnlRecovery").IsVisible || _recovery is null || _ckpt is null) return;

        var job = _recovery;
        var from = _ckpt.ResumePoint;
        bool ald = _ckpt.StepKind == StepKind.Ald && from.AldCyclesDone > 0;
        C<TextBlock>("TxtRecInfo").Text = $"中斷點：{_ckpt.Text}　{_ckpt.UpdatedUtc.ToLocalTime():MM-dd HH:mm}" +
            (_ckpt.Reason.Length > 0 ? $"\n原因：{_ckpt.Reason}" : "") +
            "\n依序自動做完下面四步（加熱維持常駐設定、不會自己放開安全線），卡住時處理後按「再試」。";
        for (int i = 0; i < _recRows.Count; i++)
        {
            var (icon, msg) = _recRows[i];
            (icon.Text, icon.Foreground) = job.States[i] switch
            {
                RecoveryStepState.Ok => ("✓", HeatOkBg),
                RecoveryStepState.Running => ("✱", HeatRampBg),
                RecoveryStepState.Blocked => ("✗", HeatErrBg),
                _ => ("○", (IBrush)Brushes.Gray),
            };
            msg.Text = job.Messages[i];
            msg.Foreground = job.States[i] == RecoveryStepState.Blocked ? HeatErrBg : new SolidColorBrush(Color.Parse("#5A6B7D"));
        }
        bool running = job.State == SequencerState.Running;
        var run = C<Button>("BtnRecRun");
        run.Content = job.States.Any(x => x == RecoveryStepState.Blocked) ? "再試" : "開始";
        run.IsEnabled = !running && !job.Ready && Can(Permission.Recovery) && !Busy;
        C<Button>("BtnRecStop").IsEnabled = running;
        bool pmWafer = _wafers?.Pm == true;
        bool canResume = job.Ready && !Busy && pmWafer && Can(ald ? Permission.ResumeAld : Permission.Recovery)
                         && _chamber?.State.PmMaintenance != true;
        C<Button>("BtnRecResume").IsEnabled = canResume;
        C<Button>("BtnRecResume").Content = ald ? $"續跑（ALD 從 cycle {from.AldCyclesDone + 1}）" : $"續跑（Step {from.Step + 1} 重做）";
        C<Button>("BtnRecUnload").IsEnabled = job.Ready && !Busy && pmWafer && Can(Permission.Recovery);
        C<Button>("BtnRecStay").IsEnabled = job.Ready && !Busy && Can(Permission.Recovery);
        C<TextBlock>("TxtRecNext").Text =
            !Can(Permission.Recovery) ? "一鍵復原需要操作員以上登入" :
            !job.Ready ? "前四步都打勾後才能選下一步" :
            !pmWafer ? "PM 沒有片：不能續跑 / 取片，選「留在 PM」結束" :
            ald && !Can(Permission.ResumeAld) ? "ALD 續跑限工程師（2026-12-15 定案）；操作員可選取片或留在 PM" :
            _chamber?.State.PmMaintenance == true ? "PM 在維修中，不能續跑" : "";
    }
}
