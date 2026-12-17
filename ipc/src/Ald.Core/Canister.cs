namespace Ald.Core;

// =====================================================================================================
// 換鋼瓶（前驅物）程序（2026-12-17 使用者要求，保養頁）
// - 6 口鋼瓶，每口設定前驅物、ALD 閥、加熱組、載氣 MFC、有沒有旁通閥、自燃性。
// - 鋼瓶閥是手動閥：關瓶 / 開瓶 / 開關旁通閥都是人工勾選步驟；機台能做的（降溫、清管、驗漏、回溫）自動跑。
// - 清管用現有硬體：該口 ALD 閥 → Chamber → Chamber 粗抽 → Dry pump 抽；載氣 MFC 經旁通閥充 N2（看 Chamber 壓力）。
// - 每一勾記帳號與時間；自燃性（或設定要覆核）的口要第二人覆核（另一個工程師帳號）。
// - 進行中狀態存檔（data/canister-change.json），斷電 / 重開後從同一步繼續；自動步驟從頭重跑那一步。
// =====================================================================================================

/// <summary>一口鋼瓶。</summary>
public sealed record CanisterPort
{
    public int No { get; init; }
    public bool Installed { get; init; }
    /// <summary>前驅物名稱，例如 TMA。</summary>
    public string Chemical { get; init; } = "";
    public string Use { get; init; } = "";
    /// <summary>自燃性 / 高毒性：拆裝要第二人覆核。</summary>
    public bool Pyrophoric { get; init; }
    /// <summary>不是自燃性也要覆核。</summary>
    public bool ForceReview { get; init; }
    /// <summary>接哪一顆 ALD 閥（1~7）。</summary>
    public int AldValve { get; init; }
    /// <summary>鋼瓶加熱組（1~16，0 = 不加熱）。</summary>
    public int Heater { get; init; }
    /// <summary>載氣 MFC（1~8，0 = 沒有）。</summary>
    public int CarrierMfc { get; init; }
    /// <summary>兩口鋼瓶有旁通閥（可以充 N2 清管）；單口沒有，只能抽真空清管。</summary>
    public bool HasBypass { get; init; } = true;
    public string Serial { get; init; } = "";
    public string Lot { get; init; } = "";
    public double WeightG { get; init; }
    public DateTime? InstalledUtc { get; init; }
    /// <summary>裝上時該 ALD 閥的累計開啟次數（用量 = 現在 − 這個）。</summary>
    public double OpensBaseline { get; init; }
    /// <summary>用量提醒（次，0 = 不提醒）。</summary>
    public double WarnOpens { get; init; }

    public bool NeedsReview => Pyrophoric || ForceReview;
    public string Title => Installed ? $"口 {No}　{Chemical}" : $"口 {No}";

    public IEnumerable<string> Problems()
    {
        if (AldValve is < 1 or > 7) yield return "ALD 閥需在 1~7";
        if (Heater is < 0 or > 16) yield return "加熱組需在 0~16";
        if (CarrierMfc is < 0 or > 8) yield return "載氣 MFC 需在 0~8";
        if (HasBypass && CarrierMfc == 0) yield return "有旁通閥要設定載氣 MFC（充 N2 清管用）";
    }
}

/// <summary>一次更換紀錄。</summary>
public sealed record CanisterChangeRecord
{
    public DateTime StartUtc { get; init; }
    public DateTime? EndUtc { get; init; }
    public int Port { get; init; }
    public string Chemical { get; init; } = "";
    public string OldSerial { get; init; } = "";
    public string NewSerial { get; init; } = "";
    public string Lot { get; init; } = "";
    public double WeightG { get; init; }
    public string Operator { get; init; } = "";
    public string Reviewer { get; init; } = "";
    public string Leak { get; init; } = "";
    public string Result { get; init; } = "";
    /// <summary>每一個勾選：「步驟｜項目｜帳號｜時間」。</summary>
    public List<string> Marks { get; init; } = new();
}

public sealed record CanisterFile
{
    public int SchemaVersion { get; init; } = DataFormat.Canisters;
    public List<CanisterPort> Ports { get; init; } = new();
    public List<CanisterChangeRecord> History { get; init; } = new();
}

