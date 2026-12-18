using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>2026-12-17 通用步驟配方（第 5 版）：每步自由設定、重複區段、Dry pump 製程抽氣。</summary>
public class FreeStepTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);
    private static double?[] M(params double?[] v) => v.Concat(Enumerable.Repeat((double?)null, 8 - v.Length)).ToArray();

    /// <summary>抽底壓 → 切製程抽氣 + 通氣 → TMA / Purge / O2 / Purge ×N → 抽底壓清腔。</summary>
    private static ProcessRecipe Free(int cycles = 3) => new()
    {
        Name = "free", ProcessType = ProcessMode.Peald,
        Steps =
        {
            ProcessStep.NewPumpDown(),
            new ProcessStep { Name = "製程抽氣", Pumping = PumpMode.Process, TimeS = 1, Mfc = M(200), Purge = true }.Normalized(),
            new ProcessStep { Name = "TMA", TimeS = 0.02, Valves = 1 }.Normalized(),
            new ProcessStep { Name = "Purge", TimeS = 5 }.Normalized(),
            new ProcessStep { Name = "O2", TimeS = 0.02, Valves = 2, Mfc = M(null, null, null, null, 50) }.Normalized(),
            new ProcessStep { Name = "Purge", TimeS = 5, Mfc = M(null, null, null, null, 0) }.Normalized(),
            ProcessStep.NewPumpDown(name: "抽底壓清腔"),
        },
        Loops = { new StepLoop(2, 5, cycles) { Name = "Al2O3" } },
    };

    [Fact]
    public void BoardLoop_CompilesToOneAldStep_WithMfcPresets()
    {
        var r = Free(500);
        Assert.Empty(r.Validate());
        Assert.True(r.IsBoardLoop(r.Loops[0]));
        var c = r.Compile();
        Assert.Equal(new[] { StepKind.PumpDown, StepKind.Gas, StepKind.Ald, StepKind.PumpDown }, c.Steps.Select(x => x.Kind));
        var ald = c.Steps[2].Ald!;
        Assert.Equal("Al2O3", ald.Name);
        Assert.Equal(500, ald.Cycles);
        Assert.Equal(new ushort[] { 1, 0, 2, 0 }, ald.Steps.Select(x => x.ValveMask));
        Assert.Equal(new[] { 20, 5000, 20, 5000 }, ald.Steps.Select(x => x.DurationMs));
        Assert.Equal(2, ald.MfcPresets().Count);
        Assert.Same(c, c.Compile());   // 已編好的再編一次不變（中斷點索引一致）
    }

    [Fact]
    public void SlowLoop_RunsOnIpc_Unrolled()
    {
        // 抽氣 / 通氣循環清腔：步驟有抽氣模式 → 不能給製程板 → IPC 展開
        var r = new ProcessRecipe
        {
            Name = "cycle purge",
            Steps =
            {
                new ProcessStep { Name = "N2", TimeS = 5, Mfc = M(500), Pumping = PumpMode.Stop }.Normalized(),
                new ProcessStep { Name = "抽", End = StepEnd.Pressure, TargetTorr = 0.1, TimeS = 60, Mfc = M(0), Pumping = PumpMode.Process }.Normalized(),
            },
            Loops = { new StepLoop(0, 1, 3) },
        };
        Assert.Empty(r.Validate());
        Assert.False(r.IsBoardLoop(r.Loops[0]));
        var c = r.Compile();
        Assert.Equal(6, c.Steps.Count);
        Assert.Equal("抽（3/3）", c.Steps[5].Name);
    }

    [Fact]
    public void Validate_ShortValveStepOutsideLoop_AndRfOutsideLoop()
    {
        var r = new ProcessRecipe
        {
            Name = "bad", ProcessType = ProcessMode.Peald,
            Steps =
            {
                new ProcessStep { Name = "閥", TimeS = 0.05, Valves = 1 }.Normalized(),
                new ProcessStep { Name = "RF", TimeS = 2, Rf1W = 100 }.Normalized(),
                new ProcessStep { Name = "氣", TimeS = 0.5, Mfc = M(10) }.Normalized(),   // 只有氣體的短步驟可以
            },
        };
        var e = r.Validate().ToList();
        Assert.Equal(2, e.Count);
        Assert.Contains(e, x => x.Contains("Step 1") && x.Contains("重複區段"));
        Assert.Contains(e, x => x.Contains("Step 2") && x.Contains("RF"));
    }

    [Fact]
    public void Validate_LoopsOverlapAndO3InsideLoop()
    {
        var r = Free() with { ProcessType = ProcessMode.O3 };
        r.Steps[3] = r.Steps[3] with { O3Pct = 5 };
        r.Loops.Add(new StepLoop(5, 6, 2));
        var e = r.Validate().ToList();
        Assert.Contains(e, x => x.Contains("O3 設定只能放在重複區段的第一步"));
        Assert.Contains(e, x => x.Contains("重疊"));
    }

    [Fact]
    public void FileRoundTrip_KeepsFreeFieldsAndLoops()
    {
        var r = Free();
        var back = RecipeFile.Parse(RecipeFile.ToJson(r));
        Assert.Equal(DataFormat.Recipe, back.SchemaVersion);
        Assert.Equal(r.Loops, back.Loops);
        Assert.Equal(PumpMode.Process, back.Steps[1].Pumping);
        Assert.True(back.Steps[1].Purge);
        Assert.Equal(1, back.Steps[2].Valves);
        Assert.Equal(RecipeFile.ToJson(r), RecipeFile.ToJson(back));
    }

    [Fact]
    public async Task ProcessPumping_ClosesGvBeforeOpeningRough_TurboKeepsSpinning()
    {
        var m = FakeMachine.Hot();
        var seq = new ProcessSequencer(m, Fast);
        Assert.Equal(SequencerState.Done, await seq.RunAsync(Free()));
        // 製程抽氣：先關 GV（Turbo、前級閥維持），再開 Chamber 粗抽（找最後一次 GV 開著之後的兩筆）
        int purge = m.Log.IndexOf("PURGE True");
        int lastGv = m.Log.FindLastIndex(purge, x => x.StartsWith("VAC") && x.Contains("TurboGv"));
        var after = m.Log.Skip(lastGv + 1).Take(purge - lastGv - 1).Where(x => x.StartsWith("VAC")).ToList();
        Assert.True(after.Count >= 2, string.Join("\n", m.Log));
        Assert.DoesNotContain("ChamberRough", after[0]);   // GV 關好時粗抽還沒開
        Assert.Contains("ChamberRough", after[^1]);
        Assert.Contains("TurboOn", after[^1]);
        Assert.Contains("TurboRough", after[^1]);
        // 製程板跑 3 個 cycle，閥序 = 1,0,2,0
        Assert.Equal(3, m.Downloaded!.Cycles);
        // 最後清腔：抽底壓會再開 GV
        Assert.True(m.VacuumCommand.HasFlag(VacuumOutputs.TurboGv));
        Assert.False(m.VacuumCommand.HasFlag(VacuumOutputs.ChamberRough));
    }

    [Fact]
    public async Task PressureEnd_WaitsUntilBelowTarget()
    {
        var m = FakeMachine.Hot();
        var seq = new ProcessSequencer(m, Fast);
        var r = new ProcessRecipe
        {
            Name = "p",
            Steps = { new ProcessStep { Name = "抽到 1 Torr", Pumping = PumpMode.Process, End = StepEnd.Pressure, TargetTorr = 1, TimeS = 5 }.Normalized() },
        };
        m.SetVacuum(VacuumOutputs.DryPumpOn);
        Assert.Equal(SequencerState.Done, await seq.RunAsync(r));
        Assert.True(m.Snapshot.ChamberPressureTorr <= 1);
    }

    /// <summary>ALD 標準範本：格式正確、通過檢查、製程中用 Dry pump、ALD 交給製程板、清管由 IPC 展開。</summary>
    [Theory]
    [InlineData("ALD_標準範本_PEALD.json", ProcessMode.Peald)]
    [InlineData("ALD_標準範本_O3.json", ProcessMode.O3)]
    public void Templates_AreValid(string file, ProcessMode mode)
    {
        var path = Path.Combine(Repo.Root, "recipes", "templates", file);
        Assert.Equal(DataFormat.Recipe, DataFormat.Check(File.ReadAllText(path), DataFormat.Recipe, path));
        var r = RecipeFile.Load(path);
        Assert.Equal(mode, r.ProcessType);
        Assert.Empty(r.Validate());
        Assert.True(r.IsBoardLoop(r.Loops[0]));
        Assert.False(r.IsBoardLoop(r.Loops[1]));
        var c = r.Compile();
        var ald = Assert.Single(c.Steps, x => x.Kind == StepKind.Ald);
        Assert.Equal(100, ald.Ald!.Cycles);
        Assert.Equal(PumpMode.Process, c.Steps[2].Pumping);
        Assert.Equal(PumpMode.Base, c.Steps[^1].Pumping);
    }
}
