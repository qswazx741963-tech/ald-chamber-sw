using System.Text.RegularExpressions;

namespace Ald.Core;

/// <summary>一組溫度組合：16 組加熱的目標溫度（null = 關）。</summary>
public sealed record HeaterProfile(string Name, double?[] SpDegC)
{
    public int Used => SpDegC.Count(v => v is > 0);
}

/// <summary>
/// 一鍵升溫的溫度組合（規格書 4.4）：工程師把目前 16 組設定存成一組名稱；一鍵升溫從這裡選，預設是常駐設定。
/// 檔案 data/heater-profiles.json。
/// </summary>
public sealed class HeaterProfileStore
{
    private sealed record FileData(List<HeaterProfile> Profiles, int SchemaVersion = DataFormat.HeaterProfiles);
    private readonly string _path;
    private List<HeaterProfile> _list = new();
    public string Note { get; private set; } = "";

    public HeaterProfileStore(string path)
    {
        _path = path;
        try { _list = JsonFile.Read<FileData>(path, DataFormat.HeaterProfiles, "溫度組合檔")?.Profiles ?? new(); }
        catch (FormatException e) { Note = e.Message; }
    }

    public IReadOnlyList<HeaterProfile> List => _list;

    public void Save(HeaterProfile p)
    {
        var name = p.Name.Trim();
        if (name.Length is < 1 or > 40) throw new ArgumentException("名稱 1–40 字");
        if (p.SpDegC.Length != HeaterPreset.Channels) throw new ArgumentException("需 16 組");
        if (p.Used == 0) throw new ArgumentException("沒有任何一組有設定溫度");
        var list = _list.Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(p with { Name = name });
        JsonFile.Write(_path, new FileData(list.OrderBy(x => x.Name).ToList()));
        _list = list.OrderBy(x => x.Name).ToList();
    }

    public void Delete(string name)
    {
        var list = _list.Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (list.Count == _list.Count) throw new ArgumentException($"沒有溫度組合 {name}");
        JsonFile.Write(_path, new FileData(list));
        _list = list;
    }
}

/// <summary>
/// 一鍵升溫 / 一鍵降溫（規格書 4.4）：
/// 升溫分兩批：第 1 批腔體、閥組、管路；全部到溫後才開第 2 批前驅物鋼瓶（避免前驅物在較冷的管路凝結）。
/// 降溫反過來：先關鋼瓶，等鋼瓶降到原設定以下 CoolDownMarginC 才關管路與腔體。
/// 中途停止：已設定的溫度維持在當下，不會自動關。管路沒到溫時鋼瓶不升溫（停在失敗，設定維持）。
/// </summary>
public sealed class HeatStageJob
{
    private readonly IMachine _m;
    private readonly HeatersConfig _cfg;
    private readonly TimeSpan _poll;
    private CancellationTokenSource? _cts;

    public SequencerState State { get; private set; } = SequencerState.Idle;
    public string Step { get; private set; } = "";
    /// <summary>這次有用到的組數與已到溫組數（PM 狀態列顯示「7 / 11 到溫」）。</summary>
    public int Total { get; private set; }
    public int AtTemp { get; private set; }
    public bool Up { get; private set; }
    public event Action<SequencerProgress>? Progress;
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;

    public HeatStageJob(IMachine m, HeatersConfig cfg, TimeSpan? poll = null)
    {
        _m = m;
        _cfg = cfg;
        _poll = poll ?? TimeSpan.FromSeconds(1);
    }

    public void Abort() => _cts?.Cancel();

    private static readonly Regex SourceName = new(@"^(PRECURSOR\d+|BUBBLER\d*|BOTTLE.*|鋼瓶.*)$", RegexOptions.IgnoreCase);
    private static readonly Regex BodyName = new(@"^(CHAMBER|CHUCK|LID|WALL|SPARE)", RegexOptions.IgnoreCase);

