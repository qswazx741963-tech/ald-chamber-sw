using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ald.Comm;
using Ald.Core;
using Xunit;
using Xunit.Abstractions;

namespace Ald.Core.Tests;

/// <summary>
/// 端到端：ALD 標準範本（PEALD / O3）放到虛擬機台（ald-ecat --sim）實際跑完。
/// RF / O3 硬體還沒接，範本本身會被正確拒跑；拿掉 RF / O3 後，其餘實際流程（Turbo 抽底壓 → 確認溫度 →
/// 切 Dry pump 製程抽氣 → ALD 區段 → 關氣抽乾淨 → N2 清管重複區段 → Turbo 抽底壓清腔）要能跑完、沒有 Alarm。
/// 為了測試時間，重複次數縮到 3、時間步驟縮到 1 s、溫度穩定 1 s。ald-ecat 沒編時略過。
/// </summary>
public sealed class TemplateRunTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly Process? _ecat;
    private readonly int _port;

    public TemplateRunTests(ITestOutputHelper output)
    {
        _out = output;
        var exe = Path.Combine(Repo.Root, "ipc", "ecat-master", "ald-ecat");
        if (!File.Exists(exe)) return;
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _ecat = Process.Start(new ProcessStartInfo(exe, $"--sim --speed 20 --port {_port}")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        Thread.Sleep(300);
    }

    public void Dispose()
    {
        if (_ecat is { HasExited: false }) _ecat.Kill();
        _ecat?.Dispose();
    }

    private static async Task<bool> Until(Func<bool> cond, double seconds)
    {
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end) { if (cond()) return true; await Task.Delay(50); }
        return cond();
    }

    private async Task<MachineService> Ready()
    {
        var m = new MachineService(Repo.Config with
        {
            MainBoard = new MainBoardConfig { Host = "127.0.0.1", Port = _port, PollMs = 50 },
            WatchdogMs = 10000,
        });
        m.Start();
        Assert.True(await Until(() => m.Snapshot.AllOnline && m.Snapshot.LoadlockFresh, 10), "連線");
        await m.ResetAsync();
        Assert.True(await Until(() => !m.Snapshot.SafeState && m.Snapshot.SlotStatus.Skip(1).All(st => (st & 4) == 0), 5), "Reset");
        return m;
    }

    private static ProcessRecipe Template(string file) =>
        RecipeFile.Load(Path.Combine(Repo.Root, "recipes", "templates", file));

    [Theory]
    [InlineData("ALD_標準範本_PEALD.json", "RF")]
    [InlineData("ALD_標準範本_O3.json", "O3")]
    public async Task Template_AsShipped_IsRefusedUntilHardwareConnected(string file, string why)
    {
        if (_ecat is null) { _out.WriteLine("略過：ald-ecat 沒有編譯"); return; }
        using var m = await Ready();
        var seq = new ProcessSequencer(m, TimeSpan.FromMilliseconds(50));
        string msg = "";
        seq.Progress += p => msg = p.Message;
        Assert.Equal(SequencerState.Failed, await seq.RunAsync(Template(file)));
        Assert.Contains(why, msg);
        Assert.False(m.Snapshot.AldRunning);   // 沒有開始 ALD
    }

    [Theory]
    [InlineData("ALD_標準範本_PEALD.json")]
    [InlineData("ALD_標準範本_O3.json")]
    public async Task Template_WithoutRfO3_RunsToEnd(string file)
    {
        if (_ecat is null) { _out.WriteLine("略過：ald-ecat 沒有編譯"); return; }
        using var m = await Ready();
        var r = Template(file);
        r = r with
        {
            ProcessType = ProcessMode.Peald,
            Loops = r.Loops.Select(l => l with { Count = Math.Min(l.Count, 3) }).ToList(),
            Steps = r.Steps.Select(s => s with
            {
                Rf1W = 0, Rf2W = 0, O3Pct = null,
                TimeS = s.End == StepEnd.Time && s.TimeS > 1 ? 1 : s.TimeS,
                Heat = s.Heat is null ? null : s.Heat with { SettleS = 1 },
            }).ToList(),
        };
        foreach (var s in r.Steps)
            if (s.Heat is { } h)
                for (int ch = 0; ch < h.HeaterSpDegC.Length; ch++)
                    if (h.HeaterSpDegC[ch] > 0) m.SetHeater(ch, h.HeaterSpDegC[ch], true);

        var seq = new ProcessSequencer(m, TimeSpan.FromMilliseconds(50));
        var steps = new List<string>();
        seq.Progress += p => { if (!p.Step.Contains("cycle")) { steps.Add(p.Step); _out.WriteLine($"{p.Time:HH:mm:ss.fff} {p.State} {p.Step} {p.Message}"); } };
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        Assert.Equal(SequencerState.Done, await seq.RunAsync(r, cts.Token));
        Assert.Contains(steps, s => s.Contains("切 Dry pump 製程抽氣"));
        Assert.Contains(steps, s => s.Contains("N2 清管（3/3）"));
        Assert.Contains(steps, s => s.Contains("抽底壓清腔"));
        Assert.Equal(3, m.Snapshot.AldCycle);
        Assert.DoesNotContain(m.Alarms.Active, a => a.Info.Level == AlarmLevel.Alarm);
    }
}
