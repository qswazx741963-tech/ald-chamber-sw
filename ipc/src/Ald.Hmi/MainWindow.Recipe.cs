using System.Globalization;
using Ald.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// Recipe 頁（2026-12-17 改版：通用步驟 + 重複區段）。
/// 每個 Step 一窄欄，參數分組直排：結束條件、抽氣、ALD 閥、MFC、RF / O3、溫度確認、預估時間。
/// 每一步都可以自由設定（不再綁「抽真空 / 確認溫度…」種類）；範本只是預先填值。
/// ALD cycle = 一般步驟框成「重複區段」，區段內都是短的閥 / RF / MFC 步驟就交給製程板用 ms 精度跑。
/// 左邊配方清單（範本唯讀、我的配方）；下方是選取步驟的細節（溫度組、抽氣參數、搬移 / 複製 / 刪除）與檢查結果。
/// 改過（跟上次存檔不同）的格子黃底。執行一律從主頁 Sequence；ONLINE 或權限不足（工程師以下）只能看。
/// </summary>
public partial class MainWindow
{
    private readonly List<string> _runLog = new();
    private string _runName = "";
    private ProcessRecipe _recipe = new() { Name = "新配方" };
    private string? _recipePath;
    private bool _recipeIsTemplate;
    private bool _loadingRecipe;

    // 編輯中的內容
    private List<ProcessStep> _steps = new();
    private List<StepLoop> _loops = new();
    private int _sel;
    private readonly HashSet<string> _badInput = new();
    private bool _dirty, _filling, _rEdit = true;
    private Action? _pendingDiscard;
    private string[] _valveNames = new string[7];

    /// <summary>會隨內容變色 / 更新的格子：黃底（改過）、MFC 沿用值、預估時間。</summary>
    private readonly List<(Border Cell, int Step, Func<ProcessStep, string> Key)> _keyCells = new();
    private readonly List<(int Step, int Ch, TextBox Box)> _mfcBoxes = new();
    private readonly List<(int Step, TextBlock Text)> _estCells = new();

    private const double LabelW = 150, ColW = 104, HeadRows = 2;
    private static readonly IBrush HeadBg = new SolidColorBrush(Color.Parse("#2B3D50"));
    private static readonly IBrush HeadSelBg = new SolidColorBrush(Color.Parse("#1565C0"));
    private static readonly IBrush LabelBg = new SolidColorBrush(Color.Parse("#F1F4F8"));
    private static readonly IBrush SectionBg = new SolidColorBrush(Color.Parse("#DCE3EA"));
    private static readonly IBrush CellLine = new SolidColorBrush(Color.Parse("#DBE1E8"));
    private static readonly IBrush NaBg = new SolidColorBrush(Color.Parse("#F6F7F9"));
    private static readonly IBrush SelBg = new SolidColorBrush(Color.Parse("#EAF2FC"));
    private static readonly IBrush ChgBg = new SolidColorBrush(Color.Parse("#FFF0B3"));
    private static readonly IBrush OnBg = new SolidColorBrush(Color.Parse("#6B3FA0"));
    private static readonly IBrush LoopBg = new SolidColorBrush(Color.Parse("#E06000"));
    private static readonly IBrush LoopIpcBg = new SolidColorBrush(Color.Parse("#8A6D3B"));
    private static readonly IBrush DimText = new SolidColorBrush(Color.Parse("#8A96A3"));
    private static readonly IBrush WarnText = new SolidColorBrush(Color.Parse("#A15C00"));
    private static readonly IBrush MsgOk = new SolidColorBrush(Color.Parse("#2E7D32"));
    private static readonly IBrush MsgErr = new SolidColorBrush(Color.Parse("#B03030"));

    private static readonly (StepEnd End, string Text)[] EndItems = [(StepEnd.Time, "時間到"), (StepEnd.Pressure, "到壓力"), (StepEnd.Temperature, "到溫度")];
    private static readonly (PumpMode Mode, string Text)[] PumpItems =
        [(PumpMode.Hold, "沿用"), (PumpMode.Base, "Turbo 抽底壓"), (PumpMode.Process, "製程抽氣"), (PumpMode.Stop, "停止抽氣"), (PumpMode.Vent, "回填")];

    private string[] HeaterNames => _m?.Config.Heaters.Channels.Select(h => h.Name).ToArray() ?? Enumerable.Range(1, 16).Select(i => $"#{i}").ToArray();
    private ProcessHwConfig Hw => _m?.Config.Process ?? new ProcessHwConfig();
    private string TemplateDir => Path.Combine(_recipeDir, "templates");

    private ProcessMode RecipeType => C<ComboBox>("CmbRType").SelectedIndex is var i && i >= 0 && i < ProcessModes.All.Length
        ? ProcessModes.All[i] : ProcessMode.Peald;

