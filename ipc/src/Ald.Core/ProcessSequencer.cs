namespace Ald.Core;

public enum SequencerState { Idle, Running, Done, Aborted, Failed }

public sealed record SequencerProgress(SequencerState State, string Step, string Message, DateTime Time);

/// <summary>從哪裡接著跑（一鍵復原的「續跑」）：Step = 步驟索引（0 起算）；AldCyclesDone = 該 ALD 步驟已完成的 cycle（非 ALD 步驟為 0 = 從頭重做）。</summary>
public sealed record ResumeFrom(int Step, int AldCyclesDone = 0);

/// <summary>流程位置（寫中斷點檔用）：步驟索引、步驟名稱、ALD 已完成 cycle（含續跑前的）。</summary>
/// <summary>流程停住（非 ALD 步驟失敗）時問操作員的內容。</summary>
public sealed record StepStall(int Step, string StepName, string Reason);
public enum StallChoice { Retry, Abort }

public sealed record RunPosition(int Step, string StepName, StepKind Kind, int AldCyclesDone, int AldCycles);

/// <summary>
/// 流程引擎：照 ProcessRecipe 一步一步下命令、等狀態。每一步都有逾時；
/// 失敗或中止時把 PM 帶到安全狀態（停 ALD、關前驅物閥與 MFC；加熱維持、真空維持），不自動 vent。
/// 硬體保護不靠這裡：主控板 / 執行板的互鎖一直有效。
/// </summary>
public sealed class ProcessSequencer
{
    private readonly IMachine _m;
    private readonly TimeSpan _poll;
    private CancellationTokenSource? _cts;

    public SequencerState State { get; private set; } = SequencerState.Idle;
    public string Step { get; private set; } = "";
    public event Action<SequencerProgress>? Progress;
    /// <summary>每換一步、ALD 每 <see cref="CheckpointEveryCycles"/> 個 cycle 通知一次（寫中斷點檔）。</summary>
    public event Action<RunPosition>? Position;
    public int CheckpointEveryCycles { get; init; } = 10;
    /// <summary>目前位置（還沒開始 = null）。</summary>
    public RunPosition? Current { get; private set; }
    /// <summary>
    /// 流程停住對話框（規格書 3.3，2026-12-15）：非 ALD 步驟失敗（逾時、條件不符）時不直接結束，先問操作員「重試這一步 / 中止」。
    /// 等待期間輸出維持原樣（抽氣照抽）；ALD 步驟不可重試（要先一鍵復原再續跑）；安全狀態、離線一律直接結束。null = 不問，直接失敗。
    /// </summary>
    public Func<StepStall, Task<StallChoice>>? OnStall { get; init; }

    /// <param name="poll">檢查狀態的間隔（測試可以設很短）</param>
    public ProcessSequencer(IMachine machine, TimeSpan? poll = null)
    {
        _m = machine;
        _poll = poll ?? TimeSpan.FromMilliseconds(200);
    }

    public void Abort() => _cts?.Cancel();

