using System.Text.Json.Serialization;

namespace Ald.Core;

/// <summary>
/// 整段製程配方（2026-11-24 改版）：一串「步驟」（Step 1、Step 2 …）依序執行，人機的 Recipe 頁每個步驟一欄。
/// 步驟種類（= 結束條件）：抽真空（到 base pressure）、確認溫度（到溫）、通氣（依時間）、ALD（依 cycle 數）、回填（到大氣）。
/// 加熱是常駐設定（加熱頁設好就不動），「確認溫度」只檢查、不改加熱設定，製程中也不升降溫。
/// 時間單位秒、壓力 Torr、溫度 °C。舊格式（2026-11-24 以前：pumpDown / heaterSpDegC / mfc / segments / ventAfter）讀檔時自動轉換。
/// </summary>
public sealed record ProcessRecipe
{
    /// <summary>檔案格式版本（見 DataFormat）。讀舊檔時 RecipeFile 會升級並填目前版本。</summary>
    [JsonPropertyOrder(-10)]
    public int SchemaVersion { get; init; } = DataFormat.Recipe;
    public string Name { get; init; } = "";
    /// <summary>說明（膜種、用途等），選填。</summary>
    public string Description { get; init; } = "";
    /// <summary>版次：每次在人機存檔 +1；ModifiedBy / ModifiedAt 記最後修改人與時間（修改內容另記在配方資料夾 .history/）。</summary>
    public int Revision { get; init; }
    public string ModifiedBy { get; init; } = "";
    public DateTime? ModifiedAt { get; init; }
    /// <summary>製程類型（PEALD / O3）：必須跟機台目前的製程模式相同才能跑（見 ProcessModes）。舊檔讀進來時依內容判斷補上。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ProcessMode? ProcessType { get; init; }

    /// <summary>步驟，依序執行。2026-12-17 起每個步驟都是「通用步驟」：結束條件、抽氣模式、閥、MFC、RF、O3、溫度確認都可以自由設定。</summary>
    public List<ProcessStep> Steps { get; init; } = new();

    /// <summary>
    /// 重複區段（Step From~To 重複 Count 次，索引 0 起算、含頭尾）。
    /// 區段內每一步都是「只動閥 / RF / MFC、依時間結束、≤ 60 s」→ 交給製程板用 1 kHz 執行（= ALD cycle）；
    /// 否則由 IPC 一步一步跑（每步要 ≥ 1 s，例如抽氣 / 通氣循環清腔）。
    /// </summary>
    public List<StepLoop> Loops { get; init; } = new();

    public const int MaxSteps = 60;
    /// <summary>IPC 執行的重複區段展開後，整份配方最多幾步。</summary>
    public const int MaxExpandedSteps = 2000;
    /// <summary>不在製程板重複區段內的步驟，時間最少要這麼久（IPC 計時精度約 0.2 s）。</summary>
    public const double MinIpcStepS = 1.0;
    /// <summary>
    /// MFC 流量穩定時間（s）。2026-12-17 使用者確認 ALD 閥是 Swagelok ALD3 三通閥（載氣從直通段連續流、閥座口打前驅物），
    /// MFC 前後有氣動隔離閥：隔離閥在重複區段前開好、流量穩定後才進 cycle；重複區段內改流量的步驟至少要這麼久，否則流量來不及到、載氣跟著抖。
    /// </summary>
    public const double MfcSettleS = 3.0;

    // ------------------------------------------------------------ 常用的單一動作配方
    public static ProcessRecipe Of(string name, params ProcessStep[] steps) => new() { Name = name, Steps = steps.ToList() };
    public static ProcessRecipe PumpOnly(string name, PumpParams? p = null, double timeoutS = 1800)
        => Of(name, ProcessStep.NewPumpDown(p, timeoutS));
    public static ProcessRecipe VentOnly(string name, VentParams? p = null, double timeoutS = 600)
        => Of(name, ProcessStep.NewVent(p, timeoutS));