    /// <summary>存 ALD 閥管路名稱（Recipe 頁「閥名稱…」與總覽點閥共用）；回傳錯誤訊息，成功回 null。</summary>
    private string? SaveValveNames(string[] names)
    {
        try
        {
            ValveNames.Save(Hw.ValveNamesPath, names);
            _valveNames = names;
            _alarmLog?.Add(OpSource, "Info", "ALD 閥管路名稱：" + string.Join("、", Enumerable.Range(0, Hw.AldValveCount).Select(i => ValveNames.Label(_valveNames, i))), evt: "OPERATOR");
            RebuildTable();
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    private void WireRecipe()
    {
        _valveNames = ValveNames.Load(Hw.ValveNamesPath, Hw.AldValveNames);
        foreach (var tb in new[] { "TxtRName", "TxtRDesc" }) C<TextBox>(tb).TextChanged += (_, _) => Dirty();
        var type = C<ComboBox>("CmbRType");
        type.ItemsSource = ProcessModes.All.Select(m => ProcessModes.Text(m)).ToList();
        type.SelectedIndex = 0;
        type.SelectionChanged += (_, _) => { if (_filling) return; RebuildTable(); Dirty(); };
        C<ScrollViewer>("SvRTable").ScrollChanged += (_, _) => FreezeHeaders();

        // 新增步驟
        C<Button>("BtnRStepAdd").Click += (_, _) => InsertSteps([ProcessStep.NewBlank($"Step {_steps.Count + 1}")], null);
        var tpl = new MenuFlyout();
        foreach (var (text, make) in StepTemplates())
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => { var (steps, loop) = make(); InsertSteps(steps, loop); };
            tpl.Items.Add(mi);
        }
        C<Button>("BtnRStepTpl").Flyout = tpl;
        C<Button>("BtnRLoop").Click += (_, _) => { _detailLoop = true; RenderDetail(); };

        // 閥名稱
        var vg = C<Grid>("GrdValveNames");
        var vbox = new TextBox[7];
        for (int i = 0; i < 7; i++)
        {
            if (i >= Hw.AldValveCount) { vbox[i] = new TextBox(); continue; }
            vg.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var t = new TextBlock { Text = $"AV{i + 1}", VerticalAlignment = VerticalAlignment.Center };
            vbox[i] = new TextBox { Margin = new(0, 1), Watermark = "例如 TMA、H2O、O3" };
            Grid.SetRow(t, i); Grid.SetRow(vbox[i], i); Grid.SetColumn(vbox[i], 1);
            vg.Children.Add(t); vg.Children.Add(vbox[i]);
        }
        C<Button>("BtnRValveNames").Flyout!.Opened += (_, _) => { for (int i = 0; i < 7; i++) vbox[i].Text = _valveNames[i]; };
        C<Button>("BtnValveNamesSave").Click += (_, _) =>
        {
            var names = Enumerable.Range(0, 7).Select(i => i < Hw.AldValveCount ? (vbox[i].Text ?? "").Trim() : _valveNames[i]).ToArray();
            if (SaveValveNames(names) is { } err) Msg($"閥名稱存檔失敗：{err}");
            else C<Button>("BtnRValveNames").Flyout!.Hide();
        };

        // 配方清單
        var lst = C<ListBox>("LstRecipes");
        lst.SelectionChanged += (_, _) =>
        {
            if (_loadingRecipe || lst.SelectedItem is not ListBoxItem { Tag: RecipeEntry e }) return;
            if (_recipePath is not null && Path.GetFullPath(e.Path) == Path.GetFullPath(_recipePath)) return;
            ConfirmDiscard($"開啟 {Path.GetFileName(e.Path)}", () => OpenRecipe(e.Path, e.Template), () => SelectFileQuiet(_recipePath));
        };
        C<Button>("BtnRecipeReload").Click += (_, _) => ReloadRecipeList();
        C<Button>("BtnRecipeNew").Click += (_, _) => ConfirmDiscard("建立新配方", () =>
        {
            var basePath = _recipeIsTemplate && _recipePath is not null ? _recipePath : DefaultTemplatePath();
            ProcessRecipe r;
            try { r = basePath is not null ? RecipeFile.Load(basePath) : BlankRecipe(); }
            catch (Exception ex) { Msg(ex.Message); r = BlankRecipe(); }
            r = r with { Name = "新配方", Revision = 0, ModifiedBy = "", ModifiedAt = null, Description = r.Description };
            _recipe = r; _recipePath = null; _recipeIsTemplate = false;
            FillForm(r);
            _recipe = new ProcessRecipe { Name = "" };   // 全部格子都算「改過」：還沒存檔
            SelectFileQuiet(null);
            Msg("新配方（從範本複製）：改好名稱後按存檔", ok: true);
        }, null);
        C<Button>("BtnRecipeCopy").Click += (_, _) =>
        {
            if (!TryReadForm(out var r)) return;
            _recipe = new ProcessRecipe { Name = "" };
            _recipePath = null; _recipeIsTemplate = false;
            FillForm(r with { Name = r.Name + " 複製", Revision = 0, ModifiedBy = "", ModifiedAt = null });
            _recipe = new ProcessRecipe { Name = "" };
            SelectFileQuiet(null);
            Msg("已複製成新配方（還沒存檔）", ok: true);
        };
        C<Button>("BtnRecipeSave").Click += (_, _) => SaveRecipe(saveAs: false);
        C<Button>("BtnRecipeSaveAs").Click += (_, _) => SaveRecipe(saveAs: true);
        C<Button>("BtnRecipeCheck").Click += (_, _) =>
        {
            if (!TryReadForm(out var r)) return;
            var e = Check(r);
            var w = Warnings(r);
            Msg(e.Count == 0 && w.Count == 0 ? "檢查通過\n" + LoopText(r) : string.Join("\n", e.Concat(w.Select(x => "提醒：" + x))) + "\n" + LoopText(r), ok: e.Count == 0);
        };
        C<Button>("BtnRecipeHist").Flyout!.Opened += (_, _) =>
        {
            var log = _recipePath is null ? "" : RecipeHistory.ReadLog(_recipePath);
            C<SelectableTextBlock>("TxtRecipeHist").Text = log.Length > 0 ? log : "這個配方還沒有修改紀錄";
        };
        C<Button>("BtnRecipeDiscardOk").Click += (_, _) => { C<Border>("BdRecipeDiscard").IsVisible = false; var a = _pendingDiscard; _pendingDiscard = null; _dirty = false; a?.Invoke(); };
        C<Button>("BtnRecipeDiscardNo").Click += (_, _) => { C<Border>("BdRecipeDiscard").IsVisible = false; _pendingDiscard = null; };

        ReloadRecipeList();
        // 開頁先顯示 ALD 標準範本（唯讀），按「從範本建立」就能開始
        if (DefaultTemplatePath() is { } t0) OpenRecipe(t0, template: true);
        else { _recipe = BlankRecipe(); FillForm(_recipe); }
    }

    private ProcessRecipe BlankRecipe() => ProcessRecipe.Of("新配方", ProcessStep.NewPumpDown(name: "抽底壓"))
        with { ProcessType = _m?.ProcessMode.State.Mode ?? ProcessMode.Peald };

    private string? DefaultTemplatePath()
    {
        if (!Directory.Exists(TemplateDir)) return null;
        var mode = _m?.ProcessMode.State.Mode ?? ProcessMode.Peald;
        var files = Directory.GetFiles(TemplateDir, "*.json").OrderBy(x => x).ToList();
        return files.FirstOrDefault(f => Path.GetFileName(f).Contains(mode == ProcessMode.O3 ? "O3" : "PEALD", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
    }

    // ------------------------------------------------------------ 從範本插入的步驟
    private IEnumerable<(string Text, Func<(List<ProcessStep>, StepLoop?)> Make)> StepTemplates()
    {
        static double?[] M(int ch, double v) { var a = new double?[8]; a[ch] = v; return a; }
        double[] HeatNow() => Enumerable.Range(0, 16).Select(i => _m?.HeaterSetpoint(i) is { } sp && sp > 0 ? Math.Round(sp) : 0).ToArray();
        yield return ("Turbo 抽底壓（5E-3 Torr）", () => ([ProcessStep.NewPumpDown(name: "抽底壓")], null));
        yield return ("確認溫度（帶入目前加熱設定）", () => ([ProcessStep.NewHeatCheck(HeatNow(), 5, 60)], null));
        yield return ("切製程抽氣 + 通氣穩定", () => ([new ProcessStep { Name = "製程抽氣通氣", Pumping = PumpMode.Process, Purge = true, TimeS = 30, Mfc = M(1, 100) }.Normalized()], null));
        yield return ("ALD cycle（4 步 + 重複 100 次）", () => (
            [
                new ProcessStep { Name = "前驅物 A", TimeS = 0.02, Valves = 1 }.Normalized(),
                new ProcessStep { Name = "Purge", TimeS = 5 }.Normalized(),
                new ProcessStep { Name = "反應物 B", TimeS = 0.02, Valves = 2 }.Normalized(),
                new ProcessStep { Name = "Purge", TimeS = 5 }.Normalized(),
            ], new StepLoop(0, 3, 100) { Name = "ALD" }));
        yield return ("關氣抽乾淨（到 0.1 Torr）", () => ([new ProcessStep { Name = "關氣抽乾淨", Pumping = PumpMode.Process, End = StepEnd.Pressure, TargetTorr = 0.1, TimeS = 600, Mfc = new double?[] { 0, 0, 0, 0, 0, 0, 0, 0 } }.Normalized()], null));
        yield return ("N2 清管 + 抽乾淨（重複 3 次）", () => (
            [
                new ProcessStep { Name = "N2 清管", Pumping = PumpMode.Process, Purge = true, TimeS = 20, Mfc = M(3, 100) }.Normalized(),
                new ProcessStep { Name = "抽乾淨", Pumping = PumpMode.Process, End = StepEnd.Pressure, TargetTorr = 0.1, TimeS = 300, Mfc = new double?[] { 0, 0, 0, 0, 0, 0, 0, 0 } }.Normalized(),
            ], new StepLoop(0, 1, 3) { Name = "清管" }));
        yield return ("回填到大氣", () => ([ProcessStep.NewVent()], null));
        yield return ("空白 Step", () => ([ProcessStep.NewBlank()], null));
    }

    /// <summary>插在選取的步驟後面；範本帶重複區段時一起加（位置換算）。重複區段跟著搬移。</summary>
    private void InsertSteps(List<ProcessStep> steps, StepLoop? loop)
    {
        if (!_rEdit) return;
        if (_steps.Count + steps.Count > ProcessRecipe.MaxSteps) { Msg($"步驟最多 {ProcessRecipe.MaxSteps} 個"); return; }
        int at = _steps.Count == 0 ? 0 : Math.Clamp(_sel + 1, 0, _steps.Count);
        if (_loops.Any(l => at > l.From && at <= l.To)) at = _loops.First(l => at > l.From && at <= l.To).To + 1;   // 不插進區段中間
        _steps.InsertRange(at, steps);
        _loops = _loops.Select(l => l.From >= at ? l with { From = l.From + steps.Count, To = l.To + steps.Count } : l).ToList();
        if (loop is not null) _loops.Add(loop with { From = loop.From + at, To = loop.To + at });
        _sel = at;
        RebuildTable(); Dirty();
    }

    // ------------------------------------------------------------ 檔案
    private sealed record RecipeEntry(string Path, bool Template);

    private void OpenRecipe(string path, bool template = false)
    {
        try
        {
            _recipe = RecipeFile.Load(path);
            _recipePath = path;
            _recipeIsTemplate = template;
            FillForm(_recipe);
            SelectFileQuiet(path);
            Msg(template ? "範本是唯讀的：按左下「＋ 從範本建立」複製成新配方再修改" : "", ok: true);
        }
        catch (Exception e) { Msg(e.Message); SelectFileQuiet(_recipePath); }
    }

    private void ConfirmDiscard(string what, Action go, Action? revert)
    {
        if (_checkDirty) { _checkDirty = false; _dirty = FormDiffers(); }
        if (!_dirty || !_rEdit || _recipeIsTemplate) { go(); return; }
        revert?.Invoke();
        _pendingDiscard = go;
        C<TextBlock>("TxtRecipeDiscard").Text = $"「{_recipe.Name}」有未存檔的修改，要放棄修改並{what}嗎？";
        C<Border>("BdRecipeDiscard").IsVisible = true;
    }

    private void SelectFileQuiet(string? path)
    {
        _loadingRecipe = true;
        var lst = C<ListBox>("LstRecipes");
        lst.SelectedItem = path is null ? null : (lst.ItemsSource as IEnumerable<object>)?.OfType<ListBoxItem>()
            .FirstOrDefault(x => x.Tag is RecipeEntry e && Path.GetFullPath(e.Path) == Path.GetFullPath(path));
        _loadingRecipe = false;
    }

    private void ReloadRecipeList()
    {
        var items = new List<object>();
        ListBoxItem Head(string t) => new() { Content = new TextBlock { Text = t, FontSize = 11, Foreground = DimText }, IsEnabled = false, Padding = new(8, 4, 8, 1) };
        ListBoxItem Item(string path, bool template)
        {
            string label = Path.GetFileNameWithoutExtension(path), rev = "";
            try
            {
                var r = RecipeFile.Load(path);
                label = r.Name.Length > 0 ? r.Name : label;
                rev = template ? "唯讀" : r.Revision > 0 ? $"Rev {r.Revision}" : "草稿";
            }
            catch { rev = "格式錯誤"; }
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            g.Children.Add(new TextBlock { Text = (template ? "📄 " : "") + label, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 });
            g.Children.Add(new TextBlock { Text = rev, FontSize = 11, Foreground = DimText, VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0, 0, 0), [Grid.ColumnProperty] = 1 });
            return new ListBoxItem { Content = g, Tag = new RecipeEntry(path, template), Padding = new(8, 5) };
        }
        if (Directory.Exists(TemplateDir))
        {
            items.Add(Head("範本（唯讀，用來複製）"));
            foreach (var f in Directory.GetFiles(TemplateDir, "*.json").OrderBy(x => x)) items.Add(Item(f, true));
        }
        items.Add(Head("我的配方"));
        if (Directory.Exists(_recipeDir))
            foreach (var f in Directory.GetFiles(_recipeDir, "*.json").OrderBy(x => x)) items.Add(Item(f, false));
        _loadingRecipe = true;
        C<ListBox>("LstRecipes").ItemsSource = items;
        _loadingRecipe = false;
        SelectFileQuiet(_recipePath);
    }

    // ------------------------------------------------------------ 表單 ↔ 配方
    private static ProcessStep Clone(ProcessStep s) => s with
    {
        Mfc = s.Mfc is null ? null : (double?[])s.Mfc.Clone(),
        Heat = s.Heat is null ? null : s.Heat with { HeaterSpDegC = (double[])s.Heat.HeaterSpDegC.Clone() },
    };

    private void FillForm(ProcessRecipe r)
    {
        _filling = true;
        try
        {
            C<TextBox>("TxtRName").Text = r.Name;
            C<TextBox>("TxtRDesc").Text = r.Description;
            C<ComboBox>("CmbRType").SelectedIndex = Math.Max(0, Array.IndexOf(ProcessModes.All, r.ProcessType ?? ProcessModes.Infer(r)));
            _steps = r.Steps.Select(Clone).ToList();
            _loops = r.Loops.ToList();
            _sel = 0;
            _detailLoop = false;
            _badInput.Clear();
            RebuildTable();
        }
        finally { _filling = false; }
        _dirty = false;
        _checkDirty = false;
        C<Border>("BdRecipeDiscard").IsVisible = false;
    }

    private bool FormDiffers()
    {
        if (!TryReadForm(out var r, quiet: true)) return true;
        return RecipeFile.ToJson(r) != RecipeFile.ToJson(_recipe);
    }

    private bool TryReadForm(out ProcessRecipe r, bool quiet = false)
    {
        r = _recipe;
        try
        {
            string name = (C<TextBox>("TxtRName").Text ?? "").Trim();
            if (name.Length == 0) throw new FormatException("請填配方名稱");
            if (_badInput.Count > 0) throw new FormatException("有欄位格式錯誤（紅底）：" + string.Join("、", _badInput.OrderBy(x => x)));
            var steps = _steps.Select((s, i) => (Clone(s) with { Name = s.Name.Trim().Length == 0 ? $"Step {i + 1}" : s.Name.Trim() }).Normalized()).ToList();
            r = _recipe with
            {
                Name = name, Description = (C<TextBox>("TxtRDesc").Text ?? "").Trim(), ProcessType = RecipeType,
                Steps = steps, Loops = _loops.OrderBy(l => l.From).ToList(),
            };
            return true;
        }
        catch (FormatException e) { if (!quiet) Msg(e.Message); return false; }
    }

    /// <summary>配方本身的檢查 + 這台機器的 config（加熱上限、MFC 滿刻度、RF 上限、閥數、RF / O3 是否已接上）。有錯就不能執行。</summary>
    private List<string> Check(ProcessRecipe r)
    {
        var e = r.Validate().ToList();
        if (_m is null) return e;
        var cfg = _m.Config;
        for (int k = 0; k < r.Steps.Count; k++)
        {
            var st = r.Steps[k];
            string at = $"Step {k + 1} {st.Name}";
            if (st.Heat is { } h && st.Kind == StepKind.HeatCheck)
                for (int i = 0; i < 16 && i < h.HeaterSpDegC.Length; i++)
                {
                    var ch = cfg.Heaters.Channels[i];
                    if (h.HeaterSpDegC[i] > ch.LimitDegC) e.Add($"{at}：加熱 #{i + 1} {ch.Name} {h.HeaterSpDegC[i]:0} °C 超過上限 {ch.LimitDegC:0} °C");
                    if (h.HeaterSpDegC[i] > 0 && _m.Snapshot.Connected && !(Math.Abs((_m.HeaterSetpoint(i) ?? double.NaN) - h.HeaterSpDegC[i]) <= h.ToleranceC))
                        e.Add($"{at}：加熱 #{i + 1} {ch.Name} 配方需要 {h.HeaterSpDegC[i]:0} °C，加熱板設定是 {(_m.HeaterSetpoint(i) is { } sp ? $"{sp:0} °C" : "關")}（請先到 PM 分頁設定加熱）");
                }
            if (st.Mfc is { Length: 8 } m)
                for (int c = 0; c < 8; c++)
                    if (m[c] > cfg.Mfc.Channels[c].FullScale)
                        e.Add($"{at}：MFC {c + 1} {m[c]} 超過滿刻度 {cfg.Mfc.Channels[c].FullScale} {cfg.Mfc.Channels[c].Unit}");
            if (st.Valves >> cfg.Process.AldValveCount != 0) e.Add($"{at}：用到 AV{cfg.Process.AldValveCount + 1} 以後的閥，本機只有 {cfg.Process.AldValveCount} 顆 ALD 閥");
            if (st.Rf1W > cfg.Process.Rf1MaxW) e.Add($"{at}：RF1 {st.Rf1W:0} W 超過上限 {cfg.Process.Rf1MaxW:0} W");
            if (st.Rf2W > cfg.Process.Rf2MaxW) e.Add($"{at}：RF2 {st.Rf2W:0} W 超過上限 {cfg.Process.Rf2MaxW:0} W");
        }
        e.AddRange(_m.ProcessModeProblems(r));
        return e;
    }

    /// <summary>不擋執行的提醒。</summary>
    private static List<string> Warnings(ProcessRecipe r)
    {
        var w = new List<string>();
        w.AddRange(r.MfcWarnings());   // ALD3 三通閥：重複區段內不建議改流量（2026-12-17）
        var c = r.Compile();
        int firstAld = c.Steps.FindIndex(s => s.Kind == StepKind.Ald);
        if (firstAld < 0) w.Add("沒有交給製程板的 ALD 重複區段");
        else
        {
            if (!c.Steps.Take(firstAld).Any(s => s.Kind == StepKind.PumpDown)) w.Add("ALD 之前沒有「Turbo 抽底壓」：要確定 PM 已經在真空");
            // 製程中應該 GV 關、Dry pump 抽（2026-12-17）：ALD 之前最後一次設定的抽氣方式
            var last = c.Steps.Take(firstAld).LastOrDefault(s => s.Pumping != PumpMode.Hold)?.Pumping;
            if (last == PumpMode.Base) w.Add("ALD 執行時還是 Turbo 在抽（GV 開著）。本機製程用 Dry pump：ALD 前加一步「製程抽氣」");
        }
        return w;
    }

    private static string LoopText(ProcessRecipe r) => r.Loops.Count == 0 ? "" :
        string.Join("\n", r.Loops.OrderBy(l => l.From).Select(l =>
            $"⟲ Step {l.From + 1}~{l.To + 1} ×{l.Count}：{(r.IsBoardLoop(l) ? "製程板執行（ms 精度）" : "IPC 執行（每步 ≥ 1 s 精度約 0.2 s）")}"));

    private void SaveRecipe(bool saveAs)
    {
        if (!_rEdit) return;
        if (_recipeIsTemplate && !saveAs) { Msg("範本是唯讀的：請按「另存新檔」或左下「＋ 從範本建立」"); return; }
        if (!TryReadForm(out var r)) return;
        var e = r.Validate().ToList();   // 格式錯誤不准存；機台狀態類（溫度未到等）可以存
        if (e.Count > 0) { Msg("不能存檔：\n" + string.Join("\n", e)); return; }
        bool isNew = saveAs || _recipePath is null || _recipeIsTemplate;
        var path = isNew ? Path.Combine(_recipeDir, RecipeFile.FileNameFor(r.Name)) : _recipePath!;
        if (isNew && File.Exists(path)) { Msg($"已經有 {Path.GetFileName(path)}，請先把配方名稱改成別的名字"); return; }
        if (isNew) r = r with { Revision = 0 };
        try
        {
            var before = r.Revision;
            var saved = RecipeHistory.Save(path, r, _user ?? "未登入");
            _recipe = saved;
            _recipePath = path;
            _recipeIsTemplate = false;
            _dirty = false;
            ReloadRecipeList();
            RebuildTable();   // 黃底清掉
            var w = Warnings(saved);
            Msg((saved.Revision == before && !isNew ? "內容沒有變更，不用存檔" : $"已存檔：{Path.GetFileName(path)}（Rev {saved.Revision}）")
                + (w.Count > 0 ? "\n" + string.Join("\n", w.Select(x => "提醒：" + x)) : ""), ok: true);
            if (isNew || saved.Revision != before)
                _alarmLog?.Add(OpSource, "Info", $"Recipe 存檔 {Path.GetFileName(path)} Rev {saved.Revision}", evt: "OPERATOR");
        }
        catch (Exception ex) { Msg($"存檔失敗：{ex.Message}"); }
    }

    private void Msg(string text, bool ok = false)
    {
        var t = C<SelectableTextBlock>("TxtRecipeMsg");
        t.Text = text;
        t.Foreground = ok ? MsgOk : MsgErr;
    }

    private void Dirty()
    {
        if (_filling) return;
        _checkDirty = true;
        RefreshComputed();
    }
    private bool _checkDirty;

    // ------------------------------------------------------------ 表格
    private Grid _tbl = null!;
    private readonly List<(Border Cell, bool Col, bool Row)> _frozen = new();

    private void RebuildTable()
    {
        bool was = _filling;
        _filling = true;
        try { BuildTable(); }
        finally { _filling = was; }
        FreezeHeaders();
        RefreshComputed();
        RenderDetail();
    }

    private ProcessRecipe Current => new() { Steps = _steps, Loops = _loops, ProcessType = RecipeType };

    private void BuildTable()
    {
        _tbl = C<Grid>("GrdRTable");
        var g = _tbl;
        g.Children.Clear();
        g.RowDefinitions.Clear();
        g.ColumnDefinitions.Clear();
        _frozen.Clear();
        _keyCells.Clear();
        _mfcBoxes.Clear();
        _estCells.Clear();
        if (_sel >= _steps.Count) _sel = Math.Max(0, _steps.Count - 1);
        g.ColumnDefinitions.Add(new ColumnDefinition(LabelW, GridUnitType.Pixel));
        for (int k = 0; k < _steps.Count; k++) g.ColumnDefinitions.Add(new ColumnDefinition(ColW, GridUnitType.Pixel));
        g.ColumnDefinitions.Add(new ColumnDefinition(44, GridUnitType.Pixel));
        var cur = Current;
        var mfcCfg = _m?.Config.Mfc.Channels;
        int row = 0;
        int NewRow(double h = 0) { g.RowDefinitions.Add(h > 0 ? new RowDefinition(h, GridUnitType.Pixel) : new RowDefinition(GridLength.Auto)); return row++; }

        // 第 0 列：重複區段
        int r0 = NewRow(24);
        Put(new TextBlock { Text = "重複區段", Foreground = Brushes.White, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, r0, 0, HeadBg);
        for (int k = 0; k < _steps.Count; k++) Put(new Panel(), r0, k + 1, SectionBg);
        foreach (var l in _loops)
        {
            if (l.From < 0 || l.To >= _steps.Count || l.To < l.From) continue;
            bool board = cur.IsBoardLoop(l);
            var b = new Button
            {
                Content = $"⟲ Step {l.From + 1}~{l.To + 1} 重複 {l.Count} 次{(l.Name.Length > 0 ? $"　{l.Name}" : "")}{(board ? "" : "（IPC）")}",
                Background = board ? LoopBg : LoopIpcBg, Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new(2, 1), CornerRadius = new(0), Margin = new(1, 1),
            };
            ToolTip.SetTip(b, board ? "製程板用 1 kHz 執行（ms 精度）。點一下在下方修改次數 / 範圍" : "有步驟不能交給製程板（抽氣模式、到壓力 / 溫度、> 60 s），由 IPC 一步一步跑。點一下修改");
            int from = l.From;
            b.Click += (_, _) => { _sel = from; _detailLoop = true; RebuildTable(); };
            var cell = Put(b, r0, l.From + 1, null);
            Grid.SetColumnSpan(cell, l.To - l.From + 1);
            cell.ZIndex = 3;
        }
        // 第 1 列：Step 編號
        int r1 = NewRow();
        Put(new TextBlock { Text = "Step", Foreground = Brushes.White, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center }, r1, 0, HeadBg);
        for (int k = 0; k < _steps.Count; k++)
        {
            int kk = k;
            var b = new Button
            {
                Content = $"{k + 1}{(k == _sel ? " ▼" : "")}", Background = Brushes.Transparent, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new(0, 2), MinHeight = 22,
            };
            b.Click += (_, _) => { _sel = kk; _detailLoop = false; RebuildTable(); };
            Put(b, r1, k + 1, k == _sel ? HeadSelBg : HeadBg);
        }
        var add = new Button { Content = "＋", Background = Brushes.Transparent, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = _rEdit };
        ToolTip.SetTip(add, "加空白 Step（插在選取的步驟後面）");
        add.Click += (_, _) => InsertSteps([ProcessStep.NewBlank($"Step {_steps.Count + 1}")], null);
        Put(add, r1, _steps.Count + 1, HeadBg);

        void Row(string label, string? unit, Func<int, ProcessStep, Control?> cell, Func<ProcessStep, string>? key = null, string? tip = null)
        {
            int r = NewRow();
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = LabelW - 40 });
            if (unit is not null) sp.Children.Add(new TextBlock { Text = " " + unit, Foreground = DimText, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            if (tip is not null) ToolTip.SetTip(sp, tip);
            Put(sp, r, 0, LabelBg);
            for (int k = 0; k < _steps.Count; k++)
            {
                var c = cell(k, _steps[k]);
                var b = Put(c ?? new Panel(), r, k + 1, c is null ? NaBg : null);
                if (c is not null && key is not null) _keyCells.Add((b, k, key));
                else if (k == _sel && c is null) b.Background = SelBg;
            }
            Put(new Panel(), r, _steps.Count + 1, NaBg);
        }
        void Section(string label)
        {
            int r = NewRow(20);
            var t = new TextBlock { Text = "▾ " + label, FontWeight = FontWeight.Bold, FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#2B3D50")), VerticalAlignment = VerticalAlignment.Center };
            var cell = Put(t, r, 0, SectionBg);
            Grid.SetColumnSpan(cell, _steps.Count + 2);
            _frozen.RemoveAll(x => x.Cell == cell);   // 分組標題整列：跟著上下捲，不固定左欄
        }

        Row("步驟名稱", null, NameCell, s => s.Name);
        Section("這步什麼時候結束（自由選）");
        Row("結束條件", null, EndCell, s => $"{s.End}{s.Pumping}", "時間到 / 到壓力 / 到溫度。抽氣模式選「Turbo 抽底壓」= 到底壓、「回填」= 到大氣");
        Row("時間 / 逾時上限", "s", (k, s) => NumBox(k, "時間", s.TimeS, 0, 864000, "0.###", (x, v) => x with { TimeS = v }),
            s => s.TimeS.ToString("0.###", CultureInfo.InvariantCulture), "結束條件 = 時間到：這步的時間；其他：最長等多久，超過就停止並報警");
        Row("目標壓力", "Torr", PressureCell, s => $"{s.TargetTorr}{s.Pump?.BaseTorr}{s.Vent?.TargetTorr}");
        Section("抽氣 / 回填（閥的安全順序由系統處理）");
        Row("抽氣模式", null, PumpCell, s => s.Pumping.ToString(),
            "沿用 = 跟上一步一樣；Turbo 抽底壓 = 粗抽 → Turbo → 開 GV 到底壓；製程抽氣 = 關 GV（Turbo 保持轉速）、Dry pump 直抽；停止 = 關 GV 與粗抽閥；回填 = 停 Turbo、Vent 到大氣");
        Row("控壓閥", null, TvModeCell, s => $"{s.Throttle?.Mode}{s.Pumping}",
            "裝在 Dry pump 粗抽管（2026-12-17）。空白 = 沿用上一步；壓力 = 閥自己控到設定壓力（0.2~10 Torr）；開度 = 固定開度。抽底壓自動全開、回填自動關。機台沒裝控壓閥時忽略");
        Row("控壓閥設定", "Torr / %", TvValueCell, s => $"{s.Throttle}");
        Section("ALD 閥（空白 = 關；點一下切換）");
        for (int v = 0; v < Math.Min(7, Hw.AldValveCount); v++)
        {
            int bit = v;
            Row($"AV{v + 1} {_valveNames.ElementAtOrDefault(v)}".TrimEnd(), null, (k, s) => ValveCell(k, s, bit), s => ((s.Valves >> bit) & 1).ToString());
        }
        Row("ALD VALVE PURGE", null, PurgeCell, s => s.Purge.ToString(), "MFC 匯流 → ALD 閥組的進氣閥。製程板重複區段執行時一律自動開");
        Section("氣體 MFC（空白 = 沿用上一步，灰字是沿用的值）");
        for (int c = 0; c < 8; c++)
        {
            int ch = c;
            Row($"MFC{c + 1} {mfcCfg?[c].Name}".TrimEnd(), mfcCfg?[c].Unit, (k, s) => MfcCell(k, s, ch), s => s.Mfc is { } m && ch < m.Length ? $"{m[ch]}" : "");
        }
        if (RecipeType == ProcessMode.Peald && (Hw.Rf1MaxW > 0 || Hw.Rf2MaxW > 0))
        {
            Section("RF（只能在重複區段內，由製程板開關）" + (Hw.RfReady ? "" : "　※ RF 未接上，含 RF 的配方不能執行"));
            if (Hw.Rf1MaxW > 0) Row("RF1", "W", (k, s) => NumBox(k, "RF1", s.Rf1W, 0, Hw.Rf1MaxW, "0", (x, v) => x with { Rf1W = v }, blankZero: true), s => $"{s.Rf1W}");
            if (Hw.Rf2MaxW > 0) Row("RF2", "W", (k, s) => NumBox(k, "RF2", s.Rf2W, 0, Hw.Rf2MaxW, "0", (x, v) => x with { Rf2W = v }, blankZero: true), s => $"{s.Rf2W}");
        }
        if (RecipeType == ProcessMode.O3)
        {
            Section("O3 產生器（空白 = 沿用；只能放在重複區段第一步或區段外）" + (Hw.O3Ready ? "" : "　※ O3 未接上，不能執行"));
            Row("O3", "%", (k, s) => NullableBox(k, "O3", s.O3Pct, 0, 100, (x, v) => x with { O3Pct = v }), s => $"{s.O3Pct}");
        }
        Section("溫度確認（結束條件選「到溫度」；在下方細節設定加熱組）");
        Row("確認的加熱組", null, (k, s) => s.End == StepEnd.Temperature && s.Pumping is not (PumpMode.Base or PumpMode.Vent)
            ? new TextBlock { Text = HeatShort(s), FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center } : null,
            s => string.Join(",", s.Heat?.HeaterSpDegC ?? []));
        Row("預估時間", null, EstCell);
    }

    private Border Put(Control c, int row, int col, IBrush? bg)
    {
        var b = new Border
        {
            Child = c, Background = bg, BorderBrush = CellLine, BorderThickness = new(0, 0, 1, 1), Padding = new(2, 1),
            [Grid.RowProperty] = row, [Grid.ColumnProperty] = col, MinHeight = 24,
        };
        if (col == 0 || row < HeadRows)
        {
            b.ZIndex = (col == 0 ? 1 : 0) + (row < HeadRows ? 2 : 0);
            b.RenderTransform = new TranslateTransform();
            _frozen.Add((b, col == 0, row < HeadRows));
        }
        _tbl.Children.Add(b);
        return b;
    }

    private void FreezeHeaders()
    {
        var off = C<ScrollViewer>("SvRTable").Offset;
        foreach (var (b, col, row) in _frozen)
            if (b.RenderTransform is TranslateTransform t) { t.X = col ? off.X : 0; t.Y = row ? off.Y : 0; }
    }

    private void SetStep(int k, Func<ProcessStep, ProcessStep> f) { if (_filling || k >= _steps.Count) return; _steps[k] = f(_steps[k]); Dirty(); }

    private Control NameCell(int k, ProcessStep s)
    {
        var t = new TextBox { Text = s.Name, IsReadOnly = !_rEdit };
        t.GotFocus += (_, _) => Select(k);
        t.TextChanged += (_, _) => SetStep(k, x => x with { Name = t.Text ?? "" });
        return t;
    }

    /// <summary>點到格子就選取那一步（只重畫細節區，不重建表格，輸入框不會失去焦點）。</summary>
    private void Select(int k)
    {
        if (_sel == k && !_detailLoop) return;
        _sel = k; _detailLoop = false;
        RefreshComputed();
        RenderDetail();
    }

    private static string Fmt(double v, string fmt) => v.ToString(fmt, CultureInfo.InvariantCulture);

    /// <summary>數字輸入格（右靠、等寬字）；格式錯就紅底、不准存。blankZero = 0 顯示空白。</summary>
    private TextBox NumBox(int k, string what, double value, double min, double max, string fmt, Func<ProcessStep, double, ProcessStep> set, bool blankZero = false)
    {
        var t = new TextBox { Text = blankZero && value == 0 ? "" : Fmt(value, fmt), IsReadOnly = !_rEdit, Classes = { "num" } };
        ToolTip.SetTip(t, $"範圍 {Fmt(min, "0.###")} ~ {Fmt(max, "0.###")}");
        string id = $"Step {k + 1} {what}";
        t.GotFocus += (_, _) => Select(k);
        t.TextChanged += (_, _) =>
        {
            if (_filling) return;
            var txt = (t.Text ?? "").Trim();
            if (blankZero && txt.Length == 0) { _badInput.Remove(id); t.Classes.Remove("bad"); SetStep(k, x => set(x, 0)); return; }
            if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v >= min && v <= max)
            { _badInput.Remove(id); t.Classes.Remove("bad"); SetStep(k, x => set(x, v)); }
            else { _badInput.Add(id); if (!t.Classes.Contains("bad")) t.Classes.Add("bad"); Dirty(); }
        };
        return t;
    }

    /// <summary>可空白（= 沿用）的數字格。</summary>
    private TextBox NullableBox(int k, string what, double? value, double min, double max, Func<ProcessStep, double?, ProcessStep> set, string fmt = "0.##")
    {
        var t = new TextBox { Text = value is { } v0 ? Fmt(v0, fmt) : "", IsReadOnly = !_rEdit, Classes = { "num" } };
        ToolTip.SetTip(t, $"範圍 {Fmt(min, "0.###")} ~ {Fmt(max, "0.###")}，空白 = 沿用上一步");
        string id = $"Step {k + 1} {what}";
        t.GotFocus += (_, _) => Select(k);
        t.TextChanged += (_, _) =>
        {
            if (_filling) return;
            var txt = (t.Text ?? "").Trim();
            if (txt.Length == 0) { _badInput.Remove(id); t.Classes.Remove("bad"); SetStep(k, x => set(x, null)); return; }
            if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v >= min && v <= max)
            { _badInput.Remove(id); t.Classes.Remove("bad"); SetStep(k, x => set(x, v)); }
            else { _badInput.Add(id); if (!t.Classes.Contains("bad")) t.Classes.Add("bad"); Dirty(); }
        };
        return t;
    }

    private Control EndCell(int k, ProcessStep s)
    {
        if (s.Pumping == PumpMode.Base) return new TextBlock { Text = "到底壓", VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0) };
        if (s.Pumping == PumpMode.Vent) return new TextBlock { Text = "到大氣", VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0) };
        var cmb = new ComboBox { ItemsSource = EndItems.Select(x => x.Text).ToList(), SelectedIndex = Array.FindIndex(EndItems, x => x.End == s.End), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = _rEdit };
        cmb.SelectionChanged += (_, _) =>
        {
            if (_filling || cmb.SelectedIndex < 0) return;
            var end = EndItems[cmb.SelectedIndex].End;
            if (end == _steps[k].End) return;
            _steps[k] = (_steps[k] with
            {
                End = end,
                TargetTorr = end == StepEnd.Pressure ? _steps[k].TargetTorr ?? 0.1 : _steps[k].TargetTorr,
                Heat = end == StepEnd.Temperature ? _steps[k].Heat ?? new HeatParams { HeaterSpDegC = Enumerable.Range(0, 16).Select(i => _m?.HeaterSetpoint(i) is { } sp && sp > 0 ? Math.Round(sp) : 0).ToArray() } : _steps[k].Heat,
                TimeS = end == StepEnd.Time ? _steps[k].TimeS : Math.Max(_steps[k].TimeS, 300),
            }).Normalized();
            _sel = k;
            RebuildTable(); Dirty();
        };
        return cmb;
    }

    private Control? PressureCell(int k, ProcessStep s) => s.Pumping switch
    {
        PumpMode.Base => TorrBox(k, "底壓", s.Pump?.BaseTorr ?? 5e-3, (x, v) => x with { Pump = (x.Pump ?? new()) with { BaseTorr = v } }),
        PumpMode.Vent => NumBox(k, "回填", s.Vent?.TargetTorr ?? 740, 100, 800, "0", (x, v) => x with { Vent = (x.Vent ?? new()) with { TargetTorr = v } }),
        _ when s.End == StepEnd.Pressure => TorrBox(k, "目標壓力", s.TargetTorr ?? 0.1, (x, v) => x with { TargetTorr = v }),
        _ => null,
    };

    private TextBox TorrBox(int k, string what, double v, Func<ProcessStep, double, ProcessStep> set)
    {
        var t = new TextBox { Text = v.ToString(v < 0.01 ? "0.0E0" : "0.###", CultureInfo.InvariantCulture), IsReadOnly = !_rEdit, Classes = { "num" } };
        ToolTip.SetTip(t, "Torr，可以寫 5e-3");
        string id = $"Step {k + 1} {what}";
        t.GotFocus += (_, _) => Select(k);
        t.TextChanged += (_, _) =>
        {
            if (_filling) return;
            if (double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && x > 0 && x <= 1000 && double.IsFinite(x))
            { _badInput.Remove(id); t.Classes.Remove("bad"); SetStep(k, st => set(st, x)); }
            else { _badInput.Add(id); if (!t.Classes.Contains("bad")) t.Classes.Add("bad"); Dirty(); }
        };
        return t;
    }

    private static readonly (string Text, ThrottleMode? Mode)[] TvItems =
        [("沿用", null), ("全開", ThrottleMode.Open), ("全關", ThrottleMode.Close), ("開度 %", ThrottleMode.Position), ("壓力 Torr", ThrottleMode.Pressure)];

    private Control TvModeCell(int k, ProcessStep s)
    {
        if (s.Pumping == PumpMode.Base) return new TextBlock { Text = "自動全開", Foreground = DimText, VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0) };
        if (s.Pumping == PumpMode.Vent) return new TextBlock { Text = "自動關", Foreground = DimText, VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0) };
        var cmb = new ComboBox { ItemsSource = TvItems.Select(x => x.Text).ToList(), SelectedIndex = Array.FindIndex(TvItems, x => x.Mode == s.Throttle?.Mode), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = _rEdit };
        cmb.SelectionChanged += (_, _) =>
        {
            if (_filling || cmb.SelectedIndex < 0) return;
            var mode = TvItems[cmb.SelectedIndex].Mode;
            if (mode == _steps[k].Throttle?.Mode) return;
            double def = mode switch { ThrottleMode.Pressure => 1, ThrottleMode.Position => 50, _ => 0 };
            _steps[k] = _steps[k] with { Throttle = mode is { } m ? new ThrottleSetting(m, def) : null };
            _sel = k;
            RebuildTable(); Dirty();
        };
        return cmb;
    }