    /// <param name="from">續跑位置；null = 從頭跑</param>
    public async Task<SequencerState> RunAsync(ProcessRecipe r, CancellationToken ct = default, ResumeFrom? from = null)
    {
        if (State == SequencerState.Running) throw new InvalidOperationException("流程執行中");
        var errors = r.Validate().ToList();
        r = r.Compile();   // 重複區段：製程板區段 → ALD 步驟、IPC 區段展開（步驟索引以編好的為準）
        r = r with { Steps = r.Steps.Select(x => x.Normalized()).ToList() };
        if (errors.Count > 0) { Report(SequencerState.Failed, "檢查配方", string.Join("；", errors)); return State; }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        Report(SequencerState.Running, "開始", r.Name);
        try
        {
            Require(_m.Snapshot.AllOnline, "主控板或控制板離線");
            Require(!_m.Snapshot.SafeState, "系統在安全狀態，請先 Reset");
            var modeProblems = _m.ProcessModeProblems(r);
            if (modeProblems.Count > 0) throw new SequenceException(string.Join("；", modeProblems));
            var mfc = new double[8];
            var opened = new bool[8];
            int first = 0, skipCycles = 0;
            if (from is not null)
            {
                if (from.Step < 0 || from.Step >= r.Steps.Count) throw new SequenceException($"續跑位置 Step {from.Step + 1} 超出配方範圍");
                first = from.Step;
                var fs = r.Steps[first];
                skipCycles = fs.Kind == StepKind.Ald && fs.Ald is { } a0 ? Math.Clamp(from.AldCyclesDone, 0, a0.Cycles) : 0;
                // 前面跳過的步驟：只推算 MFC 應該在的設定，不下命令（續跑那一步會一次開好）
                for (int i = 0; i < first; i++)
                {
                    var st0 = r.Steps[i];
                    if (st0.Kind is StepKind.Vent or StepKind.PumpDown) { Array.Clear(mfc); continue; }
                    if (st0.Mfc is { } m0) for (int k = 0; k < 8 && k < m0.Length; k++) if (m0[k] is { } v0) mfc[k] = v0;
                    if (st0.Kind == StepKind.Ald && st0.Ald is { } a1) mfc = a1.MfcAfter(mfc);
                }
                Report(SequencerState.Running, "續跑", $"從 Step {first + 1} {fs.Name}{(skipCycles > 0 ? $" cycle {skipCycles}" : "")} 接著跑");
            }
            for (int i = first; i < r.Steps.Count; i++)
            {
                var st = r.Steps[i];
                string at = r.Steps.Count > 1 ? $"Step {i + 1}/{r.Steps.Count} {st.Name}" : st.Name;
                int done0 = i == first ? skipCycles : 0;
                Mark(new RunPosition(i, st.Name, st.Kind, done0, st.Ald?.Cycles ?? 0));
                while (true)
                {
                try
                {
                switch (st.Kind)
                {
                    case StepKind.PumpDown:
                        await GasOffAsync(mfc, opened, token);
                        await PumpDownAsync(st, at, token);
                        break;
                    case StepKind.HeatCheck:
                        await ApplyPumpingAsync(st, at, token);
                        ApplyThrottle(st);
                        ApplyValves(st);
                        await ApplyMfcAsync(r, st, mfc, opened, token);
                        await HeatAsync(st, at, token);
                        break;
                    case StepKind.Gas:
                        SetStep(at);
                        await ApplyPumpingAsync(st, at, token);
                        ApplyThrottle(st);
                        ApplyValves(st);
                        await ApplyMfcAsync(r, st, mfc, opened, token);
                        if (st.End == StepEnd.Pressure) await PressureAsync(st, at, token);
                        else await DelayAsync(st.TimeS, token);
                        break;
                    case StepKind.Ald:
                        // ALD3 閥：載氣（MFC + 前後隔離閥）在 cycle 前開好、流量穩定才開始，cycle 中不動
                        ApplyThrottle(st);
                        if (await ApplyMfcAsync(r, st, mfc, opened, token))
                        {
                            SetStep($"{at}：等 MFC 流量穩定");
                            await DelayAsync(ProcessRecipe.MfcSettleS, token);
                        }
                        mfc = await AldAsync(i, st, at, mfc, done0, token);
                        break;
                    case StepKind.Vent:
                        await GasOffAsync(mfc, opened, token);
                        await VentAsync(st, at, token);
                        break;
                }
                break;
                }
                catch (SequenceException e) when (OnStall is not null && st.Kind != StepKind.Ald && !_m.Snapshot.SafeState && _m.Snapshot.AllOnline && !token.IsCancellationRequested)
                {
                    Report(SequencerState.Running, at, $"流程停住：{e.Message}（等操作員選擇）");
                    var choice = await OnStall(new StepStall(i, st.Name, e.Message)).WaitAsync(token);
                    if (choice != StallChoice.Retry) throw new SequenceException($"{e.Message}（操作員選擇中止）");
                    Report(SequencerState.Running, at, "操作員選擇重試這一步");
                }
                }
            }
            EndProcess();
            Report(SequencerState.Done, "完成", r.Name);
        }
        catch (OperationCanceledException)
        {
            SafeStop();
            Report(SequencerState.Aborted, Step, "使用者中止，已停 ALD、關前驅物閥與 MFC");
        }
        catch (SequenceException e)
        {
            SafeStop();
            Report(SequencerState.Failed, Step, e.Message);
        }
        catch (Exception e)   // 通訊中斷、命令被拒（例如超過加熱上限）
        {
            SafeStop();
            Report(SequencerState.Failed, Step, e.Message);
        }
        return State;
    }

