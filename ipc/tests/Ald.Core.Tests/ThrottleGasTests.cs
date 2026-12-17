using Ald.Comm;
using Ald.Comm.Generated;
using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>控壓閥（Nor-Cal TBV + IQ+）與氣體偵測器（Midas-M），2026-12-17。</summary>
public class ThrottleGasTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void Snapshot_DecodesThrottleAndGasRelays()
    {
        var main = new ushort[MainBoard.Input.Size];
        main[MainBoard.Input.SysState] = (ushort)SystemState.Safe;
        main[MainBoard.Input.TvStatus] = (ushort)(MainBoard.Input.TvStatusBits.Enabled | MainBoard.Input.TvStatusBits.Online | MainBoard.Input.TvStatusBits.ForcedOpen);
        main[MainBoard.Input.TvModeOut] = (ushort)ThrottleMode.Open;
        main[MainBoard.Input.TvPressure] = 1250;    // 1.25 Torr
        main[MainBoard.Input.TvPosition] = 455;     // 45.5 %
        main[MainBoard.Input.GasDi] = (ushort)(MainBoard.Input.GasDiBits.U1Al1 | MainBoard.Input.GasDiBits.U2Al2 | MainBoard.Input.GasDiBits.Trip);
        var s = SnapshotBuilder.Build(true, i => i == 0 ? main : null, Repo.Config);
        Assert.True(s.TvEnabled && s.TvOnline && s.TvForcedOpen && !s.TvForcedClose);
        Assert.Equal(1.25, s.TvPressureTorr, 6);
        Assert.Equal(45.5, s.TvPositionPct, 6);
        Assert.Equal(new GasRelayState(true, false, false), s.GasRelays[0]);
        Assert.Equal(new GasRelayState(false, true, false), s.GasRelays[1]);
        Assert.False(s.GasRelays[2].Any);
        Assert.True(s.GasTrip && s.AnyGasRelay);

        // 離線 / 沒回覆 = NaN
        main[MainBoard.Input.TvStatus] = (ushort)MainBoard.Input.TvStatusBits.Enabled;
        s = SnapshotBuilder.Build(true, i => i == 0 ? main : null, Repo.Config);
        Assert.True(double.IsNaN(s.TvPressureTorr) && double.IsNaN(s.TvPositionPct));
    }

    [Fact]
    public void Alarms_GasLevels_AndThrottleLink()
    {
        var cfg = Repo.Config with
        {
            ThrottleValve = new ThrottleValveConfig { Enabled = true },
            GasDetectors = [new GasDetectorConfig { Location = "氣體箱", Gases = ["H2", "NH3", "O2", "O3"] }, new GasDetectorConfig { Location = "ALD 閥塊" }],
        };
        var am = new AlarmManager(cfg);
        var s = new MachineSnapshot
        {
            Connected = true, SlotOnline = [true, true, true, true, true], EmoOk = true, SafeLineOk = true, CdaOk = true, LoadlockFresh = true,
            ChamberLidClosed = true, ChamberGaugeStatus = GaugeStatus.Ok, TempC = Enumerable.Repeat(25.0, 16).ToArray(),
            TvEnabled = true, TvOnline = false,
            GasRelays = [new(true, false, false), new(false, true, true), new(true, true, true)],   // 第 3 台沒設定 → 不看
            GasReadings = [new GasDetectorReading(1, true, [new("NH3", 30, "ppm", true, false, false), new("H2", 0, "ppm", false, false, false)])],
        };
        Assert.DoesNotContain(am.Evaluate(s), x => x.Code == "TV_LINK");   // 剛斷線先等 3 s
        var a = am.Evaluate(s with { Time = s.Time + AlarmManager.TvLinkDelay }).ToDictionary(x => x.Code);
        Assert.Equal(AlarmLevel.Warning, a["GAS1_AL1"].Level);
        Assert.Contains("NH3 30 ppm", a["GAS1_AL1"].Message);
        Assert.Contains("氣體箱", a["GAS1_AL1"].Message);
        Assert.Equal(AlarmLevel.Alarm, a["GAS2_AL2"].Level);
        Assert.Equal(AlarmLevel.Alarm, a["GAS2_FAULT"].Level);
        Assert.False(a.ContainsKey("GAS3_AL2"));
        Assert.Equal(AlarmLevel.Alarm, a["TV_LINK"].Level);
    }

    [Fact]
    public void MidasParse_ReadsFloatAndAlarmBits()
    {
        var r = new ushort[85];
        void F(int i, float v, bool lowFirst)
        {
            uint b = BitConverter.SingleToUInt32Bits(v);
            r[i] = (ushort)(lowFirst ? b & 0xFFFF : b >> 16);
            r[i + 1] = (ushort)(lowFirst ? b >> 16 : b & 0xFFFF);
        }
        var cfg = new GasDetectorConfig { Gases = ["H2", "NH3", "O2", ""] };
        F(6, 12.5f, true);           // 通道 1 H2 12.5 ppm
        F(8, 30f, true);             // 通道 2 NH3 30 ppm
        F(10, 20.9f, true);          // 通道 3 O2 20.9 %vol
        r[37 + 5] = 5;               // 通道 1 單位 ppm
        r[49 + 5] = 5; r[49 + 6] = 3;  // 通道 2 AL1 + AL2
        r[61 + 5] = 3;               // 通道 3 %vol
        r[3] = 1 << 2;               // 通道 3 故障
        r[4] = 14;                   // 最重要故障 F41
        var g = MidasReader.Parse(r, cfg, 1);
        Assert.True(g.Online);
        Assert.Equal(3, g.Channels.Count);   // 第 4 通道沒裝
        Assert.Equal(12.5, g.Channels[0].Value, 3);
        Assert.Equal("ppm", g.Channels[0].Unit);
        Assert.True(g.Channels[1].Al1 && g.Channels[1].Al2);
        Assert.Equal(20.9, g.Channels[2].Value, 3);
        Assert.Equal("%vol", g.Channels[2].Unit);
        Assert.True(g.Channels[2].Fault);
        Assert.Equal(14, g.TopFault);
        // 字組順序設反 → 讀值不同（提醒實機要確認）
        Assert.NotEqual(12.5, MidasReader.Parse(r, cfg with { FloatLowWordFirst = false }, 1).Channels[0].Value, 3);
        Assert.False(MidasReader.Parse(new ushort[10], cfg, 1).Online);
    }

    [Fact]
    public void Recipe_ThrottleField_RoundTripsAndValidates()
    {
        var r = new ProcessRecipe
        {
            Name = "tv", ProcessType = ProcessMode.Peald,
            Steps =
            {
                new ProcessStep { Name = "控壓", Pumping = PumpMode.Process, TimeS = 1, Throttle = new(ThrottleMode.Pressure, 0.5) }.Normalized(),
                new ProcessStep { Name = "沿用", TimeS = 1 }.Normalized(),
            },
        };
        Assert.Empty(r.Validate());
        var back = RecipeFile.Parse(RecipeFile.ToJson(r));
        Assert.Equal(DataFormat.Recipe, back.SchemaVersion);
        Assert.Equal(new ThrottleSetting(ThrottleMode.Pressure, 0.5), back.Steps[0].Throttle);
        Assert.Null(back.Steps[1].Throttle);
        Assert.Contains("控壓閥控壓 0.5 Torr", RecipeText.StepSummary(back.Steps[0]));

        Assert.NotEmpty(new ProcessStep { TimeS = 1, Throttle = new(ThrottleMode.Pressure, 0) }.Normalized().Validate());
        Assert.NotEmpty(new ProcessStep { TimeS = 1, Throttle = new(ThrottleMode.Pressure, 20) }.Normalized().Validate());
        Assert.NotEmpty(new ProcessStep { TimeS = 1, Throttle = new(ThrottleMode.Position, 120) }.Normalized().Validate());
        Assert.NotEmpty((ProcessStep.NewVent() with { Throttle = new(ThrottleMode.Pressure, 1) }).Validate());
        // 有控壓閥設定的步驟不能放進製程板區段
        Assert.False(new ProcessStep { TimeS = 0.1, Throttle = ThrottleSetting.FullOpen }.IsFastCapable);
    }

    [Fact]
    public void Recipe_Version5File_LoadsWithoutThrottle()
    {
        var json = RecipeFile.ToJson(new ProcessRecipe { Name = "old", ProcessType = ProcessMode.Peald, Steps = { new ProcessStep { TimeS = 1 }.Normalized() } })
            .Replace($"\"schemaVersion\": {DataFormat.Recipe}", "\"schemaVersion\": 5");
        Assert.Contains("\"schemaVersion\": 5", json);
        var r = RecipeFile.Parse(json);
        Assert.Null(r.Steps[0].Throttle);
    }

    [Fact]
    public async Task Sequencer_AppliesThrottle_PerStep_AndOpensAtEnd()
    {
        var m = FakeMachine.Hot();
        m.TvEnabled = true;
        var r = new ProcessRecipe
        {
            Name = "tv", ProcessType = ProcessMode.Peald,
            Steps =
            {
                ProcessStep.NewPumpDown(),
                new ProcessStep { Name = "控壓 1 Torr", Pumping = PumpMode.Process, TimeS = 0.01, Throttle = new(ThrottleMode.Pressure, 1) }.Normalized(),
                new ProcessStep { Name = "沿用", TimeS = 0.01 }.Normalized(),
                new ProcessStep { Name = "開度 30 %", TimeS = 0.01, Throttle = new(ThrottleMode.Position, 30) }.Normalized(),
            },
        };
        Assert.Equal(SequencerState.Done, await new ProcessSequencer(m, Fast).RunAsync(r));
        Assert.Equal([ThrottleSetting.FullOpen, new(ThrottleMode.Pressure, 1), new(ThrottleMode.Position, 30), ThrottleSetting.FullOpen], m.Throttles);

        // 機台沒裝控壓閥 → 配方的設定忽略
        var m2 = FakeMachine.Hot();
        Assert.Equal(SequencerState.Done, await new ProcessSequencer(m2, Fast).RunAsync(r));
        Assert.Empty(m2.Throttles);
    }

    [Fact]
    public void Config_RepoFile_HasThrottleAndGasSections()
    {
        var c = Repo.Config;
        Assert.Equal(10, c.ThrottleValve.GaugeFullScaleTorr);
        Assert.True(c.GasDetectors.Count <= 3);
        Assert.NotEmpty((Repo.Config with { GasDetectors = Enumerable.Range(0, 4).Select(_ => new GasDetectorConfig()).ToList() }).Validate());
    }
}