/// <summary>鋼瓶設定 + 更換紀錄（data/canisters.json）。</summary>
public sealed class CanisterStore
{
    public const int PortCount = 6;
    private readonly string _path;
    private readonly object _lock = new();
    private CanisterFile _f;
    public string Note { get; private set; } = "";
    public event Action? Changed;

    public CanisterStore(string path)
    {
        _path = path;
        CanisterFile? f = null;
        try { f = JsonFile.Read<CanisterFile>(path, DataFormat.Canisters, "鋼瓶設定檔"); }
        catch (FormatException e) { Note = e.Message; }
        _f = Normalize(f ?? new CanisterFile());
    }

    /// <summary>補滿 6 口（預設 ALD 閥依口號、加熱組 PRECURSOR1~5 + BUBBLER = 1~6、載氣 MFC 7）。</summary>
    private static CanisterFile Normalize(CanisterFile f)
    {
        var ports = new List<CanisterPort>();
        for (int i = 1; i <= PortCount; i++)
            ports.Add(f.Ports.FirstOrDefault(p => p.No == i) ?? new CanisterPort { No = i, AldValve = Math.Min(i, 6), Heater = i, CarrierMfc = 7 });
        return f with { Ports = ports };
    }

    public IReadOnlyList<CanisterPort> Ports { get { lock (_lock) return _f.Ports.ToList(); } }
    public IReadOnlyList<CanisterChangeRecord> History { get { lock (_lock) return _f.History.AsEnumerable().Reverse().ToList(); } }
    public CanisterPort Port(int no) => Ports.First(p => p.No == no);

    public void SetPort(CanisterPort p)
    {
        var e = p.Problems().ToList();
        if (e.Count > 0) throw new ArgumentException(string.Join("；", e));
        lock (_lock)
        {
            _f = _f with { Ports = _f.Ports.Select(x => x.No == p.No ? p : x).ToList() };
            Save();
        }
        Changed?.Invoke();
    }

    public void AddRecord(CanisterChangeRecord r)
    {
        lock (_lock)
        {
            var h = _f.History.ToList();
            h.Add(r);
            if (h.Count > 500) h.RemoveRange(0, h.Count - 500);
            _f = _f with { History = h };
            Save();
        }
        Changed?.Invoke();
    }

    private void Save() => JsonFile.Write(_path, _f);
}

// ----------------------------------------------------------------------------------- 步驟定義

public enum CanStepKind { Auto, Manual }

/// <param name="Checks">人工步驟要勾的項目</param>
/// <param name="Review">要第二人覆核（該口 NeedsReview 才生效）</param>
/// <param name="Input">要輸入新瓶序號 / 批號 / 重量</param>
public sealed record CanStep(string Id, string Phase, string Title, CanStepKind Kind, string[] Checks, bool Review = false, bool Input = false, string Hint = "");