    // ------------------------------------------------------------ 步驟
    private async Task PumpDownAsync(ProcessStep st, string at, CancellationToken ct)
    {
        var p = st.Pump ?? new PumpParams();
        double timeout = st.TimeS;
        SetStep($"{at}：Dry pump");
        Require(_m.Snapshot.SlitClosed, "Slit valve 未關");
        Vac(VacuumOutputs.DryPumpOn, on: true);
        Vac(VacuumOutputs.ChamberVent, on: false);
        if (_m.ThrottleValveEnabled) _m.SetThrottleValve(ThrottleSetting.FullOpen);   // 粗抽走控壓閥那條管路
        await WaitAsync(s => s.DryPumpRunning, 60, "Dry pump 沒有啟動", ct);

        if (!(_m.Snapshot.ChamberPressureTorr < p.CrossoverTorr))
        {
            SetStep($"{at}：粗抽");
            Vac(VacuumOutputs.TurboGv, on: false);
            Vac(VacuumOutputs.ChamberRough, on: true);
            await WaitAsync(s => s.ChamberPressureTorr < p.CrossoverTorr, timeout,
                $"粗抽 {timeout:F0} s 內沒有低於 {p.CrossoverTorr} Torr（漏氣？）", ct);
        }

        SetStep($"{at}：Turbo 啟動");
        Vac(VacuumOutputs.TurboRough | VacuumOutputs.TurboOn, on: true);
        await WaitAsync(s => s.TurboAtSpeed, p.TurboSpinUpTimeoutS, "Turbo 沒有到達轉速", ct);

        SetStep($"{at}：開 Turbo GV");
        Vac(VacuumOutputs.ChamberRough, on: false);
        Vac(VacuumOutputs.TurboGv, on: true);
        await WaitAsync(s => s.TurboGateOpened, 30, "Turbo gate valve 沒有打開（互鎖擋下？）", ct);
        await WaitAsync(s => s.ChamberPressureTorr < p.BaseTorr, timeout,
            $"沒有抽到 base pressure {p.BaseTorr:G3} Torr", ct);
    }

    /// <summary>
    /// 通用步驟的抽氣模式：製程抽氣 = 關 GV（Turbo 保持轉速、前級閥維持，2026-12-17 使用者定案）再開 Chamber 粗抽閥，
    /// 用 Dry pump 直接抽腔體；停止 = 關 GV 與粗抽閥。沿用 = 不動。
    /// </summary>
    private async Task ApplyPumpingAsync(ProcessStep st, string at, CancellationToken ct)
    {
        switch (st.Pumping)
        {
            case PumpMode.Process:
                if ((_m.VacuumCommand & VacuumOutputs.ChamberRough) != 0 && (_m.VacuumCommand & VacuumOutputs.TurboGv) == 0) return;
                SetStep($"{at}：切 Dry pump 製程抽氣");
                Require(_m.Snapshot.SlitClosed, "Slit valve 未關");
                Vac(VacuumOutputs.DryPumpOn, on: true);
                Vac(VacuumOutputs.ChamberVent, on: false);
                await WaitAsync(s => s.DryPumpRunning, 60, "Dry pump 沒有啟動", ct);
                Vac(VacuumOutputs.TurboGv, on: false);
                await WaitAsync(s => s.TurboGateClosed, 30, "Turbo gate valve 沒有關", ct);
                Vac(VacuumOutputs.ChamberRough, on: true);
                SetStep(at);
                break;
            case PumpMode.Stop:
                Vac(VacuumOutputs.TurboGv | VacuumOutputs.ChamberRough, on: false);
                await WaitAsync(s => s.TurboGateClosed, 30, "Turbo gate valve 沒有關", ct);
                break;
        }
    }

    /// <summary>控壓閥（2026-12-17）：步驟有設定才下；機台沒裝就略過。主控板在 vent / 安全狀態會蓋掉。</summary>
    private void ApplyThrottle(ProcessStep st)
    {
        if (st.Throttle is { } tv && _m.ThrottleValveEnabled) _m.SetThrottleValve(tv);
    }