    /// <summary>前驅物鋼瓶（第 2 批）。</summary>
    public static bool IsSource(HeaterChannelConfig c) => c.Source ?? SourceName.IsMatch(c.Name.Trim());
    /// <summary>閥組 / 管路（要比鋼瓶熱）：不是鋼瓶、也不是腔體 / Chuck / 備用。</summary>
    public static bool IsLine(HeaterChannelConfig c) => !IsSource(c) && !BodyName.IsMatch(c.Name.Trim());

    /// <summary>升溫前檢查。</summary>
    public static List<string> HeatUpProblems(double?[] target, MachineSnapshot s, HeatersConfig cfg, bool busy)
    {
        var e = new List<string>();
        var ch = cfg.Channels;
        if (busy) e.Add("有流程正在執行");
        if (!s.Connected || s.SlotOnline.Length <= 2 || !s.SlotOnline[2]) e.Add("加熱板離線");
        if (s.SafeState) e.Add("系統在安全狀態，請先 Reset");
        for (int i = 0; i < ch.Count && i < target.Length; i++)
        {
            if (target[i] is not > 0 || target[i] is not { } t) continue;
            if (t > ch[i].LimitDegC) e.Add($"#{i + 1} {ch[i].Name} 目標 {t:0} °C 超過上限 {ch[i].LimitDegC:0} °C");
            if (s.TempC.Length > i && double.IsNaN(s.TempC[i])) e.Add($"#{i + 1} {ch[i].Name} 熱電偶斷線");
        }
        double bottle = Enumerable.Range(0, ch.Count).Where(i => IsSource(ch[i]) && target.ElementAtOrDefault(i) is > 0).Select(i => target[i]!.Value).DefaultIfEmpty(0).Max();
        if (bottle > 0)
            foreach (var i in Enumerable.Range(0, ch.Count).Where(i => IsLine(ch[i]) && target.ElementAtOrDefault(i) is > 0 && target[i]!.Value < bottle))
                e.Add($"#{i + 1} {ch[i].Name} 目標 {target[i]:0} °C 低於鋼瓶 {bottle:0} °C，前驅物會在管路凝結");
        return e;
    }

    public async Task<SequencerState> HeatUpAsync(double?[] target, double rampDegCPerMin, CancellationToken ct = default)
    {
        Up = true;
        var ch = _cfg.Channels;
        var stage1 = Enumerable.Range(0, ch.Count).Where(i => !IsSource(ch[i])).ToArray();
        var stage2 = Enumerable.Range(0, ch.Count).Where(i => IsSource(ch[i])).ToArray();
        var used = Enumerable.Range(0, ch.Count).Where(i => target.ElementAtOrDefault(i) is > 0).ToArray();
        Total = used.Length;
        return await RunAsync(async token =>
        {
            Report(SequencerState.Running, "第 1 批：腔體、閥組、管路", "");
            foreach (var i in stage1) Apply(i, target.ElementAtOrDefault(i), rampDegCPerMin);
            var s1 = stage1.Where(i => target.ElementAtOrDefault(i) is > 0).ToArray();
            if (!await WaitAtTempAsync(s1, target, "第 1 批", token))
                throw new HeatException("第 1 批（腔體 / 閥組 / 管路）沒有全部到溫，鋼瓶先不升溫（已設定的溫度維持）");
            var s2 = stage2.Where(i => target.ElementAtOrDefault(i) is > 0).ToArray();
            Report(SequencerState.Running, "第 2 批：前驅物鋼瓶", s2.Length == 0 ? "這組沒有鋼瓶要加熱" : "");
            foreach (var i in stage2) Apply(i, target.ElementAtOrDefault(i), rampDegCPerMin);
            if (!await WaitAtTempAsync(s2, target, "第 2 批", token))
                throw new HeatException("鋼瓶沒有全部到溫（已設定的溫度維持）");
        }, ct);
    }