    private Control? TvValueCell(int k, ProcessStep s) => s.Throttle switch
    {
        { Mode: ThrottleMode.Pressure } t => NumBox(k, "控壓閥壓力", t.Value, 0.01, 10, "0.###", (x, v) => x with { Throttle = new(ThrottleMode.Pressure, v) }),
        { Mode: ThrottleMode.Position } t => NumBox(k, "控壓閥開度", t.Value, 0, 100, "0.#", (x, v) => x with { Throttle = new(ThrottleMode.Position, v) }),
        _ => null,
    };

    private Control PumpCell(int k, ProcessStep s)
    {
        var cmb = new ComboBox { ItemsSource = PumpItems.Select(x => x.Text).ToList(), SelectedIndex = Array.FindIndex(PumpItems, x => x.Mode == s.Pumping), HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = _rEdit };
        cmb.SelectionChanged += (_, _) =>
        {
            if (_filling || cmb.SelectedIndex < 0) return;
            var mode = PumpItems[cmb.SelectedIndex].Mode;
            if (mode == _steps[k].Pumping) return;
            var x = _steps[k] with { Pumping = mode };
            if (mode == PumpMode.Base) x = x with { Pump = x.Pump ?? new PumpParams(), TimeS = Math.Max(x.TimeS, 1800), Mfc = null, Valves = 0, Purge = false };
            else if (mode == PumpMode.Vent) x = x with { Vent = x.Vent ?? new VentParams(), TimeS = Math.Max(x.TimeS, 600), Mfc = null, Valves = 0, Purge = false };
            else if (_steps[k].Pumping is PumpMode.Base or PumpMode.Vent) x = x with { End = StepEnd.Time, TimeS = 10 };
            _steps[k] = x.Normalized();
            _sel = k;
            RebuildTable(); Dirty();
        };
        return cmb;
    }