    /// <summary>非製程板區段的步驟：ALD 閥與 ALD VALVE PURGE 由 IPC 直接設定（空白 = 關）。</summary>
    private void ApplyValves(ProcessStep st)
    {
        _m.SetAldValves(st.Valves);
        _m.SetAldPurge(st.Purge);
    }

    private async Task PressureAsync(ProcessStep st, string at, CancellationToken ct)
    {
        double target = st.TargetTorr ?? 0;
        SetStep($"{at}：等壓力{(st.PressureRising ? "升到" : "降到")} {target:G3} Torr");
        await WaitAsync(s => st.PressureRising ? s.ChamberPressureTorr >= target : s.ChamberPressureTorr <= target,
            st.TimeS, $"{at}：{st.TimeS:0} s 內壓力沒有{(st.PressureRising ? "升到" : "降到")} {target:G3} Torr", ct);
    }

    private async Task HeatAsync(ProcessStep st, string at, CancellationToken ct)
    {
        var h = st.Heat ?? new HeatParams();
        var used = Enumerable.Range(0, 16).Where(i => i < h.HeaterSpDegC.Length && h.HeaterSpDegC[i] > 0).ToArray();
        if (used.Length == 0) return;
        SetStep(at);
        bool Ok(MachineSnapshot s, int i) => Math.Abs(s.TempC[i] - h.HeaterSpDegC[i]) <= h.ToleranceC;
        if (used.All(i => Ok(_m.Snapshot, i))) return;   // 常駐加熱已經穩定在設定溫度

        SetStep($"{at}：等待溫度到位");
        var deadline = DateTime.Now.AddSeconds(st.TimeS);
        DateTime? inSince = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            CheckHealthy();
            var s = _m.Snapshot;
            if (used.All(i => Ok(s, i))) inSince ??= DateTime.Now; else inSince = null;
            if (inSince is { } t && (DateTime.Now - t).TotalSeconds >= h.SettleS) return;
            if (DateTime.Now > deadline)
            {
                var bad = used.Where(i => !Ok(s, i)).Select(i => $"#{i + 1} {s.TempC[i]:F1}/{h.HeaterSpDegC[i]:F0} °C");
                throw new SequenceException($"溫度沒有到位：{string.Join("、", bad)}（加熱在加熱頁設定，配方不會改加熱）");
            }
            await Task.Delay(_poll, ct);
        }
    }

    /// <summary>
    /// 套用這步的 MFC 設定。第一次用到氣體時，整個配方會用到的通道一起開上游閥
    /// （ALD 子步驟才切換的通道也先開，製程板切換時只改流量、不動閥）。
    /// </summary>
    /// <summary>
    /// 套用這一步的 MFC 設定。第一次用到的通道：先開隔離閥（設定值 0）、等 0.5 s 閥開到位，再給設定值，避免流量衝擊。
    /// 回傳 true = 有改到流量或開了閥（呼叫端決定要不要等流量穩定）。
    /// </summary>
    private async Task<bool> ApplyMfcAsync(ProcessRecipe r, ProcessStep st, double[] cur, bool[] opened, CancellationToken ct)
    {
        var set = st.Mfc;
        bool any = false;
        var newly = Enumerable.Range(0, 8).Where(i => r.MfcUsed(i) && !opened[i]).ToList();
        foreach (var i in newly) { _m.SetMfc(i, 0, true); opened[i] = true; }
        if (newly.Count > 0) { any = true; await DelayAsync(ValveOpenS, ct); }
        for (int i = 0; i < 8; i++)
        {
            bool change = set is { } m && i < m.Length && m[i] is { } v && (Math.Abs(v - cur[i]) > 1e-9 || newly.Contains(i));
            if (set is { } m2 && i < m2.Length && m2[i] is { } v2) { if (Math.Abs(v2 - cur[i]) > 1e-9) any = true; cur[i] = v2; }
            if (change || newly.Contains(i)) _m.SetMfc(i, cur[i], opened[i]);
        }
        return any;
    }

    /// <summary>MFC 隔離閥開到位的等待時間（氣動閥約 0.1~0.3 s）。</summary>
    private const double ValveOpenS = 0.5;

    /// <summary>關氣（正常結束用，跟 SafeStop 不同）：關 ALD 閥 → MFC 設定值歸零、隔離閥還開著讓流量降下來 → 等 1 s → 關隔離閥。</summary>
    private async Task GasOffAsync(double[] cur, bool[] opened, CancellationToken ct)
    {
        _m.SetAldValves(0);
        _m.SetAldPurge(false);
        bool wasOpen = opened.Any(x => x);
        for (int i = 0; i < 8; i++) { _m.SetMfc(i, 0, opened[i]); cur[i] = 0; }
        if (wasOpen) await DelayAsync(1.0, ct);
        for (int i = 0; i < 8; i++) { _m.SetMfc(i, 0, false); opened[i] = false; }
    }

    /// <returns>這段跑完後的 MFC 設定（下一步的起點）</returns>
    private async Task<double[]> AldAsync(int index, ProcessStep st, string at, double[] mfcStart, int done0, CancellationToken ct)
    {
        var full = st.Ald!;
        if (full.Name != st.Name) full.Name = st.Name;
        // 續跑：只跑剩下的 cycle（步驟表一樣，次數 = 總數 − 已完成）
        var ald = done0 <= 0 ? full : new AldRecipe { Name = full.Name, Cycles = full.Cycles - done0, Steps = full.Steps, O3SetPct = full.O3SetPct };
        if (ald.Cycles <= 0) return full.MfcAfter(mfcStart);
        SetStep(done0 > 0 ? $"{at}：續跑 cycle {done0 + 1}~{full.Cycles}" : $"{at}：{ald.Cycles} cycles");
        Require(_m.Snapshot.SlitClosed && _m.Snapshot.ArmClearOfSv, "Slit valve 未關或手臂未退出");
        if (ald.UsesRf) throw new SequenceException("配方有 RF 步驟，但 RF 控制還沒接上（硬體待確認）");
        if (ald.O3SetPct > 0) throw new SequenceException("配方有使用 O3，但 O3 產生器控制還沒接上（硬體待確認）");
        _m.SetAldPurge(true);        // MFC 匯流 → ALD 閥組的進氣閥，到 GasOff / 結束才關
        _m.DownloadAld(ald);
        await DelayAsync(0.3, ct);   // 讓步驟表經背板送到製程板
        _m.StartAld();
        await WaitAsync(s => s.AldRunning, 5, "ALD 沒有開始（主控板互鎖擋下或參數被拒）", ct);
        double timeout = st.TimeS > 0 ? st.TimeS : ald.TotalSeconds * 1.2 + 30;
        var deadline = DateTime.Now.AddSeconds(timeout);
        int lastMark = done0;
        while (_m.Snapshot.AldRunning)
        {
            ct.ThrowIfCancellationRequested();
            int doneNow = done0 + _m.Snapshot.AldCycle;
            if (doneNow - lastMark >= CheckpointEveryCycles)
            {
                lastMark = doneNow - doneNow % CheckpointEveryCycles;
                Mark(new RunPosition(index, st.Name, StepKind.Ald, lastMark, full.Cycles));
            }
            UpdateCycle(index, st.Name, done0 + _m.Snapshot.AldCycle, full.Cycles);
            CheckHealthy();
            SetStep($"{at}：cycle {done0 + _m.Snapshot.AldCycle}/{full.Cycles}", quiet: true);
            if (DateTime.Now > deadline) throw new SequenceException($"{at} 執行逾時");
            await Task.Delay(_poll, ct);
        }
        if (_m.Snapshot.AldCycle < ald.Cycles)
        {
            UpdateCycle(index, st.Name, done0 + _m.Snapshot.AldCycle, full.Cycles);
            throw new SequenceException($"{at} 中斷在 cycle {done0 + _m.Snapshot.AldCycle}/{full.Cycles}");
        }
        UpdateCycle(index, st.Name, full.Cycles, full.Cycles);

        // 子步驟切換過的 MFC：先把設定值改成最後的值，再下 STOP 解除製程板的覆寫，流量不會跳動
        var after = ald.MfcAfter(mfcStart);
        if (ald.UsesMfcSwitch)
            for (int i = 0; i < 8; i++)
                if (after[i] != mfcStart[i]) _m.SetMfc(i, after[i], true);
        _m.StopAld();
        return after;
    }

    private void EndProcess()
    {
        SetStep("製程結束");
        _m.SetAldValves(0);
        _m.SetAldPurge(false);
        for (int i = 0; i < 8; i++) _m.SetMfc(i, 0, false);   // 加熱維持常駐設定
        if (_m.ThrottleValveEnabled) _m.SetThrottleValve(ThrottleSetting.FullOpen);   // 控壓閥全開，製程後清腔抽得快
    }

    private async Task VentAsync(ProcessStep st, string at, CancellationToken ct)
    {
        var v = st.Vent ?? new VentParams();
        SetStep($"{at}：關 GV、停 Turbo");
        Vac(VacuumOutputs.TurboGv | VacuumOutputs.ChamberRough, on: false);
        await WaitAsync(s => s.TurboGateClosed, 30, "Turbo gate valve 沒有關", ct);
        Vac(VacuumOutputs.TurboOn, on: false);
        await WaitAsync(s => !s.TurboAtSpeed, v.TurboSpinDownTimeoutS, "Turbo 沒有降速", ct);
        SetStep($"{at}：Vent");
        Vac(VacuumOutputs.ChamberVent, on: true);
        await WaitAsync(s => s.ChamberVenting, 10, "Vent 閥沒有打開（互鎖擋下？）", ct);
        await WaitAsync(s => s.ManometerTorr >= v.TargetTorr || s.ChamberGaugeStatus == GaugeStatus.OverRange,
            st.TimeS, "回填逾時", ct);
        Vac(VacuumOutputs.ChamberVent, on: false);
    }

    // ------------------------------------------------------------ 工具
    private void Mark(RunPosition p) { Current = p; Position?.Invoke(p); }

    /// <summary>只更新目前位置（不寫檔），中斷時拿來顯示真正停在哪個 cycle。</summary>
    private void UpdateCycle(int index, string name, int done, int total)
        => Current = new RunPosition(index, name, StepKind.Ald, done, total);

    private void Vac(VacuumOutputs bits, bool on)
        => _m.SetVacuum(on ? _m.VacuumCommand | bits : _m.VacuumCommand & ~bits);

    private void SafeStop()
    {
        try
        {
            _m.StopAld();
            _m.SetAldValves(0);
            _m.SetAldPurge(false);
            for (int i = 0; i < 8; i++) _m.SetMfc(i, 0, false);
            if (_m.ThrottleValveEnabled) _m.SetThrottleValve(ThrottleSetting.FullOpen);   // 全開讓 purge 把殘氣抽走
        }
        catch (Exception) { /* 通訊中斷時主控板看門狗會讓全機進安全狀態 */ }
    }

    private void CheckHealthy()
    {
        var s = _m.Snapshot;
        if (!s.AllOnline) throw new SequenceException("主控板或控制板離線");
        if (s.SafeState) throw new SequenceException("系統進入安全狀態");
    }

    private static void Require(bool ok, string why) { if (!ok) throw new SequenceException(why); }

    private async Task WaitAsync(Func<MachineSnapshot, bool> cond, double timeoutS, string failMsg, CancellationToken ct)
    {
        var deadline = DateTime.Now.AddSeconds(timeoutS);
        while (!cond(_m.Snapshot))
        {
            ct.ThrowIfCancellationRequested();
            CheckHealthy();
            if (DateTime.Now > deadline) throw new SequenceException(failMsg);
            await Task.Delay(_poll, ct);
        }
    }

    private async Task DelayAsync(double seconds, CancellationToken ct)
    {
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end) { CheckHealthy(); await Task.Delay(_poll, ct); }
    }

    private void SetStep(string step, bool quiet = false)
    {
        if (step == Step) return;
        Step = step;
        if (!quiet) Report(SequencerState.Running, step, "");
    }

    private void Report(SequencerState st, string step, string msg)
    {
        State = st;
        Step = step;
        Progress?.Invoke(new SequencerProgress(st, step, msg, DateTime.Now));
    }

    private sealed class SequenceException(string message) : Exception(message);
}