    // ------------------------------------------------------------ 重複區段
    /// <summary>第 i 步在哪個重複區段（沒有 = null）。</summary>
    public StepLoop? LoopOf(int i) => Loops.FirstOrDefault(l => i >= l.From && i <= l.To);

    /// <summary>這個區段能不能交給製程板跑（ms 精度）。</summary>
    public bool IsBoardLoop(StepLoop l)
    {
        if (l.From < 0 || l.To >= Steps.Count || l.To < l.From) return false;
        var seg = Steps.Skip(l.From).Take(l.To - l.From + 1).ToList();
        if (seg.Count > AldRecipe.MaxSteps) return false;
        if (!seg.All(s => s.IsFastCapable)) return false;
        return ToAld(l).MfcPresets().Count <= AldRecipe.MaxMfcPresets;
    }

    /// <summary>製程板區段 → ALD 步驟表（每一步 = 一個子步驟，MFC 有設定就在那個子步驟切換）。O3 取區段第一步的設定。</summary>
    public AldRecipe ToAld(StepLoop l)
    {
        var seg = Steps.Skip(l.From).Take(l.To - l.From + 1).ToList();
        return new AldRecipe
        {
            Name = l.Name.Length > 0 ? l.Name : $"ALD Step {l.From + 1}~{l.To + 1}",
            Cycles = l.Count,
            O3SetPct = seg.Count > 0 ? seg[0].O3Pct ?? 0 : 0,
            Steps = seg.Select(s => new AldStep(s.Name, s.Valves, (int)Math.Round(s.TimeS * 1000))
            {
                Mfc = s.Mfc is { } m && m.Any(v => v is not null) ? (double?[])m.Clone() : null,
                Rf1W = s.Rf1W, Rf2W = s.Rf2W,
            }).ToList(),
        };
    }

    /// <summary>
    /// 編成執行用的配方：製程板區段變成一個 ALD 步驟，IPC 區段展開成重複的步驟。
    /// 沒有重複區段時原樣回傳（已經編過的配方再編一次結果相同，中斷點的步驟索引因此一致）。
    /// </summary>
    public ProcessRecipe Compile()
    {
        if (Loops.Count == 0) return this;
        var list = new List<ProcessStep>();
        for (int i = 0; i < Steps.Count; i++)
        {
            var l = Loops.FirstOrDefault(x => x.From == i);
            if (l is null || l.To < l.From || l.To >= Steps.Count) { list.Add(Steps[i]); continue; }
            if (IsBoardLoop(l))
            {
                var ald = ToAld(l);
                list.Add(ProcessStep.NewAld(ald, name: ald.Name));
            }
            else
                for (int n = 0; n < l.Count && list.Count <= MaxExpandedSteps; n++)
                    for (int k = l.From; k <= l.To; k++)
                        list.Add(Steps[k] with { Name = $"{Steps[k].Name}（{n + 1}/{l.Count}）" });
            i = l.To;
        }
        return this with { Steps = list, Loops = new() };
    }

    // ------------------------------------------------------------ 查詢
    [JsonIgnore] public IEnumerable<AldRecipe> AldSegments => Compile().Steps.Where(s => s.Kind == StepKind.Ald && s.Ald is not null).Select(s => s.Ald!);
    /// <summary>ALD 總時間（秒，不含抽真空 / 等溫度 / 回填）。</summary>
    [JsonIgnore] public double AldSeconds => AldSegments.Sum(g => g.TotalSeconds);
    [JsonIgnore] public bool PumpsFirst => Steps.Count > 0 && Steps[0].Kind == StepKind.PumpDown;
    [JsonIgnore] public bool VentsLast => Steps.Count > 0 && Steps[^1].Kind == StepKind.Vent;
    /// <summary>開頭連續幾步是抽真空（自動跑片在送片前做）。</summary>
    [JsonIgnore] public int LeadingPumpSteps => Steps.TakeWhile(s => s.Kind == StepKind.PumpDown).Count();
    /// <summary>結尾連續幾步是回填（自動跑片在取片後做）。</summary>
    [JsonIgnore] public int TrailingVentSteps => Steps.AsEnumerable().Reverse().TakeWhile(s => s.Kind == StepKind.Vent).Count();

