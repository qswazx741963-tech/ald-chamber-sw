using Ald.Core;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 控制模式 ONLINE / OFFLINE（Ald.Core.ControlModes）與主頁 Sequence 選單。
/// ONLINE 時手動 / 編輯 / 保養類權限鎖住（Can() 會一起判斷），只能從 Sequence 執行流程。
/// 每個 Sequence 先跳確認視窗：說明會做什麼、需要的輸入、開始前檢查結果，按「執行」才開始。
/// 模式切換寫事件記錄；程式重開一律 OFFLINE。
/// </summary>
public partial class MainWindow
{
    private ControlMode _mode = ControlMode.Offline;

    private static readonly IBrush ModeOnline = new SolidColorBrush(Color.Parse("#2E9E4F"));
    private static readonly IBrush ModeOffline = new SolidColorBrush(Color.Parse("#6B7785"));

    /// <summary>目前確認視窗要執行的 Sequence：檢查（回傳不能執行的原因）與執行。</summary>
    private Func<List<string>>? _seqCheck;

    /// <summary>切換被擋下的原因，顯示在控制模式卡上 15 秒（狀態列字太小容易漏看）。</summary>
    private string _modeRefused = "";
    private DateTime _modeRefusedAt;
    private Action? _seqRun;

    private void WireMode()
    {
        C<Button>("BtnOnline").Click += (_, _) => ToggleMode();

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(string text, Action open)
        {
            var mi = new MenuItem { Header = text, FontSize = 15, MinWidth = 240 };
            mi.Click += (_, _) => open();
            menu.Items.Add(mi);
        }
        Add("自動跑片（送片 → 製程 → 取片）", () => OpenSeq("自動跑片",
            "Loadlock 上的片：LL 抽氣 → 送片到 PM → 依配方製程 → 取片回 Loadlock →（配方勾選時）PM 回填。完成後藍燈請人員取片。",
            recipe: true, wafer: true,
            check: r => r is null ? new() { "請選配方" } : Check(r).Concat(AutoRunJob.Precheck(r, _m!.Snapshot, _wafers!)).Distinct().ToList(),
            run: (r, w) => RunAuto(r!, w)));
        Add("只跑製程（片已在 PM）", () => OpenSeq("只跑製程",
            "片已經在 PM（或空跑）：依配方抽真空 → 確認溫度 → 通氣 → ALD →（配方勾選時）回填。不會送片 / 取片。",
            recipe: true, wafer: true,
            check: r => r is null ? new() { "請選配方" } : Check(r),
            run: (r, w) => RunRecipe(r!, w)));
        Add("批次（多片）…", () => { GoTab("批次"); _status = "在批次頁排好片，按「開始批次」"; });
        menu.Items.Add(new Separator());
        Add("PM 抽真空", () => OpenSeq("PM 抽真空", "Dry pump → 粗抽到 crossover → Turbo 到速 → 開 Turbo GV → 到 base pressure。",
            check: _ => new(), run: (_, _) => RunRecipe(ProcessRecipe.PumpOnly("抽真空"))));
        Add("PM 回填大氣", () => OpenSeq("PM 回填大氣", "關 Turbo GV → 停 Turbo → 開 Vent 回填到大氣。PM 裡有片也會回填，請確認。",
            check: _ => new(), run: async (_, _) =>
            {
                if (PmDangerous(out var why) && !await Confirm("PM 回填大氣", $"注意：{why}。\n回填後 PM 回到大氣。", danger: true, okText: "回填")) return;
                RunRecipe(ProcessRecipe.VentOnly("回填大氣"));
            }));
        menu.Items.Add(new Separator());
        Add("送片 LL → PM", () => OpenSeq("送片 LL → PM", "開 SV → 手臂伸入 → Wafer lift 上升接片 → 手臂退回 → 關 SV。",
            check: _ => TransferSequencer.Precheck(TransferDirection.LoadToPm, _m!.Snapshot, _wafers!).ToList(),
            run: (_, _) => RunTransfer(TransferDirection.LoadToPm)));
        Add("取片 PM → LL", () => OpenSeq("取片 PM → LL", "開 SV → 手臂伸入 → Wafer lift 下降放片 → 手臂退回 → 關 SV。完成後藍燈請人員取片。",
            check: _ => TransferSequencer.Precheck(TransferDirection.UnloadToLoadlock, _m!.Snapshot, _wafers!).ToList(),
            run: (_, _) => RunTransfer(TransferDirection.UnloadToLoadlock)));
        Add("Loadlock 抽氣", () => OpenSeq("Loadlock 抽氣", "SLK 抽氣序列：Loadlock 抽到可以開 SV 的壓力。",
            check: _ => new(), run: (_, _) => Ll(LoadlockCommand.Pump, confirm: false), usesPm: false));
        Add("Loadlock 洩壓", () => OpenSeq("Loadlock 洩壓", "SLK 洩壓序列：Loadlock 回到大氣，之後可以開蓋放片 / 取片。",
            check: _ => new(), run: (_, _) => Ll(LoadlockCommand.Vent, confirm: false), usesPm: false));
        // 最近使用 3 項（規格書 3.5 #3）：選單最上面，點了一樣先跳確認視窗
        var fixedItems = menu.Items.Cast<object>().ToList();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (_recentSeq.Count > 0)
            {
                menu.Items.Add(new MenuItem { Header = "最近使用", IsEnabled = false, FontSize = 12, FontWeight = FontWeight.Bold });
                foreach (var (text, reopen, file) in _recentSeq)
                {
                    var mi = new MenuItem { Header = "  " + text, FontSize = 15, MinWidth = 240 };
                    mi.Click += (_, _) => { reopen(); if (file is not null) C<ComboBox>("CmbSeqRecipe").SelectedItem = file; };
                    menu.Items.Add(mi);
                }
                menu.Items.Add(new Separator());
            }
            foreach (var it in fixedItems) menu.Items.Add(it);
        };
        C<Button>("BtnSeq").Flyout = menu;

