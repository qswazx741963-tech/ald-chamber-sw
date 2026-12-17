using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ald.Core;

/// <summary>
/// config/machine.json（換機台只改這個檔）。以 "_" 開頭的鍵是說明，讀取時忽略。
/// 啟動 / 每次重新連上主控板時，MachineService 會把互鎖、壓力計、加熱上限寫進主控板。
/// </summary>
public sealed record MachineConfig
{
    public MainBoardConfig MainBoard { get; init; } = new();
    public List<SlotConfig> Slots { get; init; } = new();
    public LoadlockConfig Loadlock { get; init; } = new();
    public int WatchdogMs { get; init; } = 1000;
    public InterlockConfig Interlock { get; init; } = new();
    public GaugesConfig Gauges { get; init; } = new();
    public MfcConfig Mfc { get; init; } = new();
    public HeatersConfig Heaters { get; init; } = new();
    public DataLogConfig DataLog { get; init; } = new();
    public HmiConfig Hmi { get; init; } = new();
    public TransferConfig Transfer { get; init; } = new();
    public LeakTestConfig LeakTest { get; init; } = new();
    public TowerConfig Tower { get; init; } = new();
    public ProcessHwConfig Process { get; init; } = new();
    public RecoveryConfig Recovery { get; init; } = new();
    public CanisterConfig Canister { get; init; } = new();
    /// <summary>控壓閥（2026-12-17）。</summary>
    public ThrottleValveConfig ThrottleValve { get; init; } = new();
    /// <summary>氣體偵測器 Midas-M，0~3 台（筆數寫進主控板 HR GAS_UNITS，硬線 DI 依序對應 1~3 號）。</summary>
    public List<GasDetectorConfig> GasDetectors { get; init; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static MachineConfig Load(string path) => Parse(File.ReadAllText(path));

    public static MachineConfig Parse(string json)
    {
        try { DataFormat.Check(json, DataFormat.MachineConfig, "machine.json"); }
        catch (FormatException e) { throw new InvalidDataException(e.Message, e); }
        var cfg = JsonSerializer.Deserialize<MachineConfig>(json, Options) ?? throw new InvalidDataException("machine.json 是空的");
        var errors = cfg.Validate().ToList();
        if (errors.Count > 0) throw new InvalidDataException("machine.json 有錯誤：\n  " + string.Join("\n  ", errors));
        return cfg;
    }

    public IEnumerable<string> Validate()
    {
        if (WatchdogMs is < 200 or > 10000) yield return "watchdogMs 需在 200–10000";
        if (Mfc.Channels.Count != 8) yield return "mfc.channels 需 8 組（通道 1~8）";
        foreach (var (c, i) in Mfc.Channels.Select((c, i) => (c, i)))
            if (!(c.FullScale > 0)) yield return $"mfc.channels[{i}].fullScale 需 > 0";
        if (Heaters.Channels.Count != 16) yield return "heaters.channels 需 16 組";
        if (Hmi.DefaultAdminPasswordHash.Length > 0 && Hmi.DefaultAdminPasswordHash.Split('$') is not ["pbkdf2-sha256", _, _, _])
            yield return "hmi.defaultAdminPasswordHash 格式需為 pbkdf2-sha256$次數$salt$hash（用 --hash-password 產生）";
        if (Transfer.HeaterProcessSteps is < 0 or > 2_000_000) yield return "transfer.heaterProcessSteps 需在 0–2000000";
        if (Transfer.HeaterSpeedSps is < 1 or > 20000) yield return "transfer.heaterSpeedSps 需在 1–20000";
        if (Hmi.IdleLogoutMinutes is < 1 or > 1440) yield return "hmi.idleLogoutMinutes 需在 1–1440";
        if (Recovery.PurgeMfc is < 0 or > 8) yield return "recovery.purgeMfc 需在 0–8（0 = 不用 MFC）";
        if (Recovery.CheckpointEveryCycles is < 1 or > 10000) yield return "recovery.checkpointEveryCycles 需在 1–10000";
        if (Heaters.HeatUpTimeoutMin is < 1 or > 600) yield return "heaters.heatUpTimeoutMin 需在 1–600";
        foreach (var (h, i) in Heaters.Channels.Select((h, i) => (h, i)))
            if (h.LimitDegC is < 0 or > 650) yield return $"heaters.channels[{i}].limitDegC 需在 0–650";
        if (Interlock.SvBelowTorr is <= 0 or > 10) yield return "interlock.svBelowTorr 需在 0–10";
        if (Interlock.ForelineOffMaxS is < 5 or > 600) yield return "interlock.forelineOffMaxS 需在 5–600";
        if (Interlock.ForelineWarnTorr is < 0 or > 60) yield return "interlock.forelineWarnTorr 需在 0–60";
        if (Interlock.ForelineMaxTorr is < 0 or > 60) yield return "interlock.forelineMaxTorr 需在 0–60";
        if (Interlock.ForelineWarnTorr > 0 && Interlock.ForelineMaxTorr > 0 && Interlock.ForelineMaxTorr < Interlock.ForelineWarnTorr)
            yield return "interlock.forelineMaxTorr 不能小於 forelineWarnTorr";
        if (Interlock.ForelineDebounceMs is < 0 or > 10000) yield return "interlock.forelineDebounceMs 需在 0–10000";
        if (Interlock.GvOpenMaxTorr is < 0 or > 60) yield return "interlock.gvOpenMaxTorr 需在 0–60";
        if (LeakTest.Gauge.ToLowerInvariant() is not ("chamberiongauge" or "chambermanometer" or "chamberconvectron"))
            yield return "leakTest.gauge 需為 chamberIonGauge / chamberManometer / chamberConvectron";
        if (Tower.BlinkMs is < 100 or > 5000) yield return "tower.blinkMs 需在 100–5000";
        if (!(LeakTest.ChamberVolumeL > 0)) yield return "leakTest.chamberVolumeL 需 > 0";
        if (!(LeakTest.StartBelowTorr > 0) || !(LeakTest.AbortAboveTorr > LeakTest.StartBelowTorr))
            yield return "leakTest 壓力設定錯誤（需 abortAboveTorr > startBelowTorr > 0）";
        if (LeakTest.MeasureS is < 10 or > 7200) yield return "leakTest.measureS 需在 10–7200";
        if (Process.AldValveNames.Count != 7) yield return "process.aldValveNames 需 7 個（V1~V7）";
        if (Process.AldValveCount is < 1 or > 7) yield return "process.aldValveCount 需在 1~7";
        if (Process.Rf1MaxW < 0 || Process.Rf2MaxW < 0) yield return "process.rf1MaxW / rf2MaxW 不能是負數";
        if (Canister.PrePurgeCycles is < 1 or > 200 || Canister.PostPurgeCycles is < 1 or > 200) yield return "canister.prePurgeCycles / postPurgeCycles 需在 1–200";
        if (!(Canister.PumpTorr > 0) || !(Canister.FillTorr > Canister.PumpTorr) || Canister.FillTorr > 700) yield return "canister 壓力設定錯誤（需 700 ≥ fillTorr > pumpTorr > 0）";
        if (Canister.CoolBelowDegC is < 15 or > 200) yield return "canister.coolBelowDegC 需在 15–200";
        if (Canister.LeakMeasureS is < 10 or > 3600) yield return "canister.leakMeasureS 需在 10–3600";
        if (Gauges.Find(Gauges.PmInterlockGauge) is null) yield return $"gauges.pmInterlockGauge 指到不存在的壓力計 {Gauges.PmInterlockGauge}";
        if (ThrottleValve.GaugeFullScaleTorr is < 0.1 or > 1000) yield return "throttleValve.gaugeFullScaleTorr 需在 0.1–1000";
        if (ThrottleValve.AtSetpointTolPct is <= 0 or > 50) yield return "throttleValve.atSetpointTolPct 需在 0–50";
        if (GasDetectors.Count > 3) yield return "gasDetectors 最多 3 台（主控板硬線 DI 只留 3 台）";
        foreach (var (g, i) in GasDetectors.Select((g, i) => (g, i)))
        {
            if (g.Gases.Count > 4) yield return $"gasDetectors[{i}].gases 最多 4 個通道";
            if (g.Port is < 1 or > 65535) yield return $"gasDetectors[{i}].port 需在 1–65535";
            if (g.PollMs is < 200 or > 60000) yield return $"gasDetectors[{i}].pollMs 需在 200–60000";
        }
    }

    /// <summary>互鎖預檢用的參數（同主控板 HR IL_*）。</summary>
    public InterlockSettings ToInterlockSettings() => new()
    {
        SvMode = Interlock.SvOpenMode,
        SvBelowTorr = Interlock.SvBelowTorr,
        SvMaxDiffTorr = Interlock.SvMaxDiffMtorr / 1000.0,
        LoadlockZEnabled = Interlock.LoadlockZEnabled,
        ProcessMode = Process.DefaultMode,
    };
}

public sealed record MainBoardConfig
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 502;
    public byte UnitId { get; init; } = 1;
    public int PollMs { get; init; } = 50;
}