    /// <summary>取其中幾步組成新配方（名稱加後綴）。</summary>
    public ProcessRecipe Slice(int start, int count, string suffix = "")
        => this with { Name = Name + suffix, Steps = Steps.Skip(start).Take(count).ToList() };

    /// <summary>MFC 通道 c 在整個製程中有沒有用到（任何一步設定 &gt; 0，含 ALD 子步驟切換）：用到的通道開上游閥。</summary>
    public bool MfcUsed(int c) => Steps.Any(s =>
        s.UsesMfc && s.Mfc is { } m && c < m.Length && m[c] > 0
        || s.Ald is { } a && a.Steps.Any(x => x.Mfc is { } sm && c < sm.Length && sm[c] > 0));

    /// <summary>每一步開始時（套用這步 MFC 設定後）的 MFC 設定值；ALD 子步驟切換後的值帶到下一步。</summary>
    public List<double[]> MfcAtSteps()
    {
        var cur = new double[8];
        var list = new List<double[]>();
        foreach (var s in Steps)
        {
            if (s.Kind is StepKind.Vent or StepKind.PumpDown) cur = new double[8];
            if (s.UsesMfc && s.Mfc is { } m)
                for (int c = 0; c < 8 && c < m.Length; c++) if (m[c] is { } v) cur[c] = v;
            list.Add((double[])cur.Clone());
            if (s.Kind == StepKind.Ald && s.Ald is { } a) cur = a.MfcAfter(cur);
        }
        return list;
    }

    /// <summary>
    /// MFC 提醒（不擋執行，Recipe 頁存檔 / 檢查時列出）：重複區段內改流量的步驟少於 MfcSettleS。
    /// ALD3 三通閥的載氣從直通段連續流，區段內改流量會讓載氣跟著抖；固定流量應在區段前一步設好、穩定後再進區段。
    /// </summary>
    public IEnumerable<string> MfcWarnings()
    {
        var sorted = Loops.OrderBy(l => l.From).ToList();
        var at0 = MfcAtSteps();
        foreach (var l in sorted.Where(l => l.From >= 0 && l.To < Steps.Count && l.To >= l.From))
        {
            var cur = l.From > 0 ? (double[])at0[l.From - 1].Clone() : new double[8];
            var bad = new HashSet<int>();
            for (int pass = 0; pass < 2; pass++)          // 跑兩圈：抓到最後一步 → 第一步的切換
                for (int k = l.From; k <= l.To; k++)
                {
                    var st = Steps[k];
                    if (!st.UsesMfc || st.Mfc is not { } m) continue;
                    bool change = false;
                    for (int c = 0; c < 8 && c < m.Length; c++)
                        if (m[c] is { } v && Math.Abs(v - cur[c]) > 1e-9) { change = true; cur[c] = v; }
                    if (change && pass == 1 && st.End == StepEnd.Time && st.TimeS < MfcSettleS) bad.Add(k);
                    if (change && pass == 0 && st.End == StepEnd.Time && st.TimeS < MfcSettleS && l.Count > 1) bad.Add(k);
                }
            foreach (var k in bad.Order())
                yield return $"Step {k + 1} {Steps[k].Name}：重複區段內改 MFC 流量，這一步建議至少 {MfcSettleS:0} s（MFC 反應約 1~3 s）。固定流量請在區段前一步設好、穩定後再進區段";
        }

        foreach (var st in Steps.Where(x => x.Kind == StepKind.Ald && x.Ald is not null))
            foreach (var w in st.Ald!.MfcWarnings()) yield return $"{st.Name}：{w}";
    }

