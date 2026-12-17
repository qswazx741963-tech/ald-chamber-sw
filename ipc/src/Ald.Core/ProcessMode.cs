using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ald.Core;

/// <summary>
/// 製程模式（2026-12-15 使用者定案「機型設定＋硬體確認＋配方標記」）：
/// 同一台 PM 可以裝 PEALD（RF 電漿）或 O3（O3 產生器 → ALD 閥）硬體。三道檢查一致才能跑配方：
/// 1. 機型設定：工程師在 OFFLINE 切換，存在 data/process-mode.json（記誰、何時切的）。
/// 2. 硬體確認：製程板 DI KIT_ID0/1（PM 上製程模組的編碼插頭）回報實際裝的是哪一種。
/// 3. 配方標記：配方檔頭 processType 必須跟目前模式相同。
/// 之後加第三種模式：這裡加一個列舉值、KIT_ID 加一種編碼、人機選單會自動多一項。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProcessMode { Peald, O3 }

/// <summary>製程板 KIT_ID0/1 讀到的製程模組。None = 兩線都沒接（未裝或斷線），Invalid = 兩線都接（編碼錯誤）。</summary>
public enum ProcessKit { None, Peald, O3, Invalid }

/// <summary>目前的製程模式。Mode = null 表示未設定或設定檔讀不懂：一律不能跑配方，要工程師重新選。</summary>
public sealed record ProcessModeState(ProcessMode? Mode, string ChangedBy, DateTime? ChangedAtUtc, string Note = "");

public static class ProcessModes
{
    public static readonly ProcessMode[] All = Enum.GetValues<ProcessMode>();

    public static string Text(ProcessMode? m) => m switch
    {
        ProcessMode.Peald => "PEALD",
        ProcessMode.O3 => "O3",
        _ => "未設定",
    };

    public static string Text(ProcessKit k) => k switch
    {
        ProcessKit.Peald => "PEALD 模組",
        ProcessKit.O3 => "O3 模組",
        ProcessKit.Invalid => "編碼錯誤（KIT_ID0、KIT_ID1 同時導通）",
        _ => "沒有偵測到模組（未安裝或 KIT_ID 線斷）",
    };

    /// <summary>KIT_ID 編碼：01 = PEALD、10 = O3、00 = 沒有、11 = 錯誤。用兩條線是為了斷線時不會被當成某一種模式。</summary>
    public static ProcessKit KitFromBits(bool id0, bool id1) => (id0, id1) switch
    {
        (true, false) => ProcessKit.Peald,
        (false, true) => ProcessKit.O3,
        (false, false) => ProcessKit.None,
        _ => ProcessKit.Invalid,
    };

    public static ProcessKit KitFor(ProcessMode m) => m == ProcessMode.O3 ? ProcessKit.O3 : ProcessKit.Peald;

    /// <summary>舊配方（沒有 processType）判斷是哪一種：有用 O3 → O3，其他 → PEALD。</summary>
    public static ProcessMode Infer(ProcessRecipe r) => r.AldSegments.Any(g => g.O3SetPct > 0) || r.Steps.Any(s => s.O3Pct > 0) ? ProcessMode.O3 : ProcessMode.Peald;

    /// <summary>切換模式前的檢查；回傳不能切的原因（空 = 可以）。</summary>
    /// <param name="rfControlled">RF 已由本系統控制（config process.rfReady）。這時要讀得到 RF 實際狀態才能確認 RF 已關，讀不到就不准切（fail closed）。</param>
    public static List<string> SwitchProblems(UserRole role, ControlMode control, bool busy, MachineSnapshot s,
                                              ProcessMode? current, ProcessMode target, bool rfControlled = false)
    {
        var e = new List<string>();
        if (!Access.Can(role, Permission.SwitchProcessMode)) e.Add($"需要{Access.Text(Access.Required(Permission.SwitchProcessMode))}以上登入");
        if (control != ControlMode.Offline) e.Add("ONLINE 時不能切換，請先 Go Offline");
        if (busy) e.Add("有流程正在執行");
        if (s.AldRunning) e.Add("ALD 執行中");
        if (s.RfOn) e.Add("RF 還開著");
        else if (rfControlled && !s.RfStatusKnown) e.Add("讀不到 RF 實際狀態，無法確認 RF 已關（RF 狀態回報接上前不能切換）");
        if (current == target) e.Add($"目前已經是 {Text(target)} 模式");
        return e;
    }