public static class CanisterProcedure
{
    /// <summary>
    /// 換鋼瓶步驟。install = 空的口直接裝新瓶（從裝瓶開始）。
    /// 單口（沒有旁通閥）的鋼瓶：清管只抽真空、不充 N2，也沒有微正壓。
    /// </summary>
    public static List<CanStep> Steps(CanisterPort p, bool install)
    {
        var l = new List<CanStep>
        {
            new("prep", "準備", "檢查條件、PM 設為維修中、關 Turbo GV（Dry pump 抽）", CanStepKind.Auto, []),
            new("ppe", "", "穿戴防護具、確認排氣正常", CanStepKind.Manual,
                ["穿戴防護具（手套、面罩、防護衣）", "確認機台排氣 / 局部排氣正常", "旁邊準備好對應前驅物的緊急處理用品"]),
        };
        if (!install)
        {
            l.Add(new("cool", "降溫", p.Heater > 0 ? "關鋼瓶加熱、等降到設定溫度以下（管路維持加熱）" : "這口沒有加熱，略過", CanStepKind.Auto, []));
            l.Add(new("isolate", "隔離", p.HasBypass ? "關鋼瓶出口 / 入口手動閥，開旁通閥" : "關鋼瓶出口手動閥", CanStepKind.Manual,
                p.HasBypass ? ["關鋼瓶出口手動閥", "關鋼瓶入口手動閥", "開旁通閥"] : ["關鋼瓶出口手動閥"]));
            l.Add(new("prepurge", "拆前清管", p.HasBypass ? "抽真空 ↔ 充 N2 循環" : "抽真空循環（單口鋼瓶不充 N2）", CanStepKind.Auto, []));
            if (p.HasBypass)
                l.Add(new("positive", "", "管路充 N2 到微正壓（拆的時候 N2 往外流）", CanStepKind.Auto, []));
            l.Add(new("remove", "拆舊瓶", "鬆接頭、蓋蓋子、貼標籤", CanStepKind.Manual,
                ["鬆開鋼瓶出口、入口 VCR 接頭", "舊鋼瓶出口、入口、管路端都蓋上蓋子", "舊瓶貼上「已用完 / 日期」標籤，移到暫存區"], Review: true,
                Hint: p.Pyrophoric ? $"⚠ {p.Chemical} 遇空氣會自燃：確認拆前清管已完成才拆。" : ""));
        }
        l.Add(new("newinfo", "裝新瓶", "輸入新瓶序號 / 批號 / 重量", CanStepKind.Manual, ["新瓶外觀、標籤、前驅物名稱確認無誤"], Input: true));
        l.Add(new("install", "", "換新墊片、鎖扭力", CanStepKind.Manual,
            ["出口、入口都換新 VCR 墊片", "接頭鎖到規定扭力", "鋼瓶固定好（加熱套 / 固定架）"], Review: true));
        l.Add(new("leak", "驗漏", "抽真空 + 升壓率測試", CanStepKind.Auto, []));
        l.Add(new("postpurge", "裝後清管", p.HasBypass ? "抽真空 ↔ 充 N2 循環" : "抽真空循環", CanStepKind.Auto, []));
        l.Add(new("open", "開瓶", p.HasBypass ? "關旁通閥，開入口 / 出口手動閥" : "開出口手動閥", CanStepKind.Manual,
            p.HasBypass ? ["關旁通閥", "開鋼瓶入口手動閥", "開鋼瓶出口手動閥"] : ["開鋼瓶出口手動閥"], Review: true));
        l.Add(new("reheat", "回溫", p.Heater > 0 ? "照原設定升溫、等到溫" : "這口沒有加熱，略過", CanStepKind.Auto, []));
        l.Add(new("finish", "完成", "用量歸零、寫保養紀錄", CanStepKind.Manual,
            ["確認以上紀錄正確", "了解：PM 仍在「維修中」，跑過測試配方確認沒問題後到 PM 分頁解除"]));
        return l;
    }
}

// ----------------------------------------------------------------------------------- 進行中狀態

public sealed record CanCheckMark(string Step, int Item, string By, DateTime Utc);

public sealed record CanisterChangeState
{
    public int SchemaVersion { get; init; } = DataFormat.Canisters;
    public int Port { get; init; }
    public bool Install { get; init; }
    public int Index { get; init; }
    public string Operator { get; init; } = "";
    public DateTime StartUtc { get; init; } = DateTime.UtcNow;
    public List<CanCheckMark> Marks { get; init; } = new();
    /// <summary>步驟 Id → 覆核人。</summary>
    public Dictionary<string, string> Reviews { get; init; } = new();
    public string NewSerial { get; init; } = "";
    public string NewLot { get; init; } = "";
    public double NewWeightG { get; init; }
    public double? SavedHeaterSp { get; init; }
    public string Leak { get; init; } = "";
    public List<string> Log { get; init; } = new();
}

/// <summary>
/// 換鋼瓶精靈的流程控制。人機呼叫：自動步驟 RunAutoAsync、人工步驟 Check / Review / SetNewInfo → Advance。
/// 不能跳步；自動步驟失敗停在那一步（可重試或中止）。
/// </summary>
public sealed class CanisterChangeJob
{
    private readonly IMachine _m;
    private readonly CanisterConfig _cfg;
    private readonly CanisterStore _store;
    private readonly string _path;
    private readonly TimeSpan _poll;
    private readonly Func<int, double> _opensOfValve;
    private CancellationTokenSource? _cts;