    public IEnumerable<string> Validate()
    {
        if (Steps.Count == 0) yield return "配方沒有任何步驟";
        if (Steps.Count > MaxSteps) yield return $"步驟最多 {MaxSteps} 個";
        for (int i = 0; i < Steps.Count; i++)
            foreach (var e in Steps[i].Validate()) yield return $"Step {i + 1} {Steps[i].Name}：{e}";

        // 重複區段
        var sorted = Loops.OrderBy(l => l.From).ToList();
        for (int j = 0; j < sorted.Count; j++)
        {
            var l = sorted[j];
            string at = $"重複區段 Step {l.From + 1}~{l.To + 1}";
            if (l.From < 0 || l.To >= Steps.Count || l.To < l.From) { yield return $"{at}：範圍超出步驟"; continue; }
            if (j > 0 && l.From <= sorted[j - 1].To) yield return $"{at}：跟前一個重複區段重疊";
            if (l.Count is < 1 or > 60000) yield return $"{at}：次數需在 1–60000";
            if (IsBoardLoop(l))
            {
                for (int k = l.From + 1; k <= l.To; k++)
                    if (Steps[k].O3Pct is not null) yield return $"Step {k + 1} {Steps[k].Name}：O3 設定只能放在重複區段的第一步";
            }
            else
            {
                long expanded = (long)(l.To - l.From + 1) * l.Count;
                if (expanded > MaxExpandedSteps) yield return $"{at}：有步驟不能交給製程板（要依時間結束、≤ 60 s、只動閥 / RF / MFC、MFC 切換 ≤ {AldRecipe.MaxMfcPresets} 種），由 IPC 執行時展開 {expanded} 步超過 {MaxExpandedSteps}";
            }
        }
        // 不在製程板區段內的步驟：IPC 計時，不能太短；RF 只能由製程板開
        for (int i = 0; i < Steps.Count; i++)
        {
            var st = Steps[i];
            if (st.Kind == StepKind.Ald) continue;
            var l = LoopOf(i);
            bool board = l is not null && IsBoardLoop(l);
            if (board) continue;
            string at = $"Step {i + 1} {st.Name}";
            // 開 ALD 閥的脈衝要 ms 精度：IPC 計時只有約 0.2 s，太短的閥步驟一定要交給製程板
            if (st.End == StepEnd.Time && st.TimeS > 0 && st.TimeS < MinIpcStepS && st.Valves != 0)
                yield return $"{at}：開 ALD 閥 {st.TimeS:0.###} s 太短。小於 {MinIpcStepS:0} s 的閥步驟要放進重複區段，交給製程板用 ms 精度執行";
            if (st.Rf1W > 0 || st.Rf2W > 0) yield return $"{at}：RF 只能在重複區段內（由製程板開關）";
        }
        if (ProcessType == ProcessMode.Peald && (AldSegments.Any(g => g.O3SetPct > 0) || Steps.Any(s => s.O3Pct > 0))) yield return "PEALD 配方不能設定 O3（要用 O3 請把製程類型改成 O3）";
        if (ProcessType == ProcessMode.O3 && (AldSegments.Any(g => g.UsesRf) || Steps.Any(s => s.Rf1W > 0 || s.Rf2W > 0))) yield return "O3 配方不能有 RF 步驟（要用 RF 請把製程類型改成 PEALD）";
    }
}

/// <summary>步驟怎麼結束（2026-12-17 通用步驟）。</summary>
public enum StepEnd
{
    /// <summary>時間到（TimeS）。</summary>
    Time,
    /// <summary>PM 壓力到 TargetTorr（往下抽：≤；PressureRising：≥），TimeS = 逾時上限。</summary>
    Pressure,
    /// <summary>要求的加熱組都在容差內並維持穩定時間（Heat），TimeS = 逾時上限。</summary>
    Temperature,
}

/// <summary>這一步的抽氣方式（閥的安全順序由流程引擎處理）。</summary>
public enum PumpMode
{
    /// <summary>沿用上一步。</summary>
    Hold,
    /// <summary>Turbo 抽底壓：Dry pump 粗抽 → 到切換壓力 → Turbo → 開 GV，到 Pump.BaseTorr 結束（關氣）。</summary>
    Base,
    /// <summary>Dry pump 製程抽氣：關 GV（Turbo 隔離），開 Chamber 粗抽閥。</summary>
    Process,
    /// <summary>停止抽氣：關 GV、關 Chamber 粗抽閥（Turbo 維持）。</summary>
    Stop,
    /// <summary>回填：關氣、關 GV、停 Turbo、Vent 到 Vent.TargetTorr。</summary>
    Vent,
}