public sealed record SlotConfig
{
    public int Slot { get; init; }
    public string Type { get; init; } = "";
}

public sealed record LoadlockConfig
{
    public int CommandTimeoutMs { get; init; } = 75000;
}

public sealed record InterlockConfig
{
    public SvOpenMode SvOpenMode { get; init; } = SvOpenMode.Below;
    public double SvBelowTorr { get; init; } = 1.0;
    public int SvMaxDiffMtorr { get; init; } = 50;
    public double LoadlockJumpTorr { get; init; } = 10;
    public bool LoadlockZEnabled { get; init; } = true;
    public int LoadlockStaleMs { get; init; } = 500;
    public int ArmSafePosSteps { get; init; } = 5894;
    /// <summary>Turbo 沒有前級可承受的秒數（主控板 HR IL_FORELINE_OFF_MAX_S，5~600）：LL 粗抽暫關前級閥超過就停 LL 粗抽；
    /// 製程中前級壓力高隔離 Turbo 超過就停 Turbo。</summary>
    public int ForelineOffMaxS { get; init; } = 60;
    /// <summary>防 Turbo 回壓（2026-12-17）：前級警告值。GV 關（製程 Dry pump 抽）時超過 → 隔離 Turbo、製程繼續。0 = 不檢查。暫定，請依 Turbo 手冊修改。</summary>
    public double ForelineWarnTorr { get; init; } = 2.0;
    /// <summary>前級上限：GV 開（Turbo 抽腔體）時超過 → 關 GV、停 Turbo。0 = 不檢查。暫定。</summary>
    public double ForelineMaxTorr { get; init; } = 5.0;
    /// <summary>超過門檻要持續多久才動作（ms）。</summary>
    public int ForelineDebounceMs { get; init; } = 2000;
    /// <summary>開 Turbo GV 時 PM 壓力上限（Torr），0 = 不檢查。</summary>
    public double GvOpenMaxTorr { get; init; } = 1.0;
}