    /// <summary>
    /// 跑配方前三方一致檢查（模式設定、硬體 KIT_ID、配方 processType），加上 RF / O3 控制是否已接上。
    /// 回傳不能跑的原因（空 = 可以）。流程引擎開始前、人機按執行前都會呼叫。
    /// 沒有 ALD 段的配方（PM 抽真空 / 回填、漏率測試抽氣、AutoRun 的前後輔助流程）不碰 RF / O3，任何模式都能跑。
    /// </summary>
    public static List<string> RunProblems(ProcessModeState state, ProcessRecipe r, MachineSnapshot s, ProcessHwConfig hw)
    {
        var e = new List<string>();
        if (!r.AldSegments.Any()) return e;
        if (state.Mode is not { } mode)
        {
            e.Add("製程模式未設定（請工程師在 OFFLINE 選 PEALD / O3）" + (state.Note.Length > 0 ? $"：{state.Note}" : ""));
            return e;
        }
        var type = r.ProcessType ?? Infer(r);
        if (type != mode)
            e.Add($"配方是 {Text(type)} 製程，機台目前是 {Text(mode)} 模式");
        if (hw.RequireKitId && s.Connected && s.Kit != KitFor(mode))
            e.Add($"硬體確認不符：模式設定 {Text(mode)}，但 PM 上偵測到{Text(s.Kit)}");
        if (r.AldSegments.Any(g => g.UsesRf) && !hw.RfReady) e.Add("配方有 RF 步驟，但 RF 控制還沒接上（硬體確認後才能執行）");
        if ((r.AldSegments.Any(g => g.O3SetPct > 0) || r.Steps.Any(x => x.O3Pct > 0)) && !hw.O3Ready) e.Add("配方有用 O3，但 O3 產生器控制還沒接上（硬體確認後才能執行）");
        return e;
    }
}

/// <summary>
/// 目前製程模式的存檔（data/process-mode.json）。
/// 沒有檔案（第一次開機）= 用 config process.defaultMode；檔案讀不懂 = 未設定，不猜。寫檔先寫暫存檔再取代。
/// </summary>
public sealed class ProcessModeStore
{
    private sealed record FileData(int SchemaVersion, ProcessMode Mode, string ChangedBy, DateTime? ChangedAtUtc);
    private static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string? _path;
    private readonly object _lock = new();

    public ProcessModeState State { get; private set; }
    public event Action<ProcessModeState>? Changed;

    private ProcessModeStore(string? path, ProcessModeState state) { _path = path; State = state; }

    /// <summary>不存檔（測試、模擬用）。</summary>
    public static ProcessModeStore InMemory(ProcessMode? mode) => new(null, new(mode, "", null));

    public static ProcessModeStore Load(string path, ProcessMode? defaultMode)
    {
        if (!File.Exists(path))
            return new(path, new(defaultMode, "", null, defaultMode is null ? "沒有設定檔，config 也沒有預設模式" : "第一次開機，使用 config 預設模式"));
        try
        {
            var json = File.ReadAllText(path);
            DataFormat.Check(json, DataFormat.ProcessMode, "製程模式設定檔");
            var d = JsonSerializer.Deserialize<FileData>(json, Opt) ?? throw new FormatException("檔案是空的");
            if (!Enum.IsDefined(d.Mode)) throw new FormatException($"模式值 {(int)d.Mode} 不認得");
            return new(path, new(d.Mode, d.ChangedBy ?? "", d.ChangedAtUtc));
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException)
        {
            return new(path, new(null, "", null, $"製程模式設定檔讀取失敗（{ex.Message}）"));
        }
    }

    /// <summary>切換模式並存檔（呼叫前先用 ProcessModes.SwitchProblems 檢查）。</summary>
    public void Set(ProcessMode mode, string user)
    {
        ProcessModeState st;
        lock (_lock)
        {
            st = new ProcessModeState(mode, user, DateTime.UtcNow);
            if (_path is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new FileData(DataFormat.ProcessMode, mode, user, st.ChangedAtUtc), Opt));
                File.Move(tmp, _path, overwrite: true);
            }
            State = st;
        }
        Changed?.Invoke(st);
    }
}