/// <summary>重複區段：Step From~To（0 起算、含頭尾）重複 Count 次。</summary>
public sealed record StepLoop(int From, int To, int Count)
{
    /// <summary>區段名稱（選填，例如「Al2O3」），顯示在進度與履歷。</summary>
    public string Name { get; init; } = "";
}

/// <summary>
/// 執行用的步驟種類（由通用步驟的設定推出來，存檔時自動填）：
/// 抽氣模式 = 抽底壓 → PumpDown、回填 → Vent；結束條件 = 到溫度 → HeatCheck；製程板區段編出來的 → Ald；其他 → Gas（通用：設定抽氣 / 閥 / MFC，等時間或壓力）。
/// </summary>
public enum StepKind
{
    /// <summary>抽真空：Dry pump → 粗抽 → Turbo → 開 GV，到 base pressure 結束。</summary>
    PumpDown,
    /// <summary>確認溫度：要求的加熱組都在容差內並維持穩定時間（不改加熱設定）。</summary>
    HeatCheck,
    /// <summary>通氣：設定 MFC，等固定時間（通氣穩定、Purge）。</summary>
    Gas,
    /// <summary>ALD：子步驟閥序重複 N 個 cycle（製程板 1 kHz 執行）。</summary>
    Ald,
    /// <summary>回填：關 GV、停 Turbo、Vent 到大氣。</summary>
    Vent,
}

public sealed record ProcessStep
{
    public string Name { get; init; } = "";
    /// <summary>執行用種類，由 <see cref="Normalized"/> 依下面的通用設定推出（舊檔第 4 版以前則反過來由種類補設定）。</summary>
    public StepKind Kind { get; init; } = StepKind.Gas;
    /// <summary>結束條件（通用步驟）。抽底壓 / 回填一律到壓力結束。</summary>
    public StepEnd End { get; init; } = StepEnd.Time;
    /// <summary>抽氣方式（通用步驟）。</summary>
    public PumpMode Pumping { get; init; } = PumpMode.Hold;
    /// <summary>End = Pressure 的目標壓力（Torr）。</summary>
    public double? TargetTorr { get; init; }
    /// <summary>End = Pressure 時等壓力「升到」目標（通氣充壓）；false = 抽到目標以下。</summary>
    public bool PressureRising { get; init; }
    /// <summary>ALD 閥 AV1~AV7（bit0 = AV1，0 = 全關）。製程板區段內由製程板開關，其他步驟由 IPC 直接設定。</summary>
    public ushort Valves { get; init; }
    /// <summary>ALD VALVE PURGE（MFC 匯流 → ALD 閥組）。製程板區段執行時一律自動開。</summary>
    public bool Purge { get; init; }
    /// <summary>RF1 / RF2 功率 W（0 = 關），只能在製程板區段內。</summary>
    public double Rf1W { get; init; }
    public double Rf2W { get; init; }
    /// <summary>O3 產生器 %（null = 沿用），只能放在重複區段第一步或區段外。</summary>
    public double? O3Pct { get; init; }
    /// <summary>控壓閥（第 6 版，2026-12-17）：null = 沿用上一步。抽底壓自動全開；回填時主控板強制關。
    /// 這步開始時設定；控壓要穩定可接一步「到壓力結束」。機台沒裝控壓閥時忽略。</summary>
    public ThrottleSetting? Throttle { get; init; }
    /// <summary>通氣：這步的時間。抽真空 / 確認溫度 / 回填：最大時間（逾時就失敗）。ALD：最大時間，0 = 自動（預估 ×1.2 + 30 s）。</summary>
    public double TimeS { get; init; }
    /// <summary>這步開始時設定的 MFC（config 單位）。null 或某通道 null = 沿用上一步。只有通氣、ALD 用。</summary>
    public double?[]? Mfc { get; init; }
    public PumpParams? Pump { get; init; }
    public HeatParams? Heat { get; init; }
    public AldRecipe? Ald { get; init; }
    public VentParams? Vent { get; init; }