public sealed record GaugeConfig
{
    public GaugeModel Model { get; init; } = GaugeModel.None;
    public double FullScaleTorr { get; init; }
    public int Slot { get; init; }
    /// <summary>真空板 AI_RAW 第幾路（slot 3）。</summary>
    public int? AiIndex { get; init; }
    /// <summary>或直接指定暫存器名稱（例如製程板 MANOMETER_RAW）。</summary>
    public string? Register { get; init; }
}

public sealed record GaugesConfig
{
    public string PmInterlockGauge { get; init; } = "chamberConvectron";
    public GaugeConfig ChamberManometer { get; init; } = new();
    public GaugeConfig ChamberConvectron { get; init; } = new();
    public GaugeConfig ChamberIonGauge { get; init; } = new();
    public GaugeConfig ForelineConvectron { get; init; } = new();
    public GaugeConfig LoadlockGauge { get; init; } = new();

    public GaugeConfig? Find(string name) => name.ToLowerInvariant() switch
    {
        "chambermanometer" => ChamberManometer,
        "chamberconvectron" => ChamberConvectron,
        "chamberiongauge" => ChamberIonGauge,
        "forelineconvectron" => ForelineConvectron,
        "loadlockgauge" => LoadlockGauge,
        _ => null,
    };
}

public sealed record MfcChannelConfig
{
    public string Name { get; init; } = "";
    public string Use { get; init; } = "";
    public double FullScale { get; init; }
    public string Unit { get; init; } = "sccm";
}

public sealed record MfcConfig
{
    public List<MfcChannelConfig> Channels { get; init; } = new();
    /// <summary>人機「MFC 規格」存檔位置（2026-11-25）：有這個檔就以它為準，沒有就用上面的 channels。</summary>
    public string SpecPath { get; init; } = "data/mfc.json";
}