    public CanisterChangeState St { get; private set; }
    public CanisterPort Port { get; }
    public List<CanStep> Steps { get; }
    public CanStep Current => Steps[Math.Min(St.Index, Steps.Count - 1)];
    public SequencerState State { get; private set; } = SequencerState.Idle;
    public string Detail { get; private set; } = "";
    public string Error { get; private set; } = "";
    /// <summary>自動步驟進度 0~100。</summary>
    public double Percent { get; private set; }
    public bool Finished { get; private set; }
    public event Action<string>? Logged;

    private CanisterChangeJob(IMachine m, CanisterConfig cfg, CanisterStore store, CanisterChangeState st, Func<int, double> opensOfValve, TimeSpan? poll)
    {
        _m = m; _cfg = cfg; _store = store; _path = cfg.ChangePath; _poll = poll ?? TimeSpan.FromMilliseconds(500);
        _opensOfValve = opensOfValve;
        St = st;
        Port = store.Port(st.Port);
        Steps = CanisterProcedure.Steps(Port, st.Install);
    }

    public static CanisterChangeJob Start(IMachine m, CanisterConfig cfg, CanisterStore store, int port, string user, Func<int, double> opensOfValve, TimeSpan? poll = null)
    {
        var p = store.Port(port);
        var e = p.Problems().ToList();
        if (e.Count > 0) throw new ArgumentException($"口 {port} 設定不完整：" + string.Join("；", e));
        var st = new CanisterChangeState { Port = port, Install = !p.Installed, Operator = user };
        var j = new CanisterChangeJob(m, cfg, store, st, opensOfValve, poll);
        j.Save();
        j.Add($"開始{(st.Install ? "安裝" : "更換")}鋼瓶：{p.Title}（{user}）");
        return j;
    }

    /// <summary>斷電 / 重開後找回進行中的換鋼瓶（沒有回 null）。</summary>
    public static CanisterChangeJob? Resume(IMachine m, CanisterConfig cfg, CanisterStore store, Func<int, double> opensOfValve, TimeSpan? poll = null)
    {
        CanisterChangeState? st;
        try { st = JsonFile.Read<CanisterChangeState>(cfg.ChangePath, DataFormat.Canisters, "換鋼瓶狀態檔"); }
        catch (FormatException) { return null; }
        if (st is null || st.Port is < 1 or > CanisterStore.PortCount) return null;
        return new CanisterChangeJob(m, cfg, store, st, opensOfValve, poll);
    }

    private void Save() => JsonFile.Write(_path, St);

    private void Add(string msg)
    {
        St = St with { Log = St.Log.Append($"{DateTime.Now:MM-dd HH:mm:ss} {msg}").TakeLast(300).ToList() };
        Save();
        Logged?.Invoke(msg);
    }

    // ------------------------------------------------------------ 人工步驟

    public bool IsChecked(int item) => St.Marks.Any(x => x.Step == Current.Id && x.Item == item);
    public CanCheckMark? Mark(int item) => St.Marks.LastOrDefault(x => x.Step == Current.Id && x.Item == item);
    public bool NeedsReview => Current.Review && Port.NeedsReview;
    public string? Reviewer => St.Reviews.GetValueOrDefault(Current.Id);

    public void Check(int item, bool on, string user)
    {
        if (Current.Kind != CanStepKind.Manual || item < 0 || item >= Current.Checks.Length) return;
        var marks = St.Marks.Where(x => !(x.Step == Current.Id && x.Item == item)).ToList();
        if (on) marks.Add(new CanCheckMark(Current.Id, item, user, DateTime.UtcNow));
        St = St with { Marks = marks };
        Add($"{(on ? "勾選" : "取消")}：{Current.Checks[item]}（{user}）");
    }

    /// <summary>第二人覆核（不能跟執行者同一人；帳號密碼由人機驗證）。</summary>
    public string? Review(string user)
    {
        if (string.Equals(user, St.Operator, StringComparison.OrdinalIgnoreCase)) return "覆核不能跟執行者同一人";
        var r = new Dictionary<string, string>(St.Reviews) { [Current.Id] = user };
        St = St with { Reviews = r };
        Add($"覆核：{Current.Phase}{Current.Title}（{user}）");
        return null;
    }

    public void SetNewInfo(string serial, string lot, double weightG)
    {
        St = St with { NewSerial = serial.Trim(), NewLot = lot.Trim(), NewWeightG = weightG };
        Save();
    }