    [JsonIgnore] public bool UsesMfc => Kind is StepKind.Gas or StepKind.HeatCheck or StepKind.Ald;

    /// <summary>能不能放進製程板區段：依時間結束、0.001–60 s、不改抽氣、不確認溫度。</summary>
    [JsonIgnore] public bool IsFastCapable => Ald is null && End == StepEnd.Time && Pumping == PumpMode.Hold
        && TimeS >= 0.001 && TimeS <= 60 && Valves <= 0x7F && Throttle is null;

    /// <summary>依通用設定填好執行用種類與對應的參數（存檔、讀檔、執行前都會做）。</summary>
    public ProcessStep Normalized()
    {
        if (Ald is not null) return this with { Kind = StepKind.Ald };
        if (Pumping == PumpMode.Base) return this with { Kind = StepKind.PumpDown, End = StepEnd.Pressure, Pump = Pump ?? new PumpParams() };
        if (Pumping == PumpMode.Vent) return this with { Kind = StepKind.Vent, End = StepEnd.Pressure, Vent = Vent ?? new VentParams() };
        if (End == StepEnd.Temperature) return this with { Kind = StepKind.HeatCheck, Heat = Heat ?? new HeatParams() };
        return this with { Kind = StepKind.Gas };
    }

    /// <summary>第 4 版以前的檔（只有種類）：由種類補上通用設定。</summary>
    public ProcessStep FromLegacyKind() => Kind switch
    {
        StepKind.PumpDown => this with { Pumping = PumpMode.Base, End = StepEnd.Pressure },
        StepKind.Vent => this with { Pumping = PumpMode.Vent, End = StepEnd.Pressure },
        StepKind.HeatCheck => this with { End = StepEnd.Temperature },
        _ => this with { End = StepEnd.Time },
    };

    public static ProcessStep NewPumpDown(PumpParams? p = null, double timeoutS = 1800, string name = "抽真空")
        => new() { Name = name, Kind = StepKind.PumpDown, Pumping = PumpMode.Base, End = StepEnd.Pressure, TimeS = timeoutS, Pump = p ?? new PumpParams() };
    public static ProcessStep NewHeatCheck(double[] sp, double tol = 3, double settleS = 60, double timeoutS = 3600, string name = "確認溫度")
        => new() { Name = name, Kind = StepKind.HeatCheck, End = StepEnd.Temperature, TimeS = timeoutS, Heat = new HeatParams { HeaterSpDegC = sp, ToleranceC = tol, SettleS = settleS } };
    public static ProcessStep NewGas(double?[]? mfc, double timeS, string name = "通氣")
        => new() { Name = name, Kind = StepKind.Gas, TimeS = timeS, Mfc = mfc };
    public static ProcessStep NewAld(AldRecipe ald, double?[]? mfc = null, string? name = null)
        => new() { Name = name ?? ald.Name, Kind = StepKind.Ald, Ald = ald, Mfc = mfc };
    public static ProcessStep NewVent(VentParams? p = null, double timeoutS = 600, string name = "回填")
        => new() { Name = name, Kind = StepKind.Vent, Pumping = PumpMode.Vent, End = StepEnd.Pressure, TimeS = timeoutS, Vent = p ?? new VentParams() };
    /// <summary>空白通用步驟（全部沿用 / 關，時間 10 s）。</summary>
    public static ProcessStep NewBlank(string name = "Step", double timeS = 10)
        => new() { Name = name, Kind = StepKind.Gas, TimeS = timeS };

    /// <summary>預估時間（秒）；抽真空 / 等溫度 / 回填看實際狀況，回傳 null。</summary>
    [JsonIgnore]
    public double? EstimatedS => Kind switch
    {
        StepKind.Gas when End == StepEnd.Time => TimeS,
        StepKind.Ald => Ald?.TotalSeconds,
        _ => null,
    };

