using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>假機台：命令下去，下一次讀狀態就到位（溫度一步到設定值）。用來測流程引擎的步驟與失敗處理。</summary>
internal sealed class FakeMachine : IMachine, IHeaterReadback
{
    private MachineSnapshot _s = new()
    {
        Connected = true, SlotOnline = new[] { true, true, true, true, true }, SysState = SystemState.Idle,
        LoadlockFresh = true, SlitValve = LoadlockSv.Closed, ArmZ = LoadlockZ.Down, ChamberPressureTorr = 760,
        TurboGateClosed = true, ChamberGaugeStatus = GaugeStatus.OverRange, ManometerTorr = 760,
        TempC = Enumerable.Repeat(25.0, 16).ToArray(), ChamberLidClosed = true,
    };
    public readonly double[] HeaterSp = new double[16];
    public readonly bool[] HeaterOn = new bool[16];
    public readonly double[] Mfc = new double[8];
    public AldRecipe? Downloaded;
    public int AldTicks;
    public bool AldRunning;
    public bool BrokenTurbo;
    public List<string> Log = new();
    // 傳片用：PM 機構與 Loadlock（命令下去下一次讀狀態就到位）
    public int HeaterPos;
    public bool LiftUp;
    public bool LiftStuck;
    public LoadlockSv Sv = LoadlockSv.Closed;
    public int ArmPos;
    public LoadlockCommand? FailLl;
    public int HeaterBroken = -1;   // 這一組加熱升不上去
    // 漏率測試用：PM 隔離（GV / 粗抽 / vent 都關）時壓力每秒上升多少 Torr
    public double LeakTorrPerS;
    private DateTime _lastRead = DateTime.Now;
    /// <summary>製程模式檢查（null = 不檢查）。</summary>
    public Func<ProcessRecipe, IReadOnlyList<string>>? ModeCheck;
    public IReadOnlyList<string> ProcessModeProblems(ProcessRecipe r) => ModeCheck?.Invoke(r) ?? [];

    public MachineSnapshot Snapshot
    {
        get
        {
            // 每讀一次推進一點「物理」
            var s = _s;
            var t = s.TempC.ToArray();
            for (int i = 0; i < 16; i++) t[i] = HeaterOn[i] && i != HeaterBroken ? HeaterSp[i] : 25;
            double p = s.ChamberPressureTorr;
            var o = VacuumCommand;
            var now = DateTime.Now;
            double dt = (now - _lastRead).TotalSeconds;
            _lastRead = now;
            if (o.HasFlag(VacuumOutputs.ChamberVent)) p = Math.Min(760, p * 4 + 10);
            else if (o.HasFlag(VacuumOutputs.TurboGv) && s.TurboAtSpeed) p = Math.Max(1e-6, p / 10);
            else if (o.HasFlag(VacuumOutputs.ChamberRough)) p = Math.Max(0.02, p / 4);
            else p += LeakTorrPerS * dt;
            bool turbo = o.HasFlag(VacuumOutputs.TurboOn) && !BrokenTurbo;
            int cycle = s.AldCycle;
            if (AldRunning && ++AldTicks > 3) { AldRunning = false; cycle = Downloaded!.Cycles; }
            _s = s with
            {
                TempC = t, ChamberPressureTorr = p, ManometerTorr = p, IonGaugeTorr = p, DryPumpRunning = o.HasFlag(VacuumOutputs.DryPumpOn),
                TurboAtSpeed = turbo, TurboGateOpened = o.HasFlag(VacuumOutputs.TurboGv), TurboGateClosed = !o.HasFlag(VacuumOutputs.TurboGv),
                ChamberVenting = o.HasFlag(VacuumOutputs.ChamberVent), AldRunning = AldRunning, AldCycle = cycle,
                ChamberGaugeStatus = p > 700 ? GaugeStatus.OverRange : GaugeStatus.Ok,
                HeaterPosSteps = HeaterPos, HeaterDown = HeaterPos == 0, HeaterAtProcess = HeaterPos == 20000,
                HeaterAxis = AxisState.Idle, WaferLiftUp = LiftUp, WaferLiftDown = !LiftUp,
                SlitValve = Sv, ArmPosSteps = ArmPos,
            };
            return _s;
        }
    }

