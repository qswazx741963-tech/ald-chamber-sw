using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace Ald.Hmi;

/// <summary>
/// Config 頁（規格書 4.x，2026-12-15 定案權限）：依 config/machine.json 的區塊分類編輯。
/// - 互鎖 / 主控板通訊 / 槽位 / Loadlock / 看門狗 / 壓力計 = 原廠服務；加熱 / MFC / 製程 / 傳片 / 漏率 / 燈塔 / 復原 / 換鋼瓶 = 工程師；人機 / 記錄 = 管理員。
/// - 都要 OFFLINE、沒有流程。存檔前：整份檢查（MachineConfig.Parse）→ 列出差異確認 → 舊檔備份到 config/history → 寫檔 → 立即套用（部分要重開人機）。
/// - 密碼雜湊、原廠服務金鑰不顯示。檔案裡 "_欄位" 是說明，顯示成提示文字。
/// </summary>
public partial class MainWindow
{
    public string ConfigPath { get; set; } = Path.Combine("config", "machine.json");

    private sealed record CfgSection(string Key, string Name, UserRole Role, bool Restart, string Note = "");

    private static readonly CfgSection[] CfgSections =
    {
        new("interlock", "互鎖參數", UserRole.Service, false, "主控板互鎖門檻（SV 壓力、手臂安全位、前級壓力）。改完會馬上寫進主控板。"),
        new("mainBoard", "主控板通訊", UserRole.Service, true),
        new("slots", "槽位 / 執行板", UserRole.Service, true),
        new("loadlock", "Loadlock", UserRole.Service, false),
        new("watchdogMs", "看門狗", UserRole.Service, false, "IPC 多久沒心跳，主控板就進安全狀態（ms）。"),
        new("gauges", "壓力計", UserRole.Service, false),
        new("heaters", "加熱", UserRole.Engineer, false, "各組名稱、上限溫度。"),
        new("mfc", "MFC", UserRole.Engineer, true, "這裡是出廠預設；平常改 MFC 規格用 Recipe 頁的「MFC 規格…」（存 data/mfc.json，馬上生效）。"),
        new("process", "製程硬體", UserRole.Engineer, false),
        new("transfer", "傳片", UserRole.Engineer, false),
        new("leakTest", "漏率測試", UserRole.Engineer, false),
        new("tower", "燈塔", UserRole.Engineer, false),
        new("recovery", "一鍵復原", UserRole.Engineer, false),
        new("canister", "換鋼瓶", UserRole.Engineer, false),
        new("hmi", "人機", UserRole.Admin, true),
        new("dataLog", "資料記錄", UserRole.Admin, true),
    };

    private static readonly HashSet<string> CfgHidden = new() { "hmi.defaultAdminPasswordHash", "hmi.serviceKey" };

    private JsonObject? _cfgOrig, _cfgWork;
    private string _cfgSel = "interlock";
    private string _cfgFilter = "";
    private StackPanel? _cfgRows;
    private TextBlock? _cfgMsg, _cfgHead;
    private ListBox? _cfgList;
    private Button? _cfgSave, _cfgUndo;

    private static readonly JsonSerializerOptions CfgJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private void WireConfig()
    {
        var host = C<Border>("HostCfg");
        var root = new DockPanel();

        var left = new DockPanel { Width = 230, Margin = new(0, 0, 8, 0) };
        var lh = new Border { Background = new SolidColorBrush(Color.Parse("#2B3D50")), Padding = new(10, 6), Child = new TextBlock { Text = "設定分類", Foreground = Brushes.White, FontWeight = FontWeight.Bold } };
        DockPanel.SetDock(lh, Dock.Top);
        left.Children.Add(lh);
        _cfgList = new ListBox { FontSize = 13 };
        _cfgList.SelectionChanged += (_, _) =>
        {
            if (_cfgList.SelectedIndex >= 0) { _cfgSel = CfgSections[_cfgList.SelectedIndex].Key; BuildCfgRows(); }
        };
        left.Children.Add(_cfgList);
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);