/// <summary>
/// MFC 規格（名稱 / 氣體、用途、滿刻度、單位）在人機設定（2026-11-25 使用者要求）。
/// 製程板只認 % 滿刻度，換算在 IPC，所以改滿刻度不用動韌體；改完立即生效（之後下的設定值照新滿刻度換算）。
/// </summary>
public static class MfcSpecs
{
    public const int Count = 8;
    private static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>讀檔；沒有檔案或內容不合格就用 config 的預設。</summary>
    public static List<MfcChannelConfig> Load(string path, IReadOnlyList<MfcChannelConfig> fallback)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<List<MfcChannelConfig>>(File.ReadAllText(path), Opt) is { Count: Count } a
                && !Validate(a).Any())
                return a;
        }
        catch (Exception) { /* 用預設 */ }
        return fallback.ToList();
    }

    public static IEnumerable<string> Validate(IReadOnlyList<MfcChannelConfig> ch)
    {
        if (ch.Count != Count) { yield return $"MFC 需 {Count} 組"; yield break; }
        for (int i = 0; i < ch.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(ch[i].Name)) yield return $"MFC {i + 1} 請填名稱";
            if (!(ch[i].FullScale > 0) || ch[i].FullScale > 1_000_000) yield return $"MFC {i + 1} 滿刻度需大於 0";
            if (string.IsNullOrWhiteSpace(ch[i].Unit)) yield return $"MFC {i + 1} 請填單位";
        }
    }

    public static void Save(string path, IReadOnlyList<MfcChannelConfig> ch)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(ch, Opt));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>兩版差異（記操作記錄用），例如「MFC 2 滿刻度 200 → 500」。</summary>
    public static List<string> Diff(IReadOnlyList<MfcChannelConfig> a, IReadOnlyList<MfcChannelConfig> b)
    {
        var d = new List<string>();
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            if (a[i].Name != b[i].Name) d.Add($"MFC {i + 1} 名稱 {a[i].Name} → {b[i].Name}");
            if (a[i].Use != b[i].Use) d.Add($"MFC {i + 1} 用途 {a[i].Use} → {b[i].Use}");
            if (a[i].FullScale != b[i].FullScale) d.Add($"MFC {i + 1} 滿刻度 {a[i].FullScale:0.###} → {b[i].FullScale:0.###}");
            if (a[i].Unit != b[i].Unit) d.Add($"MFC {i + 1} 單位 {a[i].Unit} → {b[i].Unit}");
        }
        return d;
    }
}

public sealed record HeaterChannelConfig
{
    public string Name { get; init; } = "";
    public double LimitDegC { get; init; }
    /// <summary>前驅物鋼瓶（一鍵升溫第 2 批）。null = 依名稱判斷（PRECURSOR1~n、BUBBLER）。</summary>
    public bool? Source { get; init; }
}

public sealed record HeatersConfig
{
    public List<HeaterChannelConfig> Channels { get; init; } = new();
    /// <summary>加熱常駐設定檔（HeaterPreset），斷電重開後用來比對 / 恢復。</summary>
    public string PresetPath { get; init; } = "data/heaters.json";
    /// <summary>一鍵升溫的溫度組合檔。</summary>
    public string ProfilesPath { get; init; } = "data/heater-profiles.json";
    /// <summary>一鍵升溫：單組超過幾分鐘沒到溫發警告（管路沒到溫時鋼瓶不升溫）。</summary>
    public double HeatUpTimeoutMin { get; init; } = 45;
    /// <summary>到溫判斷 ±°C。</summary>
    public double AtTempToleranceC { get; init; } = 3;
    /// <summary>一鍵降溫：鋼瓶降到原設定以下幾 °C 才關管路與腔體。</summary>
    public double CoolDownMarginC { get; init; } = 10;
}

/// <summary>傳片流程（TransferSequencer）。</summary>
public sealed record TransferConfig
{
    /// <summary>Heater module Process 位置（step，原點 = 下位）。實機位置待確認。</summary>
    public int HeaterProcessSteps { get; init; } = 20000;
    public ushort HeaterSpeedSps { get; init; } = 2000;
    public double HeaterTimeoutS { get; init; } = 60;
    public double LiftTimeoutS { get; init; } = 10;
    /// <summary>每個 SLK 動作（SV、手臂、Z）的逾時。</summary>
    public double LoadlockStepTimeoutS { get; init; } = 60;
    /// <summary>手臂伸到 PM 的位置（step，SLK ARM_PM），只用在總覽圖畫手臂長度。</summary>
    public int ArmPmSteps { get; init; } = 18420;
    /// <summary>晶圓位置檔（重開機讀回）。</summary>
    public string WaferMapPath { get; init; } = "data/wafer.json";
}

