namespace Ald.Core;

public enum RecoveryStepState { Pending, Running, Ok, Blocked }

/// <summary>
/// 製程中斷一鍵復原（規格書 3.4）：依序 1 停止製程輸出 → 2 確認機台可動 → 3 清除殘氣（吹掃 + 抽到基礎壓力）→ 4 確認晶圓位置，
/// 四步都打勾後由人選下一步（續跑 / 取片 / 留在 PM，由人機執行）。
/// 卡住的步驟停在 Blocked 並說明原因，人處理完按「再試」從那一步接著做。
/// 不會自己放開安全線：安全狀態一定要人按 Reset。加熱維持常駐設定不動。
/// </summary>
public sealed class RecoveryJob
{
    public static readonly string[] StepNames = { "停止製程輸出", "確認機台可動", "清除殘氣", "確認晶圓位置" };

    private readonly IMachine _m;
    private readonly RecoveryConfig _cfg;
    private readonly Func<IReadOnlyList<string>> _alarms;
    private readonly Func<string?> _waferProblem;
    private readonly TimeSpan _poll;
    private CancellationTokenSource? _cts;
    private ProcessSequencer? _pump;

    public RecoveryStepState[] States { get; } = new RecoveryStepState[StepNames.Length];
    public string[] Messages { get; } = new string[StepNames.Length];
    public SequencerState State { get; private set; } = SequencerState.Idle;
    /// <summary>四步都完成，可以選下一步。</summary>
    public bool Ready => States.All(x => x == RecoveryStepState.Ok);
    public event Action<SequencerProgress>? Progress;

    /// <param name="alarms">目前未排除的異常（空 = 可動）</param>
    /// <param name="waferProblem">晶圓位置有問題的說明（null = 已知）</param>
    public RecoveryJob(IMachine m, RecoveryConfig cfg, Func<IReadOnlyList<string>> alarms, Func<string?> waferProblem, TimeSpan? poll = null)
    {
        _m = m;
        _cfg = cfg;
        _alarms = alarms;
        _waferProblem = waferProblem;
        _poll = poll ?? TimeSpan.FromMilliseconds(200);
        Array.Fill(Messages, "");
    }

    public void Abort() { _cts?.Cancel(); _pump?.Abort(); }

    /// <summary>從第一個還沒完成的步驟開始做（第一次 = 從頭；卡住後再按 = 從卡住那步）。</summary>
    public async Task<SequencerState> RunAsync(CancellationToken ct = default)
    {
        if (State == SequencerState.Running) throw new InvalidOperationException("一鍵復原執行中");
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        State = SequencerState.Running;
        int start = Array.FindIndex(States, x => x != RecoveryStepState.Ok);
        if (start < 0) { State = SequencerState.Done; return State; }
        // 第 1 步不論如何都再做一次（輸出關閉一定執行）
        for (int i = 0; i < StepNames.Length; i++)
        {
            if (i > 0 && i < start) continue;
            States[i] = RecoveryStepState.Running;
            Messages[i] = "";
            Report(SequencerState.Running, i, "");
            string? blocked;
            try { blocked = await DoStepAsync(i, token); }
            catch (OperationCanceledException)
            {
                States[i] = RecoveryStepState.Pending;
                Report(SequencerState.Aborted, i, "已停止");
                return State;
            }
            catch (Exception e) { blocked = e.Message; }
            if (blocked is not null)
            {
                States[i] = RecoveryStepState.Blocked;
                Messages[i] = blocked;
                Report(SequencerState.Failed, i, blocked);
                return State;
            }
            States[i] = RecoveryStepState.Ok;
            if (Messages[i].Length == 0) Messages[i] = "完成";
            Report(SequencerState.Running, i, Messages[i]);
        }
        State = SequencerState.Done;
        Progress?.Invoke(new SequencerProgress(State, "一鍵復原", "四步完成，請選下一步", DateTime.Now));
        return State;
    }

    /// <returns>null = 完成；字串 = 卡住的原因</returns>
    private async Task<string?> DoStepAsync(int i, CancellationToken ct)
    {
        switch (i)
        {
            case 0:
                try
                {
                    _m.StopAld();
                    _m.SetAldValves(0);
                    _m.SetAldPurge(false);
                    for (int k = 0; k < 8; k++) _m.SetMfc(k, 0, false);
                    Messages[0] = "ALD 閥全關、MFC 歸零、ALD VALVE PURGE 關（加熱維持常駐設定）";
                }
                catch (Exception e) { Messages[0] = $"命令沒送到（{e.Message}），主控板看門狗會讓輸出進安全狀態"; }
                return null;   // 不會卡：送不到時主控板 / 執行板自己會關
            case 1:
            {
                var s = _m.Snapshot;
                if (!s.Connected) return "主控板未連線";
                if (!s.AllOnline) return "有控制板離線";
                if (s.SafeState) return "系統在安全狀態：請確認現場後按上方 Reset，再按「再試」";
                var a = _alarms();
                if (a.Count > 0) return "還有異常未排除：" + string.Join("；", a.Take(3));
                return null;
            }
            case 2:
            {
                if (_cfg.PurgeS > 0)
                {
                    _m.SetAldPurge(true);
                    if (_cfg.PurgeMfc > 0) _m.SetMfc(_cfg.PurgeMfc - 1, _cfg.PurgeFlow, true);
                    var end = DateTime.Now.AddSeconds(_cfg.PurgeS);
                    try
                    {
                        while (DateTime.Now < end)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (_m.Snapshot.SafeState) return "吹掃中進入安全狀態";
                            await Task.Delay(_poll, ct);
                        }
                    }
                    finally
                    {
                        _m.SetAldPurge(false);
                        if (_cfg.PurgeMfc > 0) _m.SetMfc(_cfg.PurgeMfc - 1, 0, false);
                    }
                }
                if (_m.Snapshot.ChamberPressureTorr < _cfg.BaseTorr)
                {
                    Messages[2] = $"吹掃 {_cfg.PurgeS:0} s，PM 已在基礎壓力";
                    return null;
                }
                _pump = new ProcessSequencer(_m, _poll);
                string fail = "";
                _pump.Progress += p => { if (p.State == SequencerState.Failed) fail = $"{p.Step} {p.Message}".Trim(); };
                var st = await _pump.RunAsync(ProcessRecipe.PumpOnly("一鍵復原抽氣", new PumpParams { BaseTorr = _cfg.BaseTorr }, _cfg.PumpTimeoutS), ct);
                ct.ThrowIfCancellationRequested();
                if (st != SequencerState.Done)
                    return $"抽氣沒有完成（目前 {_m.Snapshot.ChamberPressureTorr:0.0E+00} Torr）：{fail}";
                Messages[2] = $"吹掃 {_cfg.PurgeS:0} s、抽到 {_m.Snapshot.ChamberPressureTorr:0.0E+00} Torr";
                return null;
            }
            default:
                return _waferProblem();
        }
    }

    private void Report(SequencerState st, int i, string msg)
    {
        State = st;
        Progress?.Invoke(new SequencerProgress(st, $"{i + 1} {StepNames[i]}", msg, DateTime.Now));
    }
}
