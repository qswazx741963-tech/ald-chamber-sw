using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>製程模式 PEALD / O3：機型設定＋硬體確認（KIT_ID）＋配方標記，三方一致才能跑。</summary>
public class ProcessModeTests
{
    private static readonly ProcessHwConfig Hw = new() { RequireKitId = true, RfReady = true, O3Ready = true };
    private static ProcessModeState State(ProcessMode? m) => new(m, "eng", DateTime.UtcNow);
    private static MachineSnapshot Snap(ProcessKit kit) => new() { Connected = true, Kit = kit };

    private static ProcessRecipe Peald() => new()
    {
        Name = "peald", ProcessType = ProcessMode.Peald,
        Segments = [new AldRecipe { Cycles = 1, Steps = { new AldStep("A", 1, 20) { Rf1W = 100 } } }],
    };

    private static ProcessRecipe O3() => new()
    {
        Name = "o3", ProcessType = ProcessMode.O3,
        Segments = [new AldRecipe { Cycles = 1, O3SetPct = 50, Steps = { new AldStep("O3", 1, 20) } }],
    };

    [Theory]
    [InlineData(true, false, ProcessKit.Peald)]
    [InlineData(false, true, ProcessKit.O3)]
    [InlineData(false, false, ProcessKit.None)]
    [InlineData(true, true, ProcessKit.Invalid)]
    public void KitId_Decoding(bool id0, bool id1, ProcessKit want) => Assert.Equal(want, ProcessModes.KitFromBits(id0, id1));

    [Fact]
    public void AllMatch_CanRun()
    {
        Assert.Empty(ProcessModes.RunProblems(State(ProcessMode.Peald), Peald(), Snap(ProcessKit.Peald), Hw));
        Assert.Empty(ProcessModes.RunProblems(State(ProcessMode.O3), O3(), Snap(ProcessKit.O3), Hw));
    }

    [Fact]
    public void RecipeTypeDiffersFromMode_Denied()
    {
        var e = ProcessModes.RunProblems(State(ProcessMode.O3), Peald(), Snap(ProcessKit.O3), Hw);
        Assert.Contains(e, x => x.Contains("配方是 PEALD") && x.Contains("O3 模式"));
    }

    [Theory]
    [InlineData(ProcessKit.None)]
    [InlineData(ProcessKit.O3)]
    [InlineData(ProcessKit.Invalid)]
    public void KitDiffersFromMode_Denied(ProcessKit kit)
        => Assert.Contains(ProcessModes.RunProblems(State(ProcessMode.Peald), Peald(), Snap(kit), Hw), x => x.Contains("硬體確認不符"));

    [Fact]
    public void KitNotChecked_WhenRequireKitIdOff()
        => Assert.Empty(ProcessModes.RunProblems(State(ProcessMode.Peald), Peald(), Snap(ProcessKit.None), Hw with { RequireKitId = false }));

    [Fact]
    public void ModeUnknown_Denied()
        => Assert.Contains(ProcessModes.RunProblems(State(null), Peald(), Snap(ProcessKit.Peald), Hw), x => x.Contains("未設定"));

    [Fact]
    public void RfOrO3NotReady_Denied()
    {
        var hw = Hw with { RfReady = false, O3Ready = false };
        Assert.Contains(ProcessModes.RunProblems(State(ProcessMode.Peald), Peald(), Snap(ProcessKit.Peald), hw), x => x.Contains("RF 控制還沒接上"));
        Assert.Contains(ProcessModes.RunProblems(State(ProcessMode.O3), O3(), Snap(ProcessKit.O3), hw), x => x.Contains("O3 產生器控制還沒接上"));
    }

    [Fact]
    public void Validate_RejectsWrongFeatureForType()
    {
        Assert.Contains(Peald() with { ProcessType = ProcessMode.O3 } is var a ? a.Validate() : [], x => x.Contains("O3 配方不能有 RF"));
        Assert.Contains(O3() with { ProcessType = ProcessMode.Peald } is var b ? b.Validate() : [], x => x.Contains("PEALD 配方不能設定 O3"));
        Assert.Empty(Peald().Validate());
        Assert.Empty(O3().Validate());
    }

    [Fact]
    public void OldRecipe_GetsProcessTypeInferred()
    {
        const string v2NoO3 = """{ "schemaVersion": 2, "name": "a", "segments": [ { "cycles": 1, "steps": [ { "label": "A", "valveMask": 1, "durationMs": 20 } ] } ] }""";
        const string v2O3 = """{ "schemaVersion": 2, "name": "b", "segments": [ { "cycles": 1, "o3SetPct": 30, "steps": [ { "label": "A", "valveMask": 1, "durationMs": 20 } ] } ] }""";
        Assert.Equal(ProcessMode.Peald, RecipeFile.Parse(v2NoO3).ProcessType);
        Assert.Equal(ProcessMode.O3, RecipeFile.Parse(v2O3).ProcessType);
        var round = RecipeFile.Parse(RecipeFile.ToJson(RecipeFile.Parse(v2O3)));
        Assert.Equal(ProcessMode.O3, round.ProcessType);
        Assert.Equal(DataFormat.Recipe, round.SchemaVersion);
        Assert.Contains("\"processType\": \"O3\"", RecipeFile.ToJson(round));
    }