        // 製程模式（PEALD / O3）：拆換硬體後由工程師在 OFFLINE 切換，走同一個確認視窗
        var pm = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var target in ProcessModes.All)
        {
            var mi = new MenuItem { Header = $"切到 {ProcessModes.Text(target)} 模式", FontSize = 15, MinWidth = 200 };
            mi.Click += (_, _) => OpenSeq($"切換製程模式 → {ProcessModes.Text(target)}",
                $"目前 {ProcessModes.Text(_m!.ProcessMode.State.Mode)} 模式，PM 上偵測到{ProcessModes.Text(_m.Snapshot.Kit)}。\n" +
                $"請確認 {ProcessModes.Text(target)} 的硬體已經裝好（KIT_ID 插頭也換上）。切換後只能跑製程類型為 {ProcessModes.Text(target)} 的配方" +
                (target == ProcessMode.O3 ? "，RF 會被互鎖擋住。" : "，O3 配方不能跑。"),
                check: _ => ProcessModes.SwitchProblems(_role, _mode, Busy, _m.Snapshot, _m.ProcessMode.State.Mode, target, _m.Config.Process.RfReady),
                run: (_, _) =>
                {
                    var from = ProcessModes.Text(_m.ProcessMode.State.Mode);
                    try { _m.ProcessMode.Set(target, _user ?? ""); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _status = $"製程模式存檔失敗：{e.Message}"; return; }
                    _status = $"製程模式 {from} → {ProcessModes.Text(target)}";
                    _alarmLog?.Add(OpSource, "Info", _status, evt: "OPERATOR");
                },
                needRunPermission: false);
            pm.Items.Add(mi);
        }
        C<Button>("BtnProcMode").Flyout = pm;

        C<Button>("BtnSeqCancel").Click += (_, _) => C<Border>("PnlSeq").IsVisible = false;
        C<Button>("BtnSeqOk").Click += (_, _) =>
        {
            var errs = _seqCheck?.Invoke() ?? new();
            if (errs.Count > 0) { C<TextBlock>("TxtSeqErr").Text = "不能執行：\n" + string.Join("\n", errs); return; }
            C<Border>("PnlSeq").IsVisible = false;
            if (_seqPending is { } pend)
            {
                var file = C<StackPanel>("PnlSeqRecipe").IsVisible ? C<ComboBox>("CmbSeqRecipe").SelectedItem as string : null;
                var text = file is null ? pend.Title : $"{pend.Title}（{Path.GetFileNameWithoutExtension(file)}）";
                _recentSeq.RemoveAll(x => x.Text == text);
                _recentSeq.Insert(0, (text, pend.Reopen, file));
                if (_recentSeq.Count > 3) _recentSeq.RemoveAt(3);
            }
            _seqRun?.Invoke();
        };
        C<ComboBox>("CmbSeqRecipe").SelectionChanged += (_, _) => C<TextBlock>("TxtSeqErr").Text = "";
    }

    private readonly List<(string Text, Action Reopen, string? File)> _recentSeq = new();
    private (string Title, Action Reopen)? _seqPending;
    private void RememberSeq(string title, Action reopen) => _seqPending = (title, reopen);

    private TabItem? Tab(string header) => C<TabControl>("Tabs").Items.OfType<TabItem>().FirstOrDefault(t => t.Header?.ToString()?.StartsWith(header) == true);

    /// <param name="check">開始前檢查（參數 = 選的配方，沒選配方欄位時是 null）</param>
    private void OpenSeq(string title, string desc, Func<ProcessRecipe?, List<string>> check, Action<ProcessRecipe?, string> run,
                         bool recipe = false, bool wafer = false, bool needRunPermission = true, bool usesPm = true)
    {
        RememberSeq(title, () => OpenSeq(title, desc, check, run, recipe, wafer, needRunPermission, usesPm));
        if (_m is null || _wafers is null) return;
        C<TextBlock>("TxtSeqTitle").Text = title;
        C<TextBlock>("TxtSeqDesc").Text = desc;
        C<TextBlock>("TxtSeqErr").Text = "";
        C<StackPanel>("PnlSeqRecipe").IsVisible = recipe;
        C<StackPanel>("PnlSeqWafer").IsVisible = wafer;
        var cmb = C<ComboBox>("CmbSeqRecipe");
        if (recipe)
        {
            var files = Directory.Exists(_recipeDir)
                ? Directory.GetFiles(_recipeDir, "*.json").Select(Path.GetFileName).OfType<string>().OrderBy(x => x).ToList() : new();
            var keep = cmb.SelectedItem as string;
            cmb.ItemsSource = files;
            cmb.SelectedItem = keep is not null && files.Contains(keep) ? keep : null;
        }
        if (wafer) C<TextBox>("TxtSeqWafer").Text = _wafers.Loadlock == true ? _wafers.LoadlockId : _wafers.Pm == true ? _wafers.PmId : "";

        ProcessRecipe? Load()
        {
            if (!recipe || cmb.SelectedItem is not string f) return null;
            try { return RecipeFile.Load(Path.Combine(_recipeDir, f)); }
            catch (Exception e) { C<TextBlock>("TxtSeqErr").Text = $"配方讀取失敗：{e.Message}"; return null; }
        }
        _seqCheck = () =>
        {
            var e = new List<string>();
            if (needRunPermission && !Can(Permission.RunRecipe)) e.Add("需要操作員以上登入");
            if (Busy) e.Add("已有流程在執行");
            if (usesPm && needRunPermission && _chamber?.State.PmMaintenance == true) e.Add($"PM 在維修中（{_chamber.State.Reason}），請先結束維修");
            var r = Load();
            e.AddRange(check(r));
            return e.Distinct().ToList();
        };
        _seqRun = () =>
        {
            var r = Load();
            string w = (C<TextBox>("TxtSeqWafer").Text ?? "").Trim();
            _alarmLog?.Add(OpSource, "Info", $"Sequence：{title}{(r is null ? "" : $"（配方 {r.Name}）")}{(w.Length > 0 ? $" 晶圓 {w}" : "")}", evt: "OPERATOR");
            run(r, w);
        };
        if (!recipe) { var e = _seqCheck(); if (e.Count > 0) C<TextBlock>("TxtSeqErr").Text = "目前不能執行：\n" + string.Join("\n", e); }
        C<Border>("PnlSeq").IsVisible = true;
    }

    private async void ToggleMode()
    {
        if (_m is null) return;
        bool toOnline = _mode == ControlMode.Offline;
        if (!await Confirm(toOnline ? "Go Online" : "Go Offline", toOnline
                ? "切到 ONLINE（生產模式）：只能從 Sequence 執行流程，手動 / 改配方 / 晶圓位置 / 保養會鎖住。"
                : "切回 OFFLINE（工程模式）：可以手動操作與編輯。")) return;
        if (_mode == ControlMode.Offline)
        {
            var e = ControlModes.GoOnlineProblems(_role, _m.Snapshot, _m.Alarms.AnyAlarm, _wafers?.Loadlock, _wafers?.Pm, HeaterMismatch, Busy);
            if (_chamber?.State.PmMaintenance == true) e.Add($"PM 在維修中（{_chamber.State.Reason}）");
            if (_ckpt is not null && !_ckptRunning) e.Add("上次製程中斷還沒處理（按上方黃條「一鍵復原」）");
            if (e.Count > 0) { Refuse("不能切 ONLINE", e); return; }
            _mode = ControlMode.Online;
        }
        else
        {
            var e = ControlModes.GoOfflineProblems(_role, Busy);
            if (e.Count > 0) { Refuse("不能切 OFFLINE", e); return; }
            _mode = ControlMode.Offline;
        }
        _modeRefused = "";
        _status = $"控制模式切到 {ControlModes.Text(_mode)}";
        _alarmLog?.Add(OpSource, "Info", _status, evt: "OPERATOR");
    }

    private void Refuse(string head, List<string> e)
    {
        _status = head + "：" + string.Join("；", e);
        _modeRefused = head + "：\n" + string.Join("\n", e.Select(x => "・" + x));
        _modeRefusedAt = DateTime.Now;
    }

    private void RenderMode()
    {
        bool on = _mode == ControlMode.Online;
        foreach (var (bd, tx) in new[] { ("BdMode", "TxtMode"), ("BdModeTop", "TxtModeTop") })
        {
            C<Border>(bd).Background = on ? ModeOnline : ModeOffline;
            C<TextBlock>(tx).Text = ControlModes.Text(_mode);
        }
        bool refused = _modeRefused.Length > 0 && DateTime.Now - _modeRefusedAt < TimeSpan.FromSeconds(15);
        var hint = C<TextBlock>("TxtModeHint");
        hint.Foreground = refused ? HAlarm : new SolidColorBrush(Color.Parse("#5A6B7D"));
        hint.Text = refused ? _modeRefused : on
            ? "生產模式：只能從 Sequence 執行流程，手動 / 改配方 / 晶圓位置 / 保養已鎖住。"
            : "工程模式：可手動操作與編輯。確認機台正常後按 Go Online。";
        var btn = C<Button>("BtnOnline");
        btn.Content = on ? "Go Offline" : "Go Online";
        btn.Background = on ? new SolidColorBrush(Color.Parse("#E0E0E0")) : ModeOnline;
        btn.Foreground = on ? Brushes.Black : Brushes.White;
        btn.IsEnabled = _m is not null && !Busy && Can(on ? Permission.GoOffline : Permission.GoOnline);
        C<Button>("BtnSeq").IsEnabled = _m is not null && !Busy && Can(Permission.RunRecipe);
        RenderProcessMode();
        C<Button>("BtnAbort").IsEnabled = Busy;
    }

    private static readonly IBrush ProcPeald = new SolidColorBrush(Color.Parse("#6A3FA0"));
    private static readonly IBrush ProcO3 = new SolidColorBrush(Color.Parse("#00838F"));

    /// <summary>頂部列與控制模式卡上的製程模式；模式未設定或跟 KIT_ID 不符時標紅。</summary>
    private void RenderProcessMode()
    {
        if (_m is null) return;
        var st = _m.ProcessMode.State;
        var s = _m.Snapshot;
        bool kitBad = _m.Config.Process.RequireKitId && s.Connected && st.Mode is { } m && s.Kit != ProcessModes.KitFor(m);
        var bd = C<Border>("BdProcTop");
        bd.Background = st.Mode is null || kitBad ? HAlarm : st.Mode == ProcessMode.O3 ? ProcO3 : ProcPeald;
        C<TextBlock>("TxtProcTop").Text = (kitBad ? "⚠ " : "") + ProcessModes.Text(st.Mode);
        var txt = C<TextBlock>("TxtProcMode");
        txt.Text = $"製程模式：{ProcessModes.Text(st.Mode)}" +
                   (st.ChangedAtUtc is { } t ? $"（{st.ChangedBy} {t.ToLocalTime():MM/dd HH:mm} 切換）" : "") +
                   (_m.Config.Process.RequireKitId ? $"\nPM 模組：{ProcessModes.Text(s.Kit)}" : "\nPM 模組：未比對（KIT_ID 尚未接線）") +
                   (st.Note.Length > 0 && st.Mode is null ? $"\n{st.Note}" : "");
        txt.Foreground = st.Mode is null || kitBad ? HAlarm : new SolidColorBrush(Color.Parse("#5A6B7D"));
        C<Button>("BtnProcMode").IsEnabled = !Busy && Can(Permission.SwitchProcessMode);
    }
}