    /// <summary>這一步還不能按「下一步」的原因（空 = 可以）。</summary>
    public List<string> AdvanceProblems()
    {
        var e = new List<string>();
        if (Finished) { e.Add("已完成"); return e; }
        if (Current.Kind == CanStepKind.Auto) { if (State != SequencerState.Done) e.Add("自動步驟還沒完成"); return e; }
        for (int i = 0; i < Current.Checks.Length; i++) if (!IsChecked(i)) e.Add($"還沒勾：{Current.Checks[i]}");
        if (Current.Input && St.NewSerial.Length == 0) e.Add("請輸入新瓶序號");
        if (NeedsReview && Reviewer is null) e.Add("需要第二人覆核");
        return e;
    }

    public void Advance()
    {
        if (AdvanceProblems().Count > 0) return;
        if (Current.Id == "finish") { Complete(); return; }
        St = St with { Index = St.Index + 1 };
        State = SequencerState.Idle; Detail = ""; Error = ""; Percent = 0;
        Add($"進入：{Current.Phase}{(Current.Phase.Length > 0 ? " " : "")}{Current.Title}");
    }

    /// <summary>驗漏不合格時回到「換墊片、鎖扭力」重做。</summary>
    public void BackToInstall()
    {
        int i = Steps.FindIndex(s => s.Id == "install");
        if (i < 0 || St.Index <= i) return;
        St = St with { Index = i, Marks = St.Marks.Where(x => x.Step != "install").ToList(), Reviews = St.Reviews.Where(x => x.Key != "install").ToDictionary() };
        State = SequencerState.Idle; Detail = ""; Error = "";
        Add("驗漏不合格，回到「換新墊片、鎖扭力」重做");
    }

    private void Complete()
    {
        var old = Port;
        var newPort = old with
        {
            Installed = true, Serial = St.NewSerial, Lot = St.NewLot, WeightG = St.NewWeightG, InstalledUtc = DateTime.UtcNow,
            OpensBaseline = _opensOfValve(old.AldValve),
        };
        _store.SetPort(newPort);
        _store.AddRecord(Record("完成"));
        Finished = true;
        State = SequencerState.Done;
        Add("完成：用量歸零、已寫入更換紀錄");
        JsonFile.Delete(_path);
    }

    private CanisterChangeRecord Record(string result) => new()
    {
        StartUtc = St.StartUtc, EndUtc = DateTime.UtcNow, Port = Port.No, Chemical = Port.Chemical,
        OldSerial = St.Install ? "" : Port.Serial, NewSerial = St.NewSerial, Lot = St.NewLot, WeightG = St.NewWeightG,
        Operator = St.Operator, Reviewer = string.Join(", ", St.Reviews.Values.Distinct()), Leak = St.Leak, Result = result,
        Marks = St.Marks.Select(x => $"{x.Step}｜{(Steps.FirstOrDefault(s => s.Id == x.Step)?.Checks.ElementAtOrDefault(x.Item) ?? x.Item.ToString())}｜{x.By}｜{x.Utc.ToLocalTime():yyyy-MM-dd HH:mm:ss}").ToList(),
    };

    /// <summary>中止：自動步驟停下、關 ALD 閥與載氣、關 vent。寫一筆「中止」紀錄，狀態檔刪掉。PM 維持維修中。</summary>
    public void Abort(string user, string reason = "")
    {
        _cts?.Cancel();
        SafeOutputs();
        _store.AddRecord(Record($"中止（{Current.Phase}{Current.Title}{(reason.Length > 0 ? "：" + reason : "")}）"));
        Add($"中止（{user}）{reason}");
        Finished = true;
        State = SequencerState.Aborted;
        JsonFile.Delete(_path);
    }

    private void SafeOutputs()
    {
        try
        {
            _m.SetAldValves(0);
            if (Port.CarrierMfc > 0) _m.SetMfc(Port.CarrierMfc - 1, 0, false);
            _m.SetVacuum(_m.VacuumCommand & ~VacuumOutputs.ChamberVent);
        }
        catch (Exception) { /* 連線中斷時主控板看門狗會處理 */ }
    }

    // ------------------------------------------------------------ 自動步驟

    public void Pause() => _cts?.Cancel();