    public void Inject(Func<MachineSnapshot, MachineSnapshot> f) => _s = f(_s);

    /// <summary>加熱是常駐設定：測試配方用到的 #7、#8 先開在 150 °C（模擬手動頁已設好）。</summary>
    public static FakeMachine Hot()
    {
        var m = new FakeMachine();
        m.SetHeater(6, 150, true);
        m.SetHeater(7, 150, true);
        m.Log.Clear();
        return m;
    }

    public VacuumOutputs VacuumCommand { get; private set; }
    public void SetVacuum(VacuumOutputs o) { VacuumCommand = o; Log.Add($"VAC {o}"); }
    public void SetHeater(int ch, double sp, bool en, double ramp = 0) { HeaterSp[ch] = sp; HeaterOn[ch] = en; Log.Add($"HEAT {ch} {sp} {en}"); }
    public double? HeaterSetpoint(int ch) => HeaterOn[ch] ? HeaterSp[ch] : null;
    public void SetMfc(int ch, double v, bool up) { Mfc[ch] = up ? v : 0; Log.Add($"MFC {ch} {v} {up}"); }
    public void SetAldValves(ushort mask) => Log.Add($"ALDV {mask}");
    public bool AldPurge;
    public void SetAldPurge(bool open) { AldPurge = open; Log.Add($"PURGE {open}"); }
    public void DownloadAld(AldRecipe r) => Downloaded = r;
    public void StartAld() { AldRunning = true; AldTicks = 0; Log.Add("START"); }
    public void StopAld() { AldRunning = false; Log.Add("STOP"); }
    public Task<bool> LoadlockAsync(LoadlockCommand c, int a, TimeSpan t, CancellationToken ct)
    {
        Log.Add($"LL {c}");
        LastLoadlockError = "";
        if (c == FailLl) { LastLoadlockError = "主控板擋下：測試"; return Task.FromResult(false); }
        switch (c)
        {
            case LoadlockCommand.SvOpen: Sv = LoadlockSv.Open; break;
            case LoadlockCommand.SvClose: Sv = LoadlockSv.Closed; break;
            case LoadlockCommand.ArmToPm: ArmPos = 18420; break;
            case LoadlockCommand.ArmToLoadlock: ArmPos = 0; break;
            case LoadlockCommand.RoughOff: _s = _s with { LoadlockRoughOpen = false }; break;
            case LoadlockCommand.Pump: _s = _s with { LoadlockPressureUnderRange = true, LoadlockRoughOpen = true }; break;
            case LoadlockCommand.Vent: _s = _s with { LoadlockPressureUnderRange = false, LoadlockPressureTorr = 760, LoadlockRoughOpen = false }; break;
        }
        return Task.FromResult(true);
    }
    public string LastLoadlockError { get; private set; } = "";
    public Task HeaterHomeAsync(ushort sp, CancellationToken ct = default) { HeaterPos = 0; Log.Add("HEATER HOME"); return Task.CompletedTask; }
    public Task HeaterMoveAsync(int t, ushort sp, CancellationToken ct = default) { HeaterPos = t; Log.Add($"HEATER {t}"); return Task.CompletedTask; }
    public void SetWaferLift(bool up) { if (!LiftStuck) LiftUp = up; Log.Add(up ? "LIFT UP" : "LIFT DOWN"); }
    // 控壓閥（2026-12-17）
    public bool TvEnabled;
    public readonly List<ThrottleSetting> Throttles = new();
    public bool ThrottleValveEnabled => TvEnabled;
    public void SetThrottleValve(ThrottleSetting s) => Throttles.Add(s);
}