    [Fact]
    public void Switch_OnlyEngineerOfflineIdle()
    {
        var s = new MachineSnapshot();
        Assert.Empty(ProcessModes.SwitchProblems(UserRole.Engineer, ControlMode.Offline, false, s, ProcessMode.Peald, ProcessMode.O3));
        Assert.NotEmpty(ProcessModes.SwitchProblems(UserRole.Operator, ControlMode.Offline, false, s, ProcessMode.Peald, ProcessMode.O3));
        Assert.NotEmpty(ProcessModes.SwitchProblems(UserRole.Admin, ControlMode.Online, false, s, ProcessMode.Peald, ProcessMode.O3));
        Assert.NotEmpty(ProcessModes.SwitchProblems(UserRole.Admin, ControlMode.Offline, true, s, ProcessMode.Peald, ProcessMode.O3));
        Assert.NotEmpty(ProcessModes.SwitchProblems(UserRole.Admin, ControlMode.Offline, false, s with { RfOn = true }, ProcessMode.Peald, ProcessMode.O3));
        Assert.False(ControlModes.Allowed(ControlMode.Online, Permission.SwitchProcessMode));
    }

    [Fact]
    public void Switch_FailsClosed_WhenRfControlledButStatusUnknown()
    {
        var s = new MachineSnapshot();
        Assert.Contains(ProcessModes.SwitchProblems(UserRole.Engineer, ControlMode.Offline, false, s, ProcessMode.Peald, ProcessMode.O3, rfControlled: true),
            x => x.Contains("讀不到 RF"));
        Assert.Empty(ProcessModes.SwitchProblems(UserRole.Engineer, ControlMode.Offline, false, s with { RfStatusKnown = true },
            ProcessMode.Peald, ProcessMode.O3, rfControlled: true));
    }

    [Fact]
    public void HelperSequences_WithoutAld_RunInAnyMode()
    {
        foreach (var r in new[] { new ProcessRecipe { Name = "抽真空" }, new ProcessRecipe { Name = "回填", PumpDown = false, VentAfter = true } })
        {
            Assert.Empty(ProcessModes.RunProblems(State(ProcessMode.O3), r, Snap(ProcessKit.O3), Hw));
            Assert.Empty(ProcessModes.RunProblems(State(null), r, Snap(ProcessKit.None), Hw));
        }
    }

    [Fact]
    public void RfOn_DeniedOutsidePealdMode()
    {
        var s = new MachineSnapshot
        {
            SlotOnline = [true, true, true, true, true], ChamberLidClosed = true, LidCoverClosed = true,
            Rf1PowerCableOk = true, Rf1MatchCableOk = true, LoadlockFresh = true, SlitValve = LoadlockSv.Closed,
        };
        Assert.True(Interlocks.Check(MachineAction.RfOn, s, new InterlockSettings { ProcessMode = ProcessMode.Peald }).Allowed);
        Assert.False(Interlocks.Check(MachineAction.RfOn, s, new InterlockSettings { ProcessMode = ProcessMode.O3 }).Allowed);
        Assert.False(Interlocks.Check(MachineAction.RfOn, s, new InterlockSettings { ProcessMode = null }).Allowed);
    }

    [Fact]
    public void Store_FirstBootUsesDefault_ThenPersists()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "data", "process-mode.json");
            var st = ProcessModeStore.Load(path, ProcessMode.Peald);
            Assert.Equal(ProcessMode.Peald, st.State.Mode);
            ProcessModeState? seen = null;
            st.Changed += x => seen = x;
            st.Set(ProcessMode.O3, "eng");
            Assert.Equal(ProcessMode.O3, seen?.Mode);
            var again = ProcessModeStore.Load(path, ProcessMode.Peald);
            Assert.Equal(ProcessMode.O3, again.State.Mode);
            Assert.Equal("eng", again.State.ChangedBy);
            Assert.Contains("\"mode\": \"O3\"", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "schemaVersion": 99, "mode": "O3" }""")]
    [InlineData("""{ "schemaVersion": 1, "mode": "Plasma" }""")]
    public void Store_BadFile_ModeUnknown_NotGuessed(string content)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "process-mode.json");
            File.WriteAllText(path, content);
            var st = ProcessModeStore.Load(path, ProcessMode.Peald);
            Assert.Null(st.State.Mode);
            Assert.NotEmpty(st.State.Note);
            Assert.Equal(content, File.ReadAllText(path));   // 不覆蓋
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task Sequencer_FailsBeforeAnyAction_WhenModeMismatch()
    {
        var m = FakeMachine.Hot();
        m.ModeCheck = _ => ["配方是 O3 製程，機台目前是 PEALD 模式"];
        var seq = new ProcessSequencer(m, TimeSpan.FromMilliseconds(1));
        var st = await seq.RunAsync(new ProcessRecipe { Name = "x", PumpDown = false });
        Assert.Equal(SequencerState.Failed, st);
        Assert.Null(m.Downloaded);
    }
}