    public async Task RunAutoAsync()
    {
        if (Current.Kind != CanStepKind.Auto || State == SequencerState.Running || Finished) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        State = SequencerState.Running; Error = ""; Percent = 0;
        try
        {
            switch (Current.Id)
            {
                case "prep": await PrepAsync(ct); break;
                case "cool": await CoolAsync(ct); break;
                case "prepurge": await PurgeAsync(_cfg.PrePurgeCycles, ct); break;
                case "positive": await PositiveAsync(ct); break;
                case "leak": await LeakAsync(ct); break;
                case "postpurge": await PurgeAsync(_cfg.PostPurgeCycles, ct); break;
                case "reheat": await ReheatAsync(ct); break;
            }
            Percent = 100;
            State = SequencerState.Done;
            Add($"完成：{Current.Phase}{(Current.Phase.Length > 0 ? " " : "")}{Current.Title}");
        }
        catch (OperationCanceledException)
        {
            SafeOutputs();
            if (State == SequencerState.Running) { State = SequencerState.Idle; Detail = "已暫停（按「開始」從這一步重跑）"; Add($"暫停：{Current.Title}"); }
        }
        catch (Exception e) when (e is CanisterException or TimeoutException)
        {
            SafeOutputs();
            State = SequencerState.Failed; Error = e.Message;
            Add($"失敗：{Current.Title}：{e.Message}");
        }
    }

    private double P => _m.Snapshot.ChamberPressureTorr;
    private static bool Bad(double v) => double.IsNaN(v);

    private async Task WaitAsync(Func<MachineSnapshot, bool> ok, double timeoutS, string what, CancellationToken ct)
    {
        var end = DateTime.Now.AddSeconds(timeoutS);
        while (!ok(_m.Snapshot))
        {
            if (DateTime.Now > end) throw new TimeoutException($"{what}逾時（{timeoutS:0} s）");
            await Task.Delay(_poll, ct);
        }
    }

    private async Task HoldAsync(double s, CancellationToken ct)
    {
        var end = DateTime.Now.AddSeconds(s);
        while (DateTime.Now < end) await Task.Delay(_poll < TimeSpan.FromMilliseconds(200) ? _poll : TimeSpan.FromMilliseconds(200), ct);
    }

    private ushort AvMask => (ushort)(1 << (Port.AldValve - 1));

    /// <summary>製程抽氣：先關 GV 確認關好，再開 Chamber 粗抽（Turbo 保持轉速）。</summary>
    private async Task RoughAsync(bool open, CancellationToken ct)
    {
        var v = _m.VacuumCommand & ~VacuumOutputs.ChamberVent;
        if (open)
        {
            v = (v | VacuumOutputs.DryPumpOn) & ~VacuumOutputs.TurboGv;
            _m.SetVacuum(v);
            await WaitAsync(s => s.TurboGateClosed, 60, "關 Turbo GV ", ct);
            _m.SetVacuum(v | VacuumOutputs.ChamberRough);
        }
        else _m.SetVacuum(v & ~VacuumOutputs.ChamberRough);
    }

    private async Task PrepAsync(CancellationToken ct)
    {
        var s = _m.Snapshot;
        if (!s.Connected) throw new CanisterException("主控板未連線");
        if (s.SafeState) throw new CanisterException("系統在安全狀態，請先 Reset");
        if (s.AldRunning) throw new CanisterException("ALD 執行中");
        Detail = "關 Turbo GV、開 Dry pump（Chamber 由 Dry pump 抽）";
        _m.SetAldValves(0);
        await RoughAsync(true, ct);
    }

    private async Task CoolAsync(CancellationToken ct)
    {
        if (Port.Heater == 0) { Detail = "這口沒有加熱"; return; }
        int ch = Port.Heater - 1;
        if (St.SavedHeaterSp is null)
        {
            // 記下原設定（關掉前），回溫時用
            double? sp = _m is IHeaterReadback rb ? rb.HeaterSetpoint(ch) : null;
            St = St with { SavedHeaterSp = sp is double v && !double.IsNaN(v) && !double.IsInfinity(v) ? v : -1 };
            Save();
        }
        _m.SetHeater(ch, 0, false);
        var end = DateTime.Now.AddSeconds(_cfg.StepTimeoutS);
        while (true)
        {
            double t = _m.Snapshot.TempC[ch];
            Detail = $"鋼瓶 #{ch + 1} {(Bad(t) ? "斷線" : $"{t:0.0} °C")}，要降到 {_cfg.CoolBelowDegC:0} °C 以下";
            if (!Bad(t) && t <= _cfg.CoolBelowDegC) break;
            if (DateTime.Now > end) throw new TimeoutException($"降溫逾時（{_cfg.StepTimeoutS:0} s），目前 {t:0.0} °C");
            await Task.Delay(_poll, ct);
        }
    }