    /// <param name="currentSp">目前加熱板設定（null = 關）</param>
    public async Task<SequencerState> CoolDownAsync(Func<int, double?> currentSp, CancellationToken ct = default)
    {
        Up = false;
        var ch = _cfg.Channels;
        var src = Enumerable.Range(0, ch.Count).Where(i => IsSource(ch[i]) && currentSp(i) is > 0).Select(i => (i, sp: currentSp(i)!.Value)).ToArray();
        var rest = Enumerable.Range(0, ch.Count).Where(i => !IsSource(ch[i]) && currentSp(i) is > 0).ToArray();
        Total = src.Length + rest.Length;
        return await RunAsync(async token =>
        {
            Report(SequencerState.Running, "關鋼瓶", "");
            foreach (var (i, _) in src) _m.SetHeater(i, 0, false);
            var deadline = Now().AddMinutes(_cfg.HeatUpTimeoutMin);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var s = _m.Snapshot;
                var hot = src.Where(x => !(s.TempC.ElementAtOrDefault(x.i) <= x.sp - _cfg.CoolDownMarginC)).ToArray();
                AtTemp = src.Length - hot.Length;
                if (hot.Length == 0) break;
                SetStep($"等鋼瓶降溫 {AtTemp}/{src.Length}");
                if (Now() > deadline)
                    throw new HeatException("鋼瓶降溫逾時，管路與腔體先維持加熱（避免凝結）：" +
                        string.Join("、", hot.Select(x => $"#{x.i + 1} {s.TempC.ElementAtOrDefault(x.i):0.0} °C")));
                await Task.Delay(_poll, token);
            }
            Report(SequencerState.Running, "關管路與腔體", "");
            foreach (var i in rest) _m.SetHeater(i, 0, false);
            AtTemp = Total;
        }, ct);
    }

    private void Apply(int i, double? sp, double ramp)
    {
        if (sp is > 0) _m.SetHeater(i, sp.Value, true, ramp);
        else _m.SetHeater(i, 0, false);
    }

    /// <returns>全部到溫 = true；逾時 = false（逾時的組各發一次警告）</returns>
    private async Task<bool> WaitAtTempAsync(int[] idx, double?[] target, string stage, CancellationToken ct)
    {
        var deadline = Now().AddMinutes(_cfg.HeatUpTimeoutMin);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var s = _m.Snapshot;
            bool Ok(int i) => Math.Abs(s.TempC.ElementAtOrDefault(i) - target[i]!.Value) <= _cfg.AtTempToleranceC;
            var all = Enumerable.Range(0, target.Length).Where(i => target[i] is > 0).ToArray();
            AtTemp = all.Count(Ok);
            var left = idx.Where(i => !Ok(i)).ToArray();
            if (left.Length == 0) return true;
            SetStep($"{stage}升溫中 {AtTemp}/{Total} 到溫");
            if (Now() > deadline)
            {
                Report(SequencerState.Running, Step, "逾時沒到溫：" + string.Join("、", left.Select(i =>
                    $"#{i + 1} {_cfg.Channels[i].Name} {s.TempC.ElementAtOrDefault(i):0.0}/{target[i]:0} °C")));
                return false;
            }
            await Task.Delay(_poll, ct);
        }
    }

    private async Task<SequencerState> RunAsync(Func<CancellationToken, Task> body, CancellationToken ct)
    {
        if (State == SequencerState.Running) throw new InvalidOperationException("執行中");
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            State = SequencerState.Running;
            await body(_cts.Token);
            Report(SequencerState.Done, "完成", Up ? "全部到溫" : "已全部關閉");
        }
        catch (OperationCanceledException) { Report(SequencerState.Aborted, Step, "已停止，已設定的溫度維持在當下"); }
        catch (HeatException e) { Report(SequencerState.Failed, Step, e.Message); }
        catch (Exception e) { Report(SequencerState.Failed, Step, $"命令失敗：{e.Message}（已設定的溫度維持）"); }
        return State;
    }

    private void SetStep(string step)
    {
        if (step == Step) return;
        Step = step;
    }

    private void Report(SequencerState st, string step, string msg)
    {
        State = st;
        Step = step;
        Progress?.Invoke(new SequencerProgress(st, step, msg, DateTime.Now));
    }

    private sealed class HeatException(string m) : Exception(m);
}