public class SequencerTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);

    private static LegacyRecipe Recipe(bool vent = true)
    {
        var sp = new double[16]; sp[6] = 150; sp[7] = 150;
        var mfc = new double[8]; mfc[1] = 20;
        return new LegacyRecipe
        {
            Name = "test", HeaterSpDegC = sp, HeatSettleS = 0.01, Mfc = mfc, GasStabilizeS = 0.01, VentAfter = vent,
            Ald = new AldRecipe { Cycles = 5, Steps = { new("A", 1, 20), new("P", 2, 50) } },
        };
    }

    [Fact]
    public async Task FullRecipe_Completes_InOrder()
    {
        var m = FakeMachine.Hot();
        var seq = new ProcessSequencer(m, Fast);
        var steps = new List<string>();
        seq.Progress += p => steps.Add(p.Step);
        var st = await seq.RunAsync(Recipe());
        Assert.Equal(SequencerState.Done, st);
        Assert.Equal(5, m.Downloaded!.Cycles);
        Assert.Contains("START", m.Log);
        Assert.All(m.Mfc, v => Assert.Equal(0, v));                       // 製程結束關氣
        Assert.True(m.Log.IndexOf("PURGE True") < m.Log.IndexOf("START"));  // ALD 前開 ALD VALVE PURGE
        Assert.False(m.AldPurge);                                           // 結束關掉
        Assert.False(m.VacuumCommand.HasFlag(VacuumOutputs.ChamberVent)); // 回填完關 vent
        Assert.False(m.VacuumCommand.HasFlag(VacuumOutputs.TurboGv));
        int iPump = steps.FindIndex(x => x.Contains(" 抽真空")), iHeat = steps.FindIndex(x => x.EndsWith(" 確認溫度")),
            iAld = steps.FindIndex(x => x.Contains("cycles")), iVent = steps.FindIndex(x => x.Contains(" 回填："));
        Assert.True(iPump >= 0, string.Join(" | ", steps));
        Assert.True(iPump < iHeat && iHeat < iAld && iAld < iVent);
        Assert.DoesNotContain(m.Log, x => x.StartsWith("HEAT"));          // 配方不改加熱設定
        Assert.DoesNotContain(steps, x => x.EndsWith("等待溫度到位"));                       // 已經穩定就不等
    }

    [Fact]
    public async Task TurboFailure_Fails_AndStopsGas()
    {
        var m = new FakeMachine { BrokenTurbo = true };
        var r = Recipe() with { TurboSpinUpTimeoutS = 0.05 };
        var seq = new ProcessSequencer(m, Fast);
        Assert.Equal(SequencerState.Failed, await seq.RunAsync(r));
        Assert.Contains("Turbo", seq.Step);
        Assert.Contains("STOP", m.Log);
    }

    [Fact]
    public async Task SafeState_DuringRun_Fails()
    {
        var m = FakeMachine.Hot();
        var sp = new double[16]; sp[0] = 100;
        var r = Recipe() with { PumpDown = false, HeaterSpDegC = sp, HeatSettleS = 5 };
        var seq = new ProcessSequencer(m, Fast);
        var task = seq.RunAsync(r);
        await Task.Delay(50);
        m.Inject(s => s with { SysState = SystemState.Safe, SafeState = true });
        Assert.Equal(SequencerState.Failed, await task);
    }

    [Fact]
    public async Task Abort_StopsAld()
    {
        var m = FakeMachine.Hot();
        var r = Recipe() with { PumpDown = false, HeatSettleS = 5 };
        var seq = new ProcessSequencer(m, Fast);
        var task = seq.RunAsync(r);
        await Task.Delay(50);
        seq.Abort();
        Assert.Equal(SequencerState.Aborted, await task);
        Assert.Contains("STOP", m.Log);
    }

    [Fact]
    public async Task NotStarted_WhenSafe()
    {
        var m = FakeMachine.Hot();
        m.Inject(s => s with { SafeState = true });
        Assert.Equal(SequencerState.Failed, await new ProcessSequencer(m, Fast).RunAsync(Recipe()));
        Assert.DoesNotContain(m.Log, x => x.StartsWith("VAC"));
    }

    [Fact]
    public async Task Heater_NotAtTemp_Waits_ThenRuns_WithoutTouchingHeater()
    {
        var m = new FakeMachine();                    // 加熱還沒開
        var seq = new ProcessSequencer(m, Fast);
        var steps = new List<string>();
        seq.Progress += p => steps.Add(p.Step);
        var task = seq.RunAsync(Recipe(vent: false) with { PumpDown = false, HeatSettleS = 0.05 });
        while (!steps.Any(x => x.EndsWith("等待溫度到位"))) await Task.Delay(5);
        await Task.Delay(50);
        Assert.Equal(SequencerState.Running, seq.State);
        m.SetHeater(6, 150, true);                    // 人員在手動頁開加熱
        m.SetHeater(7, 150, true);
        Assert.Equal(SequencerState.Done, await task);
        Assert.Equal(2, m.Log.Count(x => x.StartsWith("HEAT")));   // 只有上面手動的兩筆
    }

    [Fact]
    public async Task Heater_Timeout_SaysHowToFix()
    {
        var m = new FakeMachine();
        var seq = new ProcessSequencer(m, Fast);
        Assert.Equal(SequencerState.Failed, await seq.RunAsync(Recipe(vent: false) with { PumpDown = false, HeatTimeoutS = 0.05 }));
        Assert.DoesNotContain(m.Log, x => x.StartsWith("HEAT"));
    }

    [Fact]
    public async Task Stall_Retry_RunsStepAgain_ThenDone()
    {
        var m = new FakeMachine();
        int asked = 0;
        var seq = new ProcessSequencer(m, Fast)
        {
            OnStall = st =>
            {
                asked++;
                Assert.Contains("溫度", st.Reason + st.StepName);
                m.SetHeater(6, 150, true);            // 操作員排除原因（開加熱）後按重試
                m.SetHeater(7, 150, true);
                return Task.FromResult(StallChoice.Retry);
            },
        };
        Assert.Equal(SequencerState.Done, await seq.RunAsync(Recipe(vent: false) with { PumpDown = false, HeatTimeoutS = 0.05, HeatSettleS = 0.01 }));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Stall_Abort_Fails_WithReason()
    {
        var m = new FakeMachine();
        var seq = new ProcessSequencer(m, Fast) { OnStall = _ => Task.FromResult(StallChoice.Abort) };
        var msgs = new List<string>();
        seq.Progress += p => msgs.Add(p.Message);
        Assert.Equal(SequencerState.Failed, await seq.RunAsync(Recipe(vent: false) with { PumpDown = false, HeatTimeoutS = 0.05 }));
        Assert.Contains(msgs, x => x.Contains("操作員選擇中止"));
    }

    [Fact]
    public async Task Stall_NotAsked_InSafeState()
    {
        var m = FakeMachine.Hot();
        int asked = 0;
        var seq = new ProcessSequencer(m, Fast) { OnStall = _ => { asked++; return Task.FromResult(StallChoice.Retry); } };
        var sp = new double[16]; sp[0] = 100;
        var task = seq.RunAsync(Recipe() with { PumpDown = false, HeaterSpDegC = sp, HeatSettleS = 5 });
        await Task.Delay(50);
        m.Inject(s => s with { SysState = SystemState.Safe, SafeState = true });
        Assert.Equal(SequencerState.Failed, await task);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Mfc_ValveOpensBeforeSetpoint_SettlesBeforeAld_ClosesAfterZero()
    {
        var m = FakeMachine.Hot();
        var r = new ProcessRecipe
        {
            Name = "ald3",
            Steps =
            {
                ProcessStep.NewAld(new AldRecipe { Cycles = 1, Steps = { new("A", 1, 10) } }, name: "ALD") with
                {
                    Mfc = new double?[] { null, null, null, null, null, null, 100, null },
                },
                ProcessStep.NewVent(timeoutS: 30),
            },
        };
        var seq = new ProcessSequencer(m, Fast);
        var t0 = DateTime.Now;
        var st = await seq.RunAsync(r);
        Assert.True(st == SequencerState.Done, seq.Step);
        var log = m.Log;
        int open = log.IndexOf("MFC 6 0 True"), sp = log.IndexOf("MFC 6 100 True"), start = log.IndexOf("START");
        Assert.True(open >= 0 && open < sp && sp < start, string.Join(" | ", log));
        Assert.True(DateTime.Now - t0 >= TimeSpan.FromSeconds(ProcessRecipe.MfcSettleS));      // 進 cycle 前等流量穩定
        int zero = log.FindIndex(start, x => x == "MFC 6 0 True"), close = log.FindIndex(start, x => x == "MFC 6 0 False");
        Assert.True(zero > start && close > zero, string.Join(" | ", log));                    // 結束：先歸零再關隔離閥
    }
}