/// <summary>漏率測試（壓升法，LeakTestSequencer）。數值待依實機調整。</summary>
public sealed record LeakTestConfig
{
    /// <summary>用哪一顆量壓升：chamberIonGauge（WRG，可量到高真空）/ chamberManometer / chamberConvectron。</summary>
    public string Gauge { get; init; } = "chamberIonGauge";
    /// <summary>PM 腔體 + 管路體積（L），換算漏氣量 Q = 壓升速率 × V。</summary>
    public double ChamberVolumeL { get; init; } = 20;
    /// <summary>抽到這個壓力以下才開始測。</summary>
    public double StartBelowTorr { get; init; } = 5e-5;
    public double CrossoverTorr { get; init; } = 0.5;
    public double PumpTimeoutS { get; init; } = 1800;
    /// <summary>到 base 後再多抽幾秒（讓壁面放氣穩定）。</summary>
    public double PumpS { get; init; } = 60;
    /// <summary>關 GV 後先等幾秒才開始記錄（壓力計、閥動作穩定）。</summary>
    public double SettleS { get; init; } = 30;
    /// <summary>量測時間（秒）。</summary>
    public double MeasureS { get; init; } = 300;
    /// <summary>合格上限：壓升速率（mTorr/min）。</summary>
    public double LimitMtorrPerMin { get; init; } = 1.0;
    /// <summary>量測中壓力超過這個值就提前結束、判定大漏。</summary>
    public double AbortAboveTorr { get; init; } = 1e-2;
}

/// <summary>製程硬體：ALD 閥管路名稱、RF、O3（2026-11-12）。</summary>
public sealed record ProcessHwConfig
{
    /// <summary>V1~V7 接的管路預設名稱（配方編輯頁顯示用，例如 "TMA"、"N2 Purge"、"O3"）。人機改過就以 ValveNamesPath 的檔案為準。</summary>
    public List<string> AldValveNames { get; init; } = ["", "", "", "", "", "", ""];
    /// <summary>實機裝了幾顆 ALD 閥（1~7，2026-11-25 本機 6 顆）：人機只顯示 / 只能勾前幾顆，配方用到超過的閥會擋。製程板暫存器仍是 V1~V7。</summary>
    public int AldValveCount { get; init; } = 7;
    /// <summary>人機「閥管路名稱」存檔位置。</summary>
    public string ValveNamesPath { get; init; } = "data/ald-valves.json";
    /// <summary>RF 功率上限（W），0 = 沒有這台。預計鎧泰 600 W / 300 W。</summary>
    public double Rf1MaxW { get; init; } = 600;
    public double Rf2MaxW { get; init; } = 300;
    /// <summary>RF 逐步開關已接上（製程板 RF_ON 輸出 + 主控板 UART 設功率）。硬體確認前為 false：含 RF 的配方可以編輯，但不能執行。</summary>
    public bool RfReady { get; init; }
    /// <summary>O3 產生器控制已接上。硬體確認前為 false。</summary>
    public bool O3Ready { get; init; }
    /// <summary>第一次開機（沒有 ModePath 檔）用的製程模式；null = 不給預設，要工程師先選。之後以人機切換存的檔為準。</summary>
    public ProcessMode? DefaultMode { get; init; } = ProcessMode.Peald;
    /// <summary>目前製程模式存檔位置（人機切換時寫入）。</summary>
    public string ModePath { get; init; } = "data/process-mode.json";
    /// <summary>跑配方前比對製程板 KIT_ID 與模式設定。KIT_ID 編碼插頭接好前可暫設 false（只比對模式與配方）。</summary>
    public bool RequireKitId { get; init; } = true;

    public string ValveLabel(int v) => ValveNames.Label(AldValveNames, v);
}

/// <summary>ALD 閥 V1~V7 的管路名稱（人機可改，存成 JSON 字串陣列）。</summary>
public static class ValveNames
{
    public static string Label(IReadOnlyList<string> names, int v)
        => v < names.Count && names[v].Trim().Length > 0 ? $"V{v + 1} {names[v].Trim()}" : $"V{v + 1}";