        var top = new StackPanel { Spacing = 6, Margin = new(0, 0, 0, 6) };
        _cfgHead = new TextBlock { FontSize = 16, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
        top.Children.Add(_cfgHead);
        var bar = new WrapPanel();
        var search = new TextBox { Width = 220, Watermark = "搜尋欄位（全部分類）", Margin = new(0, 0, 8, 4) };
        search.TextChanged += (_, _) => { _cfgFilter = (search.Text ?? "").Trim(); BuildCfgRows(); };
        bar.Children.Add(search);
        _cfgSave = new Button { Content = "檢查並存檔…", Background = new SolidColorBrush(Color.Parse("#1565C0")), Foreground = Brushes.White, Margin = new(0, 0, 8, 4) };
        _cfgSave.Click += async (_, _) => await SaveConfig();
        _cfgUndo = new Button { Content = "還原未存的修改", Margin = new(0, 0, 8, 4) };
        _cfgUndo.Click += (_, _) => { LoadConfigDoc(); BuildCfgRows(); };
        var exp = new Button { Content = "匯出…", Margin = new(0, 0, 8, 4) };
        exp.Click += async (_, _) => await ExportConfig();
        var imp = new Button { Content = "匯入…", Margin = new(0, 0, 8, 4) };
        imp.Click += async (_, _) => await ImportConfig();
        var mfc = new Button { Content = "MFC 規格…", Margin = new(0, 0, 8, 4) };
        mfc.Click += (_, _) => { GoTab("Recipe"); _status = "MFC 規格：按 Recipe 頁下方的「MFC 規格…」"; };
        var vn = new Button { Content = "ALD 閥名稱…", Margin = new(0, 0, 8, 4) };
        vn.Click += (_, _) => { GoTab("PM Chamber"); _status = "ALD 閥名稱：在 PM 分頁點 ALD 閥圖示，小窗裡改名稱"; };
        foreach (var b in new Control[] { _cfgSave, _cfgUndo, exp, imp, mfc, vn }) bar.Children.Add(b);
        top.Children.Add(bar);
        _cfgMsg = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#4A5866")) };
        top.Children.Add(_cfgMsg);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        _cfgRows = new StackPanel { Spacing = 2 };
        root.Children.Add(new ScrollViewer { Content = _cfgRows, Background = Brushes.White });
        host.Child = root;

        LoadConfigDoc();
        RefreshCfgList();
        _cfgList.SelectedIndex = 0;
    }

    private void LoadConfigDoc()
    {
        try
        {
            _cfgOrig = JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
            _cfgWork = _cfgOrig.DeepClone().AsObject();
            if (_cfgMsg is not null) _cfgMsg.Text = $"檔案：{Path.GetFullPath(ConfigPath)}";
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            _cfgOrig = _cfgWork = null;
            if (_cfgMsg is not null) _cfgMsg.Text = $"讀不到設定檔 {ConfigPath}：{e.Message}";
        }
    }

    private bool CfgCanEdit(CfgSection sec, out string why)
    {
        why = "";
        if (_role < sec.Role) why = $"要「{Access.Text(sec.Role)}」以上才能改";
        else if (_mode != ControlMode.Offline) why = "要先切 OFFLINE";
        else if (Busy || CanActive) why = "有流程在執行";
        return why.Length == 0;
    }

    private UserRole _cfgListRole = (UserRole)(-1);

    private void RefreshCfgList()
    {
        if (_cfgList is null) return;
        _cfgListRole = _role;
        int sel = _cfgList.SelectedIndex;
        _cfgList.ItemsSource = CfgSections.Select(x => $"{(_role >= x.Role ? "  " : "🔒")} {x.Name}{(x.Restart ? " ⟳" : "")}").ToList();
        _cfgList.SelectedIndex = sel;
    }