    private bool InBoardLoop(int k) => Current.LoopOf(k) is { } l && Current.IsBoardLoop(l);

    private Control? ValveCell(int k, ProcessStep s, int bit)
    {
        if (s.Pumping is PumpMode.Base or PumpMode.Vent) return null;
        bool on = (s.Valves >> bit & 1) != 0;
        var b = new Button
        {
            Content = on ? "開" : "", Background = on ? OnBg : Brushes.Transparent, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, CornerRadius = new(0), Padding = new(0), MinHeight = 22, IsEnabled = _rEdit,
        };
        ToolTip.SetTip(b, $"AV{bit + 1} {ValveNames.Label(_valveNames, bit)}：點一下開 / 關");
        b.Click += (_, _) =>
        {
            _steps[k] = _steps[k] with { Valves = (ushort)(_steps[k].Valves ^ (1 << bit)) };
            bool now = (_steps[k].Valves >> bit & 1) != 0;
            b.Content = now ? "開" : ""; b.Background = now ? OnBg : Brushes.Transparent;
            Select(k); Dirty();
        };
        return b;
    }

    private Control? PurgeCell(int k, ProcessStep s)
    {
        if (s.Pumping is PumpMode.Base or PumpMode.Vent) return null;
        if (InBoardLoop(k)) return new TextBlock { Text = "自動開", Foreground = DimText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var b = new Button
        {
            Content = s.Purge ? "開" : "", Background = s.Purge ? OnBg : Brushes.Transparent, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, CornerRadius = new(0), Padding = new(0), MinHeight = 22, IsEnabled = _rEdit,
        };
        b.Click += (_, _) =>
        {
            _steps[k] = _steps[k] with { Purge = !_steps[k].Purge };
            b.Content = _steps[k].Purge ? "開" : ""; b.Background = _steps[k].Purge ? OnBg : Brushes.Transparent;
            Select(k); Dirty();
        };
        return b;
    }

    private Control? MfcCell(int k, ProcessStep s, int ch)
    {
        if (s.Pumping is PumpMode.Base or PumpMode.Vent) return new TextBlock { Text = "關", Foreground = DimText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var fs = _m?.Config.Mfc.Channels[ch].FullScale ?? 2000;
        var t = NullableBox(k, $"MFC{ch + 1}", s.Mfc is { } m && ch < m.Length ? m[ch] : null, 0, fs, (x, v) =>
        {
            var arr = x.Mfc is { Length: 8 } cur ? (double?[])cur.Clone() : new double?[8];
            arr[ch] = v;
            return x with { Mfc = arr.Any(a => a is not null) ? arr : null };
        }, "0.#");
        _mfcBoxes.Add((k, ch, t));
        return t;
    }

    private Control EstCell(int k, ProcessStep s)
    {
        var t = new TextBlock { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12, Margin = new(0, 0, 4, 0) };
        _estCells.Add((k, t));
        return t;
    }

    private static string Hms(double s) => TimeSpan.FromSeconds(Math.Round(s)).ToString(@"hh\:mm\:ss");

    private string HeatShort(ProcessStep s)
    {
        var h = s.Heat;
        if (h is null) return "（未選）";
        var used = Enumerable.Range(0, Math.Min(16, h.HeaterSpDegC.Length)).Where(i => h.HeaterSpDegC[i] > 0).ToList();
        return used.Count == 0 ? "（未選）" : $"{used.Count} 組 ±{h.ToleranceC:0.#}";
    }

    private string EstText(int k, ProcessStep s)
    {
        if (s.Pumping == PumpMode.Base) return "看抽氣";
        if (s.Pumping == PumpMode.Vent) return "看回填";
        if (s.End == StepEnd.Temperature) return "看升溫";
        if (s.End == StepEnd.Pressure) return "看壓力";
        var l = Current.LoopOf(k);
        double t = s.TimeS * (l?.Count ?? 1);
        return l is null ? (t < 60 ? $"{t:0.###} s" : Hms(t)) : $"×{l.Count} {Hms(t)}";
    }

    /// <summary>更新計算欄（MFC 沿用值、預估時間、總時間）與「改過」黃底 / 選取欄底色。</summary>
    private void RefreshComputed()
    {
        var cur = Current;
        var at = new ProcessRecipe { Steps = _steps.Select(s => s.Normalized()).ToList() }.MfcAtSteps();
        foreach (var (k, ch, box) in _mfcBoxes)
            if (k < at.Count && k > 0) box.Watermark = Fmt(at[k - 1][ch], "0.#");
            else if (k == 0) box.Watermark = "0";
        foreach (var (k, t) in _estCells)
            if (k < _steps.Count) t.Text = EstText(k, _steps[k]);
        foreach (var (cell, k, key) in _keyCells)
        {
            if (k >= _steps.Count) continue;
            var orig = _recipe.Steps.ElementAtOrDefault(k);
            bool changed = orig is null || key(orig) != key(_steps[k]);
            cell.Background = changed ? ChgBg : k == _sel ? SelBg : Brushes.White;
        }
        double fixedS = 0;
        for (int k = 0; k < _steps.Count; k++)
            if (_steps[k].Pumping is not (PumpMode.Base or PumpMode.Vent) && _steps[k].End == StepEnd.Time)
                fixedS += _steps[k].TimeS * (cur.LoopOf(k)?.Count ?? 1);
        C<TextBlock>("TxtRTotal").Text = _steps.Count == 0 ? "" :
            $"共 {_steps.Count} 步、{_loops.Count} 個重複區段，預估 {Hms(fixedS)} + 抽氣 / 升溫 / 壓力等待。黃底 = 這次改過的格子";
    }

    // ------------------------------------------------------------ 下方細節區
    private bool _detailLoop;

    private void RenderDetail()
    {
        var head = C<TextBlock>("TxtRDetailHead");
        var ops = C<StackPanel>("PnlRStepOps");
        var p = C<StackPanel>("PnlRDetail");
        ops.Children.Clear();
        p.Children.Clear();
        if (_steps.Count == 0) { head.Text = "沒有步驟：按「＋ 空白 Step」或「＋ 從範本插入」"; return; }
        int k = Math.Clamp(_sel, 0, _steps.Count - 1);
        var s = _steps[k];
        var cur = Current;
        void Op(string text, string tip, bool enabled, Action a)
        {
            var b = new Button { Content = text, Padding = new(8, 1), FontSize = 12, IsEnabled = enabled && _rEdit };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => { a(); RebuildTable(); Dirty(); };
            ops.Children.Add(b);
        }

        if (_detailLoop)
        {
            RenderLoopEditor(k, head, p);
            return;
        }
        var l = cur.LoopOf(k);
        head.Text = $"Step {k + 1}「{s.Name}」" + (l is null ? "" : $"　在重複區段 Step {l.From + 1}~{l.To + 1} ×{l.Count}（{(cur.IsBoardLoop(l) ? "製程板" : "IPC")}）");
        Op("◀ 前移", "跟前一步交換", k > 0 && cur.LoopOf(k - 1) == l, () => { (_steps[k - 1], _steps[k]) = (_steps[k], _steps[k - 1]); _sel = k - 1; });
        Op("後移 ▶", "跟後一步交換", k < _steps.Count - 1 && cur.LoopOf(k + 1) == l, () => { (_steps[k + 1], _steps[k]) = (_steps[k], _steps[k + 1]); _sel = k + 1; });
        Op("複製", "複製這一步插在後面", _steps.Count < ProcessRecipe.MaxSteps, () =>
        {
            _steps.Insert(k + 1, Clone(_steps[k]) with { Name = _steps[k].Name + " 複製" });
            _loops = _loops.Select(x => x.From > k ? x with { From = x.From + 1, To = x.To + 1 } : x.To >= k ? x with { To = x.To + 1 } : x).ToList();
            _sel = k + 1;
        });
        Op("刪除", "刪除這一步", true, () =>
        {
            _steps.RemoveAt(k);
            _loops = _loops.Select(x => x.From > k ? x with { From = x.From - 1, To = x.To - 1 } : x.To >= k ? x with { To = x.To - 1 } : x)
                .Where(x => x.To >= x.From).ToList();
        });
        Op("⟲ 重複…", "從這一步開始設重複區段", true, () => _detailLoop = true);

        p.Children.Add(new TextBlock { Text = RecipeText.StepSummary(s.Normalized()), TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        if (l is not null && cur.IsBoardLoop(l))
            p.Children.Add(new TextBlock { Text = "重複區段交給製程板：每步依時間結束（≤ 60 s）、只動閥 / RF / MFC；ALD VALVE PURGE 自動開", Foreground = DimText, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        else if (s.Valves != 0 && s.End == StepEnd.Time && s.TimeS < ProcessRecipe.MinIpcStepS)
            p.Children.Add(new TextBlock { Text = "⚠ 開閥時間小於 1 s：要放進重複區段交給製程板（IPC 計時只有約 0.2 s 精度）", Foreground = WarnText, FontSize = 12, TextWrapping = TextWrapping.Wrap });

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        Control Field(string label, Control box, string unit = "")
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(0, 2, 14, 2) };
            sp.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
            box.Width = 80;
            sp.Children.Add(box);
            if (unit.Length > 0) sp.Children.Add(new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center, Foreground = DimText, FontSize = 12 });
            return sp;
        }
        if (s.Pumping == PumpMode.Base)
        {
            var pp = s.Pump ?? new PumpParams();
            row.Children.Add(Field("切 Turbo 壓力（crossover）", TorrBox(k, "crossover", pp.CrossoverTorr, (x, v) => x with { Pump = (x.Pump ?? new()) with { CrossoverTorr = v } }), "Torr"));
            row.Children.Add(Field("Turbo 起轉逾時", NumBox(k, "Turbo 起轉", pp.TurboSpinUpTimeoutS, 10, 3600, "0", (x, v) => x with { Pump = (x.Pump ?? new()) with { TurboSpinUpTimeoutS = v } }), "s"));
        }
        else if (s.Pumping == PumpMode.Vent)
        {
            var vp = s.Vent ?? new VentParams();
            row.Children.Add(Field("Turbo 降速逾時", NumBox(k, "Turbo 降速", vp.TurboSpinDownTimeoutS, 10, 7200, "0", (x, v) => x with { Vent = (x.Vent ?? new()) with { TurboSpinDownTimeoutS = v } }), "s"));
        }
        else if (s.End == StepEnd.Pressure)
        {
            var cb = new CheckBox { Content = "等壓力「升到」目標（充氣）；沒勾 = 抽到目標以下", IsChecked = s.PressureRising, IsEnabled = _rEdit, FontSize = 13 };
            cb.IsCheckedChanged += (_, _) => SetStep(k, x => x with { PressureRising = cb.IsChecked == true });
            row.Children.Add(cb);
        }
        if (row.Children.Count > 0) p.Children.Add(row);
        if (s.End == StepEnd.Temperature && s.Pumping is not (PumpMode.Base or PumpMode.Vent)) p.Children.Add(HeatEditor(k, s));
    }

    private Control HeatEditor(int k, ProcessStep s)
    {
        var h = s.Heat ?? new HeatParams();
        var names = HeaterNames;
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        for (int ch = 0; ch < 16 && ch < h.HeaterSpDegC.Length; ch++)
        {
            if (!(h.HeaterSpDegC[ch] > 0)) continue;
            int c = ch;
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Margin = new(0, 1, 12, 1) };
            sp.Children.Add(new TextBlock { Text = $"#{c + 1} {names[c]}", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
            var box = NumBox(k, $"溫度 #{c + 1}", h.HeaterSpDegC[c], 1, _m?.Config.Heaters.Channels[c].LimitDegC ?? 650, "0", (x, v) =>
            {
                var arr = (double[])(x.Heat ?? new HeatParams()).HeaterSpDegC.Clone(); arr[c] = v;
                return x with { Heat = (x.Heat ?? new HeatParams()) with { HeaterSpDegC = arr } };
            });
            box.Width = 56; box.BorderThickness = new(1);
            sp.Children.Add(box);
            sp.Children.Add(new TextBlock { Text = "°C", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
            var x = new Button { Content = "✕", Padding = new(5, 0), MinWidth = 0, IsEnabled = _rEdit };
            x.Click += (_, _) =>
            {
                var arr = (double[])h.HeaterSpDegC.Clone(); arr[c] = 0;
                _steps[k] = _steps[k] with { Heat = h with { HeaterSpDegC = arr } };
                RebuildTable(); Dirty();
            };
            sp.Children.Add(x);
            wrap.Children.Add(sp);
        }
        var add = new ComboBox
        {
            PlaceholderText = "＋ 加入要確認的加熱組", Width = 200, IsEnabled = _rEdit,
            ItemsSource = Enumerable.Range(0, 16).Where(ch => !(ch < h.HeaterSpDegC.Length && h.HeaterSpDegC[ch] > 0)).Select(ch => new ComboBoxItem { Content = $"#{ch + 1} {names[ch]}", Tag = ch }).ToList(),
        };
        add.SelectionChanged += (_, _) =>
        {
            if (_filling || add.SelectedItem is not ComboBoxItem { Tag: int ch }) return;
            var arr = h.HeaterSpDegC.Length == 16 ? (double[])h.HeaterSpDegC.Clone() : new double[16];
            arr[ch] = _m?.HeaterSetpoint(ch) is { } sp && sp > 0 ? Math.Round(sp) : 100;
            _steps[k] = _steps[k] with { Heat = h with { HeaterSpDegC = arr } };
            RebuildTable(); Dirty();
        };
        wrap.Children.Add(add);
        var tol = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(0, 2) };
        tol.Children.Add(new TextBlock { Text = "容差 ±", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        var tb = NumBox(k, "容差", h.ToleranceC, 0.5, 50, "0.0", (x, v) => x with { Heat = (x.Heat ?? new()) with { ToleranceC = v } }); tb.Width = 50; tb.BorderThickness = new(1);
        tol.Children.Add(tb);
        tol.Children.Add(new TextBlock { Text = "°C　穩定", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        var sb = NumBox(k, "穩定時間", h.SettleS, 0, 36000, "0", (x, v) => x with { Heat = (x.Heat ?? new()) with { SettleS = v } }); sb.Width = 56; sb.BorderThickness = new(1);
        tol.Children.Add(sb);
        tol.Children.Add(new TextBlock { Text = "s（加熱在 PM 分頁設定，配方只確認、不改加熱）", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = DimText });
        var all = new StackPanel { Spacing = 2 };
        all.Children.Add(wrap);
        all.Children.Add(tol);
        return all;
    }

    private void RenderLoopEditor(int k, TextBlock head, StackPanel p)
    {
        var cur = Current;
        var l = cur.LoopOf(k);
        head.Text = l is null ? $"設重複區段：從 Step {k + 1} 開始" : $"重複區段 Step {l.From + 1}~{l.To + 1}";
        int from = l?.From ?? k;
        var grid = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        TextBox Box(string text, double w) => new() { Text = text, Width = w, BorderThickness = new(1), IsReadOnly = !_rEdit };
        var fromBox = Box($"{from + 1}", 50);
        var toBox = Box($"{(l?.To ?? Math.Min(_steps.Count - 1, k + 3)) + 1}", 50);
        var cntBox = Box($"{l?.Count ?? 100}", 80);
        var nameBox = Box(l?.Name ?? "ALD", 120);
        foreach (var (t, c) in new (string, Control)[] { ("Step", fromBox), ("到 Step", toBox), ("重複", cntBox), ("次　名稱", nameBox) })
        {
            grid.Children.Add(new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center });
            grid.Children.Add(c);
        }
        p.Children.Add(grid);
        var msg = new TextBlock { Foreground = MsgErr, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var ok = new Button { Content = l is null ? "建立重複區段" : "套用", Background = new SolidColorBrush(Color.Parse("#1565C0")), Foreground = Brushes.White, IsEnabled = _rEdit };
        ok.Click += (_, _) =>
        {
            if (!int.TryParse(fromBox.Text, out var f) || !int.TryParse(toBox.Text, out var t) || !int.TryParse(cntBox.Text, out var n)) { msg.Text = "請填整數"; return; }
            f--; t--;
            if (f < 0 || t >= _steps.Count || t < f) { msg.Text = $"範圍要在 Step 1~{_steps.Count} 之內，而且結束 ≥ 開始"; return; }
            if (n is < 1 or > 60000) { msg.Text = "次數要在 1~60000"; return; }
            var others = _loops.Where(x => x != l).ToList();
            if (others.Any(x => !(t < x.From || f > x.To))) { msg.Text = "跟其他重複區段重疊"; return; }
            others.Add(new StepLoop(f, t, n) { Name = (nameBox.Text ?? "").Trim() });
            _loops = others.OrderBy(x => x.From).ToList();
            _sel = f; _detailLoop = false;
            RebuildTable(); Dirty();
        };
        btns.Children.Add(ok);
        if (l is not null)
        {
            var del = new Button { Content = "移除重複區段（步驟保留）", IsEnabled = _rEdit };
            del.Click += (_, _) => { _loops.Remove(l); _detailLoop = false; RebuildTable(); Dirty(); };
            btns.Children.Add(del);
        }
        var cancel = new Button { Content = "取消" };
        cancel.Click += (_, _) => { _detailLoop = false; RenderDetail(); };
        btns.Children.Add(cancel);
        p.Children.Add(btns);
        p.Children.Add(msg);
        string info = l is null ? "" : cur.IsBoardLoop(l)
            ? $"製程板執行（ms 精度）：一個 cycle {cur.ToAld(l).CycleSeconds:0.###} s，共約 {Hms(cur.ToAld(l).TotalSeconds)}，MFC 切換 {cur.ToAld(l).MfcPresets().Count}/{AldRecipe.MaxMfcPresets} 種"
            : "IPC 執行：區段裡有抽氣模式、到壓力 / 溫度或 > 60 s 的步驟，每步精度約 0.2 s（適合清管、抽氣循環）";
        p.Children.Add(new TextBlock { Text = info + "\n區段內全部是「依時間、≤ 60 s、只動閥 / RF / MFC」的步驟 → 交給製程板（ALD cycle）；否則由 IPC 一步一步跑。", FontSize = 12, Foreground = DimText, TextWrapping = TextWrapping.Wrap });
    }

    // ------------------------------------------------------------ 每 200 ms
    private void RenderRecipe()
    {
        bool edit = Can(Permission.EditRecipe) && !_recipeIsTemplate;
        if (edit != _rEdit)
        {
            _rEdit = edit;
            C<Grid>("PnlRecipeHead").IsEnabled = edit;
            foreach (var b in new[] { "BtnRStepAdd", "BtnRStepTpl", "BtnRLoop", "BtnRValveNames", "BtnRecipeSave" }) C<Button>(b).IsEnabled = edit;
            RebuildTable();
        }
        bool canEdit = Can(Permission.EditRecipe);
        C<Button>("BtnRecipeNew").IsEnabled = canEdit;
        C<Button>("BtnRecipeCopy").IsEnabled = canEdit;
        C<Button>("BtnRecipeSaveAs").IsEnabled = canEdit;
        var lockBox = C<Border>("BdRecipeLock");
        lockBox.IsVisible = !canEdit;
        if (!canEdit)
            C<TextBlock>("TxtRecipeLock").Text = _mode == ControlMode.Online
                ? "ONLINE 中：配方只能看。要修改請先回主頁按 Go Offline。"
                : "目前權限只能看配方，要修改請用工程師以上帳號登入（右上角使用者鈕）。";
        if (_checkDirty) { _checkDirty = false; _dirty = FormDiffers(); }
        var r = _recipe;
        C<TextBlock>("TxtRecipeRev").Text = _recipeIsTemplate ? "📄 範本（唯讀）" :
            (_recipePath is null ? "未存檔的新配方" : r.Revision == 0 ? "Rev -" : $"Rev {r.Revision}" +
            (r.ModifiedAt is { } t ? $"　{r.ModifiedBy} {t:MM-dd HH:mm}" : "")) + (_dirty ? "　● 未存檔" : "");
    }
}