    /// <summary>讀檔；沒有檔案或格式錯誤就用 config 的預設。</summary>
    public static string[] Load(string path, IReadOnlyList<string> fallback)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) is { Length: 7 } a)
                return a.Select(x => x ?? "").ToArray();
        }
        catch (Exception) { /* 用預設 */ }
        return Enumerable.Range(0, 7).Select(i => i < fallback.Count ? fallback[i] : "").ToArray();
    }

    public static void Save(string path, IReadOnlyList<string> names)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(names.Select(x => x.Trim()).ToArray(),
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>一鍵復原與中斷點（規格書 3.4）。</summary>
public sealed record RecoveryConfig
{
    public string CheckpointPath { get; init; } = "data/checkpoint.json";
    public string ChamberStatePath { get; init; } = "data/chamber.json";
    /// <summary>ALD 每幾個 cycle 寫一次中斷點。</summary>
    public int CheckpointEveryCycles { get; init; } = 10;
    /// <summary>清除殘氣：開 ALD VALVE PURGE 與吹掃 MFC 的秒數（0 = 不吹掃，直接抽氣）。</summary>
    public double PurgeS { get; init; } = 60;
    /// <summary>吹掃用 MFC 通道（1~8，0 = 不開 MFC，只開 ALD VALVE PURGE）。</summary>
    public int PurgeMfc { get; init; }
    /// <summary>吹掃流量（MFC 設定單位）。</summary>
    public double PurgeFlow { get; init; }
    /// <summary>抽到多少 Torr 算完成（基礎壓力）。</summary>
    public double BaseTorr { get; init; } = 5e-3;
    public double PumpTimeoutS { get; init; } = 1800;
}

/// <summary>換鋼瓶程序（2026-12-17，保養頁）的清管 / 驗漏參數。數值為暫定，依前驅物與實機調整。</summary>
public sealed record CanisterConfig
{
    /// <summary>6 口鋼瓶設定與更換紀錄。</summary>
    public string Path { get; init; } = "data/canisters.json";
    /// <summary>換鋼瓶進行中狀態（斷電後可續做）。</summary>
    public string ChangePath { get; init; } = "data/canister-change.json";
    public int PrePurgeCycles { get; init; } = 20;
    public int PostPurgeCycles { get; init; } = 10;
    /// <summary>清管抽真空到多少 Torr（經 ALD 閥、Chamber 粗抽、Dry pump）。</summary>
    public double PumpTorr { get; init; } = 0.1;
    /// <summary>抽到之後再抽幾秒。</summary>
    public double PumpHoldS { get; init; } = 30;
    /// <summary>充 N2（載氣 MFC 經旁通閥）到多少 Torr（看 Chamber 壓力）。</summary>
    public double FillTorr { get; init; } = 20;
    /// <summary>載氣流量（MFC 設定單位）。</summary>
    public double CarrierFlow { get; init; } = 200;
    /// <summary>鋼瓶降到幾 °C 以下才准拆。</summary>
    public double CoolBelowDegC { get; init; } = 40;
    /// <summary>驗漏（升壓率）量測秒數與上限。</summary>
    public double LeakMeasureS { get; init; } = 120;
    public double LeakLimitMtorrPerMin { get; init; } = 1.0;
    /// <summary>自動步驟中單一等待（抽 / 充 / 降溫 / 升溫）的逾時。</summary>
    public double StepTimeoutS { get; init; } = 1800;
}

/// <summary>人機設定。</summary>
public sealed record HmiConfig
{
    /// <summary>
    /// 第一次啟動（帳號資料庫沒有任何帳號）時建立的 admin 出廠密碼，只存雜湊：
    /// "pbkdf2-sha256$次數$salt(base64)$hash(base64)"，用 <c>AldChamber --hash-password 密碼</c> 產生。空白 = 密碼 admin。
    /// </summary>
    public string DefaultAdminPasswordHash { get; init; } = "";
    /// <summary>幾分鐘沒有操作自動登出。</summary>
    public int IdleLogoutMinutes { get; init; } = 30;
    /// <summary>機台序號（原廠服務碼用，也顯示在系統頁）。</summary>
    public string MachineSerial { get; init; } = "";
    /// <summary>
    /// 原廠服務碼金鑰（設備商保管，出貨時寫入）。空白 = 不能用原廠服務登入。
    /// 當天服務碼 = HMAC-SHA256(金鑰, 序號|日期) 取 8 位數字，見 Ald.Core.ServiceCode。
    /// </summary>
    public string ServiceKey { get; init; } = "";
    /// <summary>Chuck 超過這個溫度時 Vent / 中止算危險動作（確認視窗要勾「我已確認」）。</summary>
    public double VentHotDegC { get; init; } = 80;
}

public sealed record DataLogConfig
{
    public string Path { get; init; } = "data/ald.db";
    public int IntervalMs { get; init; } = 1000;
    public int KeepDays { get; init; } = 90;
}