    public IEnumerable<string> Validate()
    {
        if (O3Pct is < 0 or > 100) yield return "O3 需在 0–100 %";
        if (Rf1W < 0 || Rf2W < 0) yield return "RF 功率不能是負數";
        if (Throttle is { } tv)
        {
            foreach (var e in tv.Validate(10)) yield return e;
            if (Kind is StepKind.PumpDown or StepKind.Vent && tv.Mode != ThrottleMode.Open)
                yield return "抽底壓 / 回填的控壓閥由程式自動處理（抽底壓全開、回填關），請留空";
        }
        if (Mfc is { } m)
        {
            if (!UsesMfc && m.Any(v => v is > 0)) yield return "抽底壓 / 回填會自動關氣，不能設定 MFC";
            if (m.Length != 8) yield return "MFC 需 8 組";
            else if (m.Any(v => v is < 0)) yield return "MFC 不能是負數";
        }
        switch (Kind)
        {
            case StepKind.PumpDown:
                if (Pump is not { } p) { yield return "缺少抽真空設定"; break; }
                if (!(p.BaseTorr > 0) || !(p.CrossoverTorr > p.BaseTorr)) yield return "壓力設定錯誤（需 Crossover > Base > 0）";
                if (TimeS is <= 0 or > 36000) yield return "最大時間需在 0–36000 s";
                break;
            case StepKind.HeatCheck:
                if (Heat is not { } h) { yield return "缺少溫度設定"; break; }
                if (h.HeaterSpDegC.Length != 16) yield return "溫度需 16 組";
                else if (!h.HeaterSpDegC.Any(t => t > 0)) yield return "沒有選要確認的加熱組";
                if (h.ToleranceC is <= 0 or > 50) yield return "容差需在 0–50 °C";
                if (h.SettleS is < 0 or > 36000) yield return "穩定時間需在 0–36000 s";
                if (TimeS is <= 0 or > 36000) yield return "最大時間需在 0–36000 s";
                break;
            case StepKind.Gas:
                if (End == StepEnd.Pressure)
                {
                    if (!(TargetTorr > 0)) yield return "到壓力結束要填目標壓力（> 0 Torr）";
                    if (TimeS is <= 0 or > 36000) yield return "逾時上限需在 0–36000 s";
                }
                else if (TimeS is < 0 or > 36000) yield return "時間需在 0–36000 s";
                if (Valves > 0x7F) yield return "閥超出 AV1–AV7";
                break;
            case StepKind.Ald:
                if (Ald is not { } a) { yield return "缺少 ALD 子步驟"; break; }
                foreach (var e in a.Validate()) yield return e;
                if (TimeS is < 0 or > 864000) yield return "最大時間需在 0–864000 s（0 = 自動）";
                else if (TimeS > 0 && TimeS < a.TotalSeconds) yield return $"最大時間 {TimeS:0} s 比預估 {a.TotalSeconds:0} s 短";
                break;
            case StepKind.Vent:
                if (Vent is not { } v) { yield return "缺少回填設定"; break; }
                if (v.TargetTorr is < 100 or > 800) yield return "回填目標需在 100–800 Torr";
                if (TimeS is <= 0 or > 36000) yield return "最大時間需在 0–36000 s";
                break;
        }
    }
}

public sealed record PumpParams
{
    /// <summary>Turbo 抽到這個壓力結束這步。</summary>
    public double BaseTorr { get; init; } = 5e-3;
    /// <summary>粗抽到這個壓力後切 Turbo。</summary>
    public double CrossoverTorr { get; init; } = 0.5;
    public double TurboSpinUpTimeoutS { get; init; } = 900;
}

public sealed record HeatParams
{
    /// <summary>16 組要的溫度（0 = 不檢查這組）。</summary>
    public double[] HeaterSpDegC { get; init; } = new double[16];
    public double ToleranceC { get; init; } = 3;
    /// <summary>開始時不在範圍內，就要進範圍後維持這麼久才算到溫。</summary>
    public double SettleS { get; init; } = 60;
}

public sealed record VentParams
{
    public double TargetTorr { get; init; } = 740;
    public double TurboSpinDownTimeoutS { get; init; } = 1200;
}