    /// <summary>葉節點清單：(路徑, 父節點, 鍵或索引, 值)。</summary>
    private static IEnumerable<(string Path, JsonNode Parent, object Key, JsonValue Value)> Leaves(JsonNode node, string path)
    {
        if (node is JsonObject o)
        {
            foreach (var (k, v) in o.ToList())
            {
                if (k.StartsWith('_') || v is null) continue;
                string p = path.Length == 0 ? k : $"{path}.{k}";
                if (v is JsonValue jv) yield return (p, o, k, jv);
                else foreach (var x in Leaves(v, p)) yield return x;
            }
        }
        else if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++)
            {
                var v = a[i];
                if (v is null) continue;
                string p = $"{path}[{i}]";
                if (v is JsonValue jv) yield return (p, a, i, jv);
                else foreach (var x in Leaves(v, p)) yield return x;
            }
        }
    }

    private static string? Note(JsonNode parent, object key) =>
        parent is JsonObject o && key is string k && o[$"_{k}"] is JsonValue c && c.TryGetValue<string>(out var t) ? t : null;

    private void BuildCfgRows()
    {
        if (_cfgRows is null) return;
        _cfgRows.Children.Clear();
        if (_cfgWork is null) return;
        var secs = _cfgFilter.Length > 0 ? CfgSections : CfgSections.Where(x => x.Key == _cfgSel).ToArray();
        var sec0 = CfgSections.First(x => x.Key == _cfgSel);
        _cfgHead!.Text = _cfgFilter.Length > 0 ? $"搜尋「{_cfgFilter}」" :
            $"{sec0.Name}（{Access.Text(sec0.Role)}以上{(sec0.Restart ? "；⟳ 存檔後要重開人機才生效" : "；存檔後馬上生效")}）{(sec0.Note.Length > 0 ? "\n" + sec0.Note : "")}";
        int n = 0;
        foreach (var sec in secs)
        {
            if (!_cfgWork.TryGetPropertyValue(sec.Key, out var node) || node is null) continue;
            bool can = CfgCanEdit(sec, out var why);
            var leaves = node is JsonValue v0 ? new[] { (sec.Key, (JsonNode)_cfgWork, (object)sec.Key, v0) } : Leaves(node, sec.Key).ToArray();
            foreach (var (path, parent, key, val) in leaves)
            {
                if (CfgHidden.Contains(path)) continue;
                if (_cfgFilter.Length > 0 && !path.Contains(_cfgFilter, StringComparison.OrdinalIgnoreCase)
                    && !(Note(parent, key) ?? "").Contains(_cfgFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (++n > 400) break;
                _cfgRows.Children.Add(CfgRow(path, parent, key, val, can, why));
            }
        }
        if (n == 0) _cfgRows.Children.Add(new TextBlock { Text = "沒有符合的欄位", Margin = new(10), Foreground = Brushes.Gray });
    }

    private Control CfgRow(string path, JsonNode parent, object key, JsonValue val, bool can, string why)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("360,260,*"), Margin = new(8, 2) };
        var name = new TextBlock { Text = path, FontFamily = new FontFamily("monospace"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        g.Children.Add(name);
        string orig = OrigText(path);
        Control editor;
        var kind = val.GetValueKind();
        void Set(JsonNode nv)
        {
            if (parent is JsonObject o) o[(string)key] = nv;
            else if (parent is JsonArray a) a[(int)key] = nv;
            name.Foreground = nv.ToJsonString() != orig ? new SolidColorBrush(Color.Parse("#E65100")) : Brushes.Black;
            name.FontWeight = nv.ToJsonString() != orig ? FontWeight.Bold : FontWeight.Normal;
        }
        if (kind is JsonValueKind.True or JsonValueKind.False)
        {
            var cb = new CheckBox { IsChecked = kind == JsonValueKind.True, IsEnabled = can };
            cb.IsCheckedChanged += (_, _) => Set(JsonValue.Create(cb.IsChecked == true));
            editor = cb;
        }
        else
        {
            var tb = new TextBox { Text = kind == JsonValueKind.String ? val.GetValue<string>() : val.ToJsonString(), IsEnabled = can, MinHeight = 26, Padding = new(4, 2), VerticalAlignment = VerticalAlignment.Center };
            bool num = kind == JsonValueKind.Number;
            tb.LostFocus += (_, _) =>
            {
                var t = (tb.Text ?? "").Trim();
                if (num)
                {
                    if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { tb.Text = val.ToJsonString(); _status = $"{path}：要填數字"; return; }
                    Set(d == Math.Floor(d) && Math.Abs(d) < 1e15 && !t.Contains('.') && !t.Contains('e', StringComparison.OrdinalIgnoreCase) ? JsonValue.Create((long)d) : JsonValue.Create(d));
                }
                else Set(JsonValue.Create(t));
            };
            editor = tb;
        }
        Grid.SetColumn(editor, 1);
        g.Children.Add(editor);
        var note = new TextBlock { Text = Note(parent, key) ?? (can ? "" : why), Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (!can && Note(parent, key) is not null) ToolTip.SetTip(editor, why);
        Grid.SetColumn(note, 2);
        g.Children.Add(note);
        return new Border { BorderBrush = new SolidColorBrush(Color.Parse("#E3E8EE")), BorderThickness = new(0, 0, 0, 1), Child = g };
    }

    private string OrigText(string path) =>
        _cfgOrig is null ? "" : Flatten(_cfgOrig).GetValueOrDefault(path, "");

    private static Dictionary<string, string> Flatten(JsonObject o)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in o)
        {
            if (k.StartsWith('_') || v is null) continue;
            if (v is JsonValue jv) d[k] = jv.ToJsonString();
            else foreach (var (p, _, _, x) in Leaves(v, k)) d[p] = x.ToJsonString();
        }
        return d;
    }

    private async Task SaveConfig()
    {
        if (_cfgWork is null || _cfgOrig is null || _m is null) return;
        var a = Flatten(_cfgOrig);
        var b = Flatten(_cfgWork);
        var diff = b.Where(x => a.GetValueOrDefault(x.Key) != x.Value).Select(x => (x.Key, Old: a.GetValueOrDefault(x.Key, "（無）"), New: x.Value)).ToList();
        if (diff.Count == 0) { _status = "Config：沒有修改"; return; }
        // 權限：每個改到的分類都要夠
        foreach (var (k, _, _) in diff)
        {
            var sec = CfgSections.FirstOrDefault(s => k == s.Key || k.StartsWith(s.Key + ".") || k.StartsWith(s.Key + "["));
            string why = "不在可編輯分類";
            if (sec is null || !CfgCanEdit(sec, out why)) { _status = $"不能存：{k} {why}"; return; }
        }
        string json = _cfgWork.ToJsonString(CfgJson);
        MachineConfig parsed;
        try { parsed = MachineConfig.Parse(json); }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { _cfgMsg!.Text = "檢查不通過，沒有存檔：" + e.Message; _status = "Config 檢查不通過"; return; }

        bool restart = diff.Any(d => CfgSections.Any(s => s.Restart && (d.Key == s.Key || d.Key.StartsWith(s.Key + ".") || d.Key.StartsWith(s.Key + "["))));
        var body = new StringBuilder($"共 {diff.Count} 項修改：\n");
        foreach (var (k, o, n) in diff.Take(20)) body.Append($"• {k}：{o} → {n}\n");
        if (diff.Count > 20) body.Append($"…另 {diff.Count - 20} 項\n");
        body.Append($"\n舊檔會備份到 config/history。{(restart ? "\n⟳ 有改到要重開人機才生效的項目。" : "存檔後馬上生效。")}");
        bool danger = diff.Any(d => d.Key.StartsWith("interlock") || d.Key.StartsWith("gauges") || d.Key.StartsWith("watchdog"));
        if (!await Confirm("存檔 Config", body.ToString(), danger)) return;
        try
        {
            var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ConfigPath))!, "history");
            Directory.CreateDirectory(dir);
            var bak = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(ConfigPath)}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(ConfigPath, bak, overwrite: true);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
            // 執行中的 config 保留目前 MFC 規格（data/mfc.json）與 --port 覆蓋
            _m.ApplyConfig(parsed with { Mfc = _m.Config.Mfc, MainBoard = _m.Config.MainBoard });
            foreach (var (k, o, n) in diff) _alarmLog?.Add(OpSource, "Warning", $"設定變更 {k}：{o} → {n}", evt: "CONFIG");
            _status = $"Config 已存檔（{diff.Count} 項）{(restart ? "，部分要重開人機才生效" : "")}";
            _cfgMsg!.Text = $"已存檔，備份：{bak}";
            LoadConfigDoc();
            BuildCfgRows();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _cfgMsg!.Text = "存檔失敗：" + e.Message;
        }
    }

    private async Task ExportConfig()
    {
        var sp = StorageProvider;
        if (!sp.CanSave) { _status = "這個平台不能選檔案"; return; }
        var f = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "匯出 Config", SuggestedFileName = $"machine-{DateTime.Now:yyyyMMdd}.json", DefaultExtension = "json",
        });
        if (f is null) return;
        await using var s = await f.OpenWriteAsync();
        await using var w = new StreamWriter(s, new UTF8Encoding(false));
        await w.WriteAsync(File.ReadAllText(ConfigPath));
        _status = $"Config 已匯出：{f.Name}";
    }

    /// <summary>匯入：讀進來放到編輯區（還沒存），按「檢查並存檔」才會套用；權限照各分類檢查。</summary>
    private async Task ImportConfig()
    {
        var sp = StorageProvider;
        if (!sp.CanOpen) { _status = "這個平台不能選檔案"; return; }
        var fs = await sp.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "匯入 Config（之後要按存檔）", AllowMultiple = false });
        if (fs.Count == 0) return;
        try
        {
            await using var s = await fs[0].OpenReadAsync();
            using var r = new StreamReader(s);
            var obj = JsonNode.Parse(await r.ReadToEndAsync(), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
            // 密碼雜湊 / 服務金鑰不從外部檔帶進來
            if (obj["hmi"] is JsonObject h && _cfgOrig?["hmi"] is JsonObject oh)
                foreach (var k in new[] { "defaultAdminPasswordHash", "serviceKey" }) h[k] = oh[k]?.DeepClone();
            _cfgWork = obj;
            BuildCfgRows();
            _cfgMsg!.Text = $"已載入 {fs[0].Name}（還沒存檔）：橘色是跟目前不同的欄位，確認後按「檢查並存檔…」。";
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { _cfgMsg!.Text = "匯入失敗：" + e.Message; }
    }

    private string _cfgCanShown = "";

    private void RenderConfig()
    {
        if (_cfgList is null) return;
        bool vis = C<Border>("HostCfg").IsEffectivelyVisible;
        if (_cfgListRole != _role) RefreshCfgList();
        var key = string.Concat(CfgSections.Select(s => CfgCanEdit(s, out _) ? '1' : '0'));
        if (vis && key != _cfgCanShown) { _cfgCanShown = key; BuildCfgRows(); }
        _cfgSave!.IsEnabled = key.Contains('1');
    }
}
