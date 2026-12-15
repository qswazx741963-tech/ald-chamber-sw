using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>一鍵復原 / 續跑 / 中斷點 / 一鍵升溫 / Chamber 維修（規格書 3.3、3.4、4.4）。</summary>
public class RecoveryTests : IDisposable
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ald-rec-" + Guid.NewGuid().ToString("N"));
    public RecoveryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static ProcessRecipe Recipe() => ProcessRecipe.Of("r",
        ProcessStep.NewGas(new double?[] { null, 20, null, null, null, null, null, null }, 0.01),
        ProcessStep.NewAld(new AldRecipe { Cycles = 100, Steps = { new("A", 1, 20), new("P", 2, 50) } }, name: "ALD1"),
        ProcessStep.NewGas(new double?[8], 0.01));

    [Fact]
    public async Task Resume_AldFromCycle_RunsOnlyRemaining()
    {
        var m = FakeMachine.Hot();
        var seq = new ProcessSequencer(m, Fast);
        var r = Recipe();
        var st = await seq.RunAsync(r, from: new ResumeFrom(1, 37));
        Assert.Equal(SequencerState.Done, st);
        Assert.Equal(63, m.Downloaded!.Cycles);       // 100 − 37
        Assert.Equal(100, r.Steps[1].Ald!.Cycles);    // 原配方不被改
        Assert.Equal(0, m.Mfc[1]);                    // 結束關氣
    }

    [Fact]
    public async Task Resume_OutOfRange_Fails()
    {
        var seq = new ProcessSequencer(FakeMachine.Hot(), Fast);
        Assert.Equal(SequencerState.Failed, await seq.RunAsync(Recipe(), from: new ResumeFrom(9)));
    }

    [Fact]
    public async Task Position_EveryStep_ToCheckpointFile()
    {
        var m = FakeMachine.Hot();
        var seq = new ProcessSequencer(m, Fast);
        var store = new CheckpointStore(Path.Combine(_dir, "cp.json"));
        var cp = RunCheckpoint.Start("製程", Recipe(), "r.json", "W02", "LOT1", "op", 7);
        var seen = new List<int>();
        seq.Position += p => { seen.Add(p.Step); store.Save(cp.At(p)); };
        await seq.RunAsync(Recipe());
        Assert.Equal(new[] { 0, 1, 2 }, seen);
        var back = store.Load()!;
        Assert.Equal(2, back.Step);
        Assert.Equal("W02", back.WaferId);
        Assert.Equal("r", back.Recipe().Name);
        Assert.Equal(3, back.Recipe().Steps.Count);
        store.Clear();
        Assert.Null(store.Load());
    }

    [Fact]
    public void Checkpoint_Text_AndResumePoint()
    {
        var cp = RunCheckpoint.Start("製程", Recipe(), "", "W02", "", "", null)
            .At(new SequencePosition(1, "ALD1", StepKind.Ald, 30, 100));
        Assert.Equal("W02 r Step 2 ALD1 cycle 30/100", cp.Text);
        Assert.Equal(new ResumeFrom(1, 30), cp.ResumePoint);
        var gas = cp.At(new SequencePosition(2, "g", StepKind.Gas, 0, 0));
        Assert.Equal(new ResumeFrom(2, 0), gas.ResumePoint);     // 非 ALD 從頭重做
    }

    private static RecoveryConfig Rc => new() { PurgeS = 0.02, BaseTorr = 1e-3, PumpTimeoutS = 5 };

    [Fact]
    public async Task Recovery_FourSteps_ThenReady()
    {
        var m = FakeMachine.Hot();
        var job = new RecoveryJob(m, Rc, () => [], () => null, Fast);
        Assert.Equal(SequencerState.Done, await job.RunAsync());
        Assert.True(job.Ready);
        Assert.Contains("STOP", m.Log);
        Assert.Contains("PURGE True", m.Log);
        Assert.Equal("PURGE False", m.Log.Last(x => x.StartsWith("PURGE")));
        Assert.True(m.Snapshot.ChamberPressureTorr < 1e-3);
    }

    [Fact]
    public async Task Recovery_SafeState_Blocks_ThenRetryContinues()
    {
        var m = FakeMachine.Hot();
        m.Inject(s => s with { SafeState = true, SysState = SystemState.Safe });
        var job = new RecoveryJob(m, Rc, () => [], () => null, Fast);
        Assert.Equal(SequencerState.Failed, await job.RunAsync());
        Assert.Equal(RecoveryStepState.Ok, job.States[0]);
        Assert.Equal(RecoveryStepState.Blocked, job.States[1]);
        Assert.Contains("Reset", job.Messages[1]);
        Assert.False(job.Ready);
        m.Inject(s => s with { SafeState = false, SysState = SystemState.Idle });   // 人按了 Reset
        Assert.Equal(SequencerState.Done, await job.RunAsync());
        Assert.True(job.Ready);
    }

    [Fact]
    public async Task Recovery_WaferUnknown_Blocks()
    {
        var job = new RecoveryJob(FakeMachine.Hot(), Rc, () => [], () => "PM 晶圓位置不明", Fast);
        Assert.Equal(SequencerState.Failed, await job.RunAsync());
        Assert.Equal(RecoveryStepState.Blocked, job.States[3]);
    }

    private static HeatersConfig Hc()
    {
        var names = new[] { "PRECURSOR1", "PRECURSOR2", "PRECURSOR3", "PRECURSOR4", "PRECURSOR5", "BUBBLER", "CHAMBER_UPPER", "CHAMBER_LOWER",
                            "DELIVERY", "PRECURSOR_MODULE", "FIVE_WAY", "MAIN_VALVE", "CHUCK1", "CHUCK2", "SPARE1", "SPARE2" };
        return new HeatersConfig
        {
            Channels = names.Select(n => new HeaterChannelConfig { Name = n, LimitDegC = n.StartsWith("SPARE") ? 0 : 300 }).ToList(),
            HeatUpTimeoutMin = 0.002,
        };
    }

    [Fact]
    public void HeaterGroups_ByName()
    {
        var c = Hc().Channels;
        Assert.True(HeatStageJob.IsSource(c[0]));
        Assert.True(HeatStageJob.IsSource(c[5]));                  // BUBBLER
        Assert.False(HeatStageJob.IsSource(c[9]));                 // PRECURSOR_MODULE 是閥組
        Assert.True(HeatStageJob.IsLine(c[8]));
        Assert.False(HeatStageJob.IsLine(c[6]));                   // 腔體
        Assert.True(HeatStageJob.IsSource(c[6] with { Source = true }));   // config 可以指定
    }

    private static double?[] Target()
    {
        var t = new double?[16];
        t[0] = 80; t[6] = 150; t[8] = 120; t[11] = 120; t[12] = 250;
        return t;
    }

    [Fact]
    public async Task HeatUp_LinesFirst_ThenBottles()
    {
        var m = new FakeMachine();
        var job = new HeatStageJob(m, Hc(), Fast);
        Assert.Equal(SequencerState.Done, await job.HeatUpAsync(Target(), 5));
        int line = m.Log.IndexOf("HEAT 8 120 True"), bottle = m.Log.IndexOf("HEAT 0 80 True");
        Assert.True(line >= 0 && bottle > line);
        Assert.Equal(5, job.AtTemp);
    }

    [Fact]
    public async Task HeatUp_LineNotHot_BottleStaysOff()
    {
        var m = new FakeMachine { HeaterBroken = 8 };
        var job = new HeatStageJob(m, Hc(), Fast);
        Assert.Equal(SequencerState.Failed, await job.HeatUpAsync(Target(), 0));
        Assert.DoesNotContain("HEAT 0 80 True", m.Log);
        Assert.True(m.HeaterOn[11]);                           // 已設定的維持
    }

    [Fact]
    public void HeatUp_Precheck_LineColderThanBottle()
    {
        var t = Target(); t[8] = 60;
        var s = new FakeMachine().Snapshot;
        var e = HeatStageJob.HeatUpProblems(t, s, Hc(), busy: false);
        Assert.Contains(e, x => x.Contains("DELIVERY") && x.Contains("凝結"));
        t[8] = 400;
        Assert.Contains(HeatStageJob.HeatUpProblems(t, s, Hc(), false), x => x.Contains("上限"));
    }

    [Fact]
    public async Task CoolDown_BottlesFirst()
    {
        var m = new FakeMachine();
        m.SetHeater(0, 80, true); m.SetHeater(8, 120, true);
        m.Log.Clear();
        var job = new HeatStageJob(m, Hc(), Fast);
        Assert.Equal(SequencerState.Done, await job.CoolDownAsync(i => m.HeaterOn[i] ? m.HeaterSp[i] : null));
        Assert.True(m.Log.IndexOf("HEAT 0 0 False") < m.Log.IndexOf("HEAT 8 0 False"));
    }

    [Fact]
    public void Profiles_SaveLoadDelete()
    {
        var p = Path.Combine(_dir, "hp.json");
        var s = new HeaterProfileStore(p);
        s.Save(new HeaterProfile(" 烘烤 ", Target()));
        Assert.Throws<ArgumentException>(() => s.Save(new HeaterProfile("空", new double?[16])));
        var s2 = new HeaterProfileStore(p);
        Assert.Equal("烘烤", s2.List.Single().Name);
        Assert.Equal(250, s2.List[0].SpDegC[12]);
        s2.Delete("烘烤");
        Assert.Empty(new HeaterProfileStore(p).List);
    }

    [Fact]
    public void ChamberMaint_PersistsAndChecks()
    {
        var p = Path.Combine(_dir, "ch.json");
        var s = new ChamberMaintStore(p);
        Assert.False(s.State.PmMaintenance);
        Assert.Throws<ArgumentException>(() => s.Set(true, " ", "eng"));
        s.Set(true, "換 O-ring", "eng");
        Assert.True(new ChamberMaintStore(p).State.PmMaintenance);
        Assert.Equal("換 O-ring", new ChamberMaintStore(p).State.Reason);
        Assert.NotEmpty(ChamberMaintStore.SwitchProblems(UserRole.Operator, ControlMode.Offline, false));
        Assert.NotEmpty(ChamberMaintStore.SwitchProblems(UserRole.Engineer, ControlMode.Online, false));
        Assert.Empty(ChamberMaintStore.SwitchProblems(UserRole.Engineer, ControlMode.Offline, false));
    }
}
