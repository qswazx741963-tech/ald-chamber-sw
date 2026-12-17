using System.Text.Json;
using Ald.Core;
using Avalonia.Controls;

namespace Ald.Hmi;

/// <summary>
/// 警報分頁：左邊目前警報，右邊選一筆顯示處置說明（規格書 4.2）。
/// 說明來自警報目錄檔 data/alarms.json（{"警報碼": {"cause": "...", "action": "...", "reset": true}}，可逐步補齊）；
/// 目錄沒有的警報碼依來源給通用處置。
/// </summary>
public partial class MainWindow
{
    private sealed record AlarmHelpEntry(string Cause = "", string Action = "", bool Reset = false, string Page = "");
    private Dictionary<string, AlarmHelpEntry> _alarmCatalog = new(StringComparer.OrdinalIgnoreCase);
    private List<AlarmInfo?> _alarmRows = new();
    private List<string> _alarmTexts = new();

    private void WireAlarmHelp()
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_m?.Config.DataLog.Path ?? "data/ald.db")) ?? ".", "alarms.json");
        try
        {
            if (File.Exists(path))
                _alarmCatalog = JsonSerializer.Deserialize<Dictionary<string, AlarmHelpEntry>>(File.ReadAllText(path), JsonFile.Options)
                                ?? _alarmCatalog;
        }
        catch (Exception e) when (e is JsonException or IOException) { _alarmLog?.Add("警報", "Warning", $"警報目錄檔讀取失敗：{e.Message}", evt: "EVENT"); }
        var lst = C<ListBox>("LstActive");
        lst.SelectionChanged += (_, _) => ShowAlarmHelp(lst.SelectedIndex);
        C<Button>("BtnGoEvents").Click += (_, _) => GoTab("Event Log");
    }

    private void RenderAlarmList()
    {
        var rows = new List<AlarmInfo?>();
        var texts = new List<string>();
        foreach (var a in _m!.Alarms.Active.OrderByDescending(a => a.Info.Level))
        {
            rows.Add(a.Info);
            texts.Add($"{(a.Acked ? "  " : "● ")}{a.Since:HH:mm:ss} [{Lv2(a.Info.Level)}] {a.Info.Code} {a.Info.Source}：{a.Info.Message}{(a.Acked ? "" : "（未確認）")}");
        }
        foreach (var a in _m.Alarms.Latched)
        {
            rows.Add(a.Info);
            texts.Add($"● {a.Since:HH:mm:ss} [已消失] {a.Info.Code} {a.Info.Source}：{a.Info.Message}（未確認）");
        }
        if (_seqFault) { rows.Add(null); texts.Add("● [流程] 流程異常停止（未確認，詳見 Event Log）"); }
        if (texts.SequenceEqual(_alarmTexts)) return;   // 沒變就不重設（保留選取）
        var lst = C<ListBox>("LstActive");
        int keep = lst.SelectedIndex;
        _alarmRows = rows;
        _alarmTexts = texts;
        lst.ItemsSource = texts;
        lst.SelectedIndex = keep >= 0 && keep < texts.Count ? keep : texts.Count > 0 ? 0 : -1;
        if (texts.Count == 0) C<TextBlock>("TxtAlarmHelp").Text = "目前沒有警報";
    }

    private static string Lv2(AlarmLevel l) => l == AlarmLevel.Alarm ? "異常" : l == AlarmLevel.Warning ? "警告" : "訊息";

    private void ShowAlarmHelp(int i)
    {
        var t = C<TextBlock>("TxtAlarmHelp");
        if (i < 0 || i >= _alarmRows.Count) { t.Text = "選一筆警報看說明"; return; }
        var a = _alarmRows[i];
        if (a is null)
        {
            t.Text = "流程異常停止\n\n處置：\n1. 到 Event Log 看停在哪一步、原因。\n2. 排除原因後按上方 🔕 確認。\n3. 製程中斷的話，主頁面上方黃條按「一鍵復原」。";
            return;
        }
        if (_alarmCatalog.TryGetValue(a.Code, out var h))
        {
            t.Text = $"{a.Code}　{Lv2(a.Level)}　{a.Source}\n{a.Message}\n\n可能原因：\n{h.Cause}\n\n處置：\n{h.Action}" +
                     (h.Reset ? "\n\n排除後需要按 Reset。" : "") + (h.Page.Length > 0 ? $"\n相關頁面：{h.Page}" : "");
            return;
        }
        string generic = a.Source switch
        {
            "通訊" or "主控板" or "系統" => "檢查 IPC 與主控板的網路線、主控板電源；主控板斷線時機台會自己進安全狀態。",
            "Loadlock" => "檢查 SLK 控制器電源與 RS-485 線；到 Loadlock 分頁看狀態。",
            "加熱板" or "加熱" => "到 PM 分頁加熱表看哪一組偏差或熱電偶斷線；檢查熱電偶接頭與 SSR。",
            "真空板" or "真空" => "到 PM 分頁看真空閥 / 泵的命令與實際是否一致、互鎖是否擋下；檢查泵與壓力計。",
            "馬達板" or "馬達" => "檢查 Heater module / Wafer lift 是否卡住、原點感測器；到 PM 分頁手動操作。",
            "製程板" => "檢查 ALD 閥、MFC 回授與氣源壓力。",
            _ => "看 Event Log 這段時間的紀錄找原因。",
        };
        t.Text = $"{a.Code}　{Lv2(a.Level)}　{a.Source}\n{a.Message}\n\n通用處置（警報目錄檔還沒寫這個警報碼）：\n{generic}\n\n" +
                 "排除後按上方 🔕 確認；若機台在安全狀態，再按 Reset。";
    }
}

public partial class MainWindow
{
    /// <summary>Event Log 明細用：警報目錄有這個代碼就回處置說明。</summary>
    private string AlarmHelpText(string code, string source) =>
        _alarmCatalog.TryGetValue(code, out var h) ? h.Action.Replace("\n", " ") : "";
}