    private async Task PurgeAsync(int n, CancellationToken ct)
    {
        bool fill = Port.HasBypass && Port.CarrierMfc > 0;
        int mfc = Port.CarrierMfc - 1;
        for (int i = 1; i <= n; i++)
        {
            // 抽真空：關載氣 → 開 ALD 閥 → Chamber 粗抽
            if (fill) _m.SetMfc(mfc, 0, false);
            _m.SetAldValves(AvMask);
            await RoughAsync(true, ct);
            var end = DateTime.Now.AddSeconds(_cfg.StepTimeoutS);
            while (true)
            {
                Detail = $"循環 {i} / {n}：抽真空中（Chamber {P:0.###} Torr → ≤ {_cfg.PumpTorr:0.###}）";
                Percent = 100.0 * (i - 1) / n + 50.0 / n * Math.Min(1, _cfg.PumpTorr / Math.Max(P, 1e-9));
                if (!Bad(P) && P <= _cfg.PumpTorr) break;
                if (DateTime.Now > end) throw new CanisterException($"循環 {i}：抽不下去（{P:0.###} Torr），檢查管路是否漏氣、鋼瓶閥是否關好");
                await Task.Delay(_poll, ct);
            }
            Detail = $"循環 {i} / {n}：保持抽氣 {_cfg.PumpHoldS:0} s";
            await HoldAsync(_cfg.PumpHoldS, ct);
            if (!fill) continue;
            // 充 N2：關粗抽 → 載氣經旁通閥充到 FillTorr（看 Chamber 壓力）
            await RoughAsync(false, ct);
            _m.SetMfc(mfc, _cfg.CarrierFlow, true);
            end = DateTime.Now.AddSeconds(_cfg.StepTimeoutS);
            while (true)
            {
                Detail = $"循環 {i} / {n}：充 N2 中（Chamber {P:0.###} Torr → ≥ {_cfg.FillTorr:0.#}）";
                Percent = 100.0 * (i - 1) / n + 50.0 / n + 50.0 / n * Math.Min(1, P / _cfg.FillTorr);
                if (!Bad(P) && P >= _cfg.FillTorr) break;
                if (DateTime.Now > end) throw new CanisterException($"循環 {i}：充不上去（{P:0.###} Torr），檢查旁通閥是否打開、N2 供氣");
                await Task.Delay(_poll, ct);
            }
            _m.SetMfc(mfc, 0, false);
            Percent = 100.0 * i / n;
        }
        // 最後抽乾淨，關 ALD 閥
        _m.SetAldValves(AvMask);
        await RoughAsync(true, ct);
        await WaitAsync(s => !Bad(s.ChamberPressureTorr) && s.ChamberPressureTorr <= _cfg.PumpTorr, _cfg.StepTimeoutS, "最後抽真空", ct);
        _m.SetAldValves(0);
        Detail = $"{n} 次循環完成";
    }

