using Ald.Core;
using Xunit;

namespace Ald.Core.Tests;

public class CanisterTests
{
    private static (CanisterStore Store, CanisterConfig Cfg, string Dir) Setup(bool installed = true, bool pyro = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), "can-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cfg = new CanisterConfig
        {
            Path = Path.Combine(dir, "canisters.json"), ChangePath = Path.Combine(dir, "change.json"),
            PrePurgeCycles = 2, PostPurgeCycles = 1, PumpHoldS = 0, FillTorr = 20, PumpTorr = 0.1,
            CoolBelowDegC = 40, LeakMeasureS = 0.3, LeakLimitMtorrPerMin = 1, StepTimeoutS = 2,
        };
        var store = new CanisterStore(cfg.Path);
        store.SetPort(store.Port(1) with { Installed = installed, Chemical = "TMA", Pyrophoric = pyro, Serial = "OLD-1", AldValve = 6, Heater = 1, CarrierMfc = 7 });
        return (store, cfg, dir);
    }

    private static void CheckAll(CanisterChangeJob j, string user)
    {
        for (int i = 0; i < j.Current.Checks.Length; i++) j.Check(i, true, user);
    }

    [Fact]
    public void Steps_InstallSkipsRemoval_SinglePortSkipsPositive()
    {
        var p = new CanisterPort { No = 1, AldValve = 1, HasBypass = false };
        var replace = CanisterProcedure.Steps(p, install: false).Select(s => s.Id).ToList();
        Assert.Contains("prepurge", replace);
        Assert.DoesNotContain("positive", replace);
        var inst = CanisterProcedure.Steps(p with { HasBypass = true, CarrierMfc = 7 }, install: true).Select(s => s.Id).ToList();
        Assert.DoesNotContain("remove", inst);
        Assert.Equal("prep", inst[0]);
        Assert.Equal("finish", inst[^1]);
    }

    [Fact]
    public async Task FullReplace_WithReview_RecordsAndResetsUsage()
    {
        var (store, cfg, _) = Setup();
        var m = new FakeMachine();
        m.SetHeater(0, 120, true);
        var j = CanisterChangeJob.Start(m, cfg, store, 1, "eng01", v => v == 6 ? 5000 : 0, TimeSpan.FromMilliseconds(5));
        int guard = 0;
        while (!j.Finished && guard++ < 50)
        {
            var st = j.Current;
            if (st.Kind == CanStepKind.Auto)
            {
                // 充 N2 用漏氣模擬壓力上升；驗漏時不漏
                m.LeakTorrPerS = st.Id == "leak" ? 0 : 2000;
                await j.RunAutoAsync();
                Assert.True(j.State == SequencerState.Done, $"{st.Id}: {j.Error}");
            }
            else
            {
                Assert.NotEmpty(j.AdvanceProblems());
                CheckAll(j, "eng01");
                if (st.Input) j.SetNewInfo("NEW-2", "L77", 512);
                if (j.NeedsReview)
                {
                    Assert.Contains("需要第二人覆核", j.AdvanceProblems());
                    Assert.NotNull(j.Review("ENG01"));          // 同一人不行
                    Assert.Null(j.Review("eng03"));
                }
            }
            Assert.Empty(j.AdvanceProblems());
            j.Advance();
        }
        Assert.True(j.Finished);
        var p = store.Port(1);
        Assert.Equal("NEW-2", p.Serial);
        Assert.Equal(5000, p.OpensBaseline);
        var rec = store.History[0];
        Assert.Equal("完成", rec.Result);
        Assert.Equal("OLD-1", rec.OldSerial);
        Assert.Contains("eng03", rec.Reviewer);
        Assert.Contains("ROR", rec.Leak);
        Assert.False(File.Exists(cfg.ChangePath));
        Assert.True(m.HeaterOn[0]);                       // 回溫：照原設定
        Assert.Equal(120, m.HeaterSp[0]);
    }

    [Fact]
    public async Task LeakFail_StaysOnStep_BackToInstall()
    {
        var (store, cfg, _) = Setup(installed: false, pyro: false);
        var m = new FakeMachine();
        var j = CanisterChangeJob.Start(m, cfg, store, 1, "eng01", _ => 0, TimeSpan.FromMilliseconds(5));
        while (j.Current.Id != "leak")
        {
            if (j.Current.Kind == CanStepKind.Auto) await j.RunAutoAsync();
            else { CheckAll(j, "eng01"); if (j.Current.Input) j.SetNewInfo("S", "", 0); }
            j.Advance();
        }
        m.LeakTorrPerS = 1;   // 60000 mTorr/min
        await j.RunAutoAsync();
        Assert.Equal(SequencerState.Failed, j.State);
        Assert.Contains("驗漏不合格", j.Error);
        j.BackToInstall();
        Assert.Equal("install", j.Current.Id);
        Assert.False(j.IsChecked(0));
    }

    [Fact]
    public void Resume_AfterRestart_SameStep_AndAbortWritesRecord()
    {
        var (store, cfg, _) = Setup();
        var m = new FakeMachine();
        var j = CanisterChangeJob.Start(m, cfg, store, 1, "eng01", _ => 0);
        j.Advance();                                   // prep 自動還沒跑：不能前進
        Assert.Equal("prep", j.Current.Id);
        var r = CanisterChangeJob.Resume(m, cfg, store, _ => 0)!;
        Assert.Equal("prep", r.Current.Id);
        r.Abort("eng01", "測試");
        Assert.StartsWith("中止", store.History[0].Result);
        Assert.Null(CanisterChangeJob.Resume(m, cfg, store, _ => 0));
    }
}
