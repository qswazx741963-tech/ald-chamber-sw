using System.Text.Json;

namespace Ald.Core;

/// <summary>
/// JSON 檔案格式版本（50 年壽命審查 2026-12-15）。
///
/// 規則（所有 JSON 資料檔：配方、machine.json、wafer.json、heaters.json、process-mode.json）：
/// 1. 檔案最上層有 "schemaVersion"（整數）。沒有這個欄位 = 第 1 版（加入版本制度之前的檔）。
/// 2. 讀檔先看版本：比程式支援的新 → 拒讀（不猜、不覆蓋，避免舊程式把新檔存壞）；
///    比較舊 → 在記憶體裡升級到目前版本，存檔時寫目前版本。
/// 3. 欄位只加不改：改名或改意義一律升版本號，並在讀檔處加升級步驟；已發布的升級步驟不改。
/// 4. 單位寫在欄位名稱（…Torr、…DegC、…S、…Ms），時間用 ISO 8601 含時區。
/// 各檔規格見 docs/interfaces/data-formats.md。
/// </summary>
public static class DataFormat
{
    public const string Field = "schemaVersion";

    /// <summary>配方：1 = 單一 "ald"（舊）/ 無版本欄位；2 = 多段 "segments" + 版本欄位；3 = 加 "processType"（PEALD / O3）；
    /// 4 = 步驟清單 "steps"（抽真空 / 確認溫度 / 通氣 / ALD / 回填，2026-11-24 人機配方表改版）；
    /// 5 = 通用步驟（end / pumping / valves / purge / rf / o3Pct 每步自由設定）+ 重複區段 "loops"，ALD 步驟展開成區段（2026-12-17）；
    /// 6 = 步驟加 "throttle"（控壓閥 mode / value，沒有 = 沿用，2026-12-17）。第 5 版直接讀（沒有欄位 = 沿用）。</summary>
    public const int Recipe = 6;
    public const int MachineConfig = 1;
    public const int WaferMap = 1;
    public const int HeaterPreset = 1;
    /// <summary>data/process-mode.json（目前製程模式 PEALD / O3）。</summary>
    public const int ProcessMode = 1;
    /// <summary>data/checkpoint.json（製程中斷點，一鍵復原用）。</summary>
    public const int Checkpoint = 1;
    /// <summary>data/chamber.json（Chamber 維修狀態）。</summary>
    public const int ChamberState = 1;
    /// <summary>data/heater-profiles.json（一鍵升溫的溫度組合）。</summary>
    public const int HeaterProfiles = 1;
    /// <summary>鋼瓶設定與更換紀錄（data/canisters.json）、換鋼瓶進行中狀態（data/canister-change.json），2026-12-17。</summary>
    public const int Canisters = 1;
    /// <summary>批次中斷點（data/batch.json），2026-12-17。</summary>
    public const int BatchCheckpoint = 1;

    private static readonly JsonDocumentOptions DocOpt = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>讀出檔案的格式版本（沒有欄位 = 1），並檢查程式看得懂。</summary>
    /// <exception cref="FormatException">版本比程式新、或欄位不是正整數。</exception>
    public static int Check(string json, int supported, string what)
    {
        using var doc = JsonDocument.Parse(json, DocOpt);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return 1;
        JsonElement el = default;
        bool found = false;
        foreach (var p in doc.RootElement.EnumerateObject())
            if (string.Equals(p.Name, Field, StringComparison.OrdinalIgnoreCase)) { el = p.Value; found = true; break; }
        if (!found) return 1;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var v) || v < 1)
            throw new FormatException($"{what} 的 {Field} 不是正整數");
        if (v > supported)
            throw new FormatException($"{what} 是第 {v} 版格式，這版程式只看得懂到第 {supported} 版；請改用較新版程式開啟（檔案未被修改）。");
        return v;
    }
}