    /// <summary>微正壓：ALD 閥關，載氣經旁通閥灌進鋼瓶接頭這一段，流量掉下來 = 管路已滿（到供氣壓力）。載氣保持開著，拆的時候 N2 往外流。</summary>
    private async Task PositiveAsync(CancellationToken ct)
    {
        int mfc = Port.CarrierMfc - 1;
        _m.SetAldValves(0);
        _m.SetMfc(mfc, _cfg.CarrierFlow, true);
        var t0 = DateTime.Now;
        double maxS = Math.Min(60, _cfg.StepTimeoutS), minS = Math.Min(10, maxS / 2);
        while (true)
        {
            double f = _m.Snapshot.MfcValue.ElementAtOrDefault(mfc);
            double el = (DateTime.Now - t0).TotalSeconds;
            Detail = $"載氣 MFC {mfc + 1}：{(Bad(f) ? "---" : $"{f:0.0}")} / {_cfg.CarrierFlow:0} 設定（流量掉下來 = 管路已滿）";
            Percent = Math.Min(100, el / maxS * 100);
            if (el >= minS && !Bad(f) && f < _cfg.CarrierFlow * 0.1) break;
            if (el >= maxS) { Detail = $"{maxS:0} s 內流量沒有明顯下降：拆的時候請確認接頭有 N2 流出"; break; }
            await Task.Delay(_poll, ct);
        }
        Add("管路充 N2 微正壓（載氣保持開著，裝好新瓶後驗漏時才關）");
    }

    private async Task LeakAsync(CancellationToken ct)
    {
        if (Port.CarrierMfc > 0) _m.SetMfc(Port.CarrierMfc - 1, 0, false);
        _m.SetAldValves(AvMask);
        await RoughAsync(true, ct);
        Detail = "抽真空（驗漏前）";
        await WaitAsync(s => !Bad(s.ChamberPressureTorr) && s.ChamberPressureTorr <= _cfg.PumpTorr, _cfg.StepTimeoutS, "驗漏前抽真空", ct);
        await HoldAsync(_cfg.PumpHoldS, ct);
        // 隔離：關 Chamber 粗抽（ALD 閥開著，鋼瓶接頭這段跟 Chamber 一起量）
        await RoughAsync(false, ct);
        Detail = "隔離穩定 10 s";
        await HoldAsync(10, ct);
        var pts = new List<(double T, double P)>();
        var t0 = DateTime.Now;
        while (true)
        {
            double el = (DateTime.Now - t0).TotalSeconds;
            double p = P;
            if (!Bad(p)) pts.Add((el, p));
            Percent = Math.Min(100, el / _cfg.LeakMeasureS * 100);
            Detail = $"升壓率量測 {el:0} / {_cfg.LeakMeasureS:0} s：{p:0.0000} Torr";
            if (el >= _cfg.LeakMeasureS) break;
            await Task.Delay(_poll, ct);
        }
        await RoughAsync(true, ct);
        var (slope, r2) = LeakMath.Fit(pts);
        double ror = slope * 1000 * 60;
        bool pass = !double.IsNaN(ror) && ror <= _cfg.LeakLimitMtorrPerMin;
        string txt = double.IsNaN(ror) ? "量測失敗（壓力讀不到）" : $"ROR {ror:0.00} mTorr/min（上限 {_cfg.LeakLimitMtorrPerMin:0.##}，R² {r2:0.00}）";
        St = St with { Leak = txt };
        Save();
        Detail = txt;
        if (!pass) throw new CanisterException($"驗漏不合格：{txt}。請重鎖接頭後按「回到裝瓶重做」");
    }

    private async Task ReheatAsync(CancellationToken ct)
    {
        if (Port.Heater == 0) { Detail = "這口沒有加熱"; return; }
        int ch = Port.Heater - 1;
        double sp = St.SavedHeaterSp ?? -1;
        if (double.IsNaN(sp) || sp <= 0) { Detail = "沒有原設定溫度（新裝的口），請到 PM 分頁或一鍵升溫設定"; return; }
        _m.SetHeater(ch, sp, true);
        var end = DateTime.Now.AddSeconds(_cfg.StepTimeoutS);
        while (true)
        {
            double t = _m.Snapshot.TempC[ch];
            Detail = $"鋼瓶 #{ch + 1} {(Bad(t) ? "斷線" : $"{t:0.0}")} / {sp:0} °C";
            Percent = Bad(t) ? 0 : Math.Clamp(t / sp * 100, 0, 100);
            if (!Bad(t) && Math.Abs(t - sp) <= 3) break;
            if (DateTime.Now > end) throw new TimeoutException($"回溫逾時（{_cfg.StepTimeoutS:0} s）");
            await Task.Delay(_poll, ct);
        }
    }
}

/// <summary>讀得到加熱設定值的機台（MachineService）。</summary>
public interface IHeaterReadback
{
    double? HeaterSetpoint(int channel);
}

public sealed class CanisterException(string message) : Exception(message);
