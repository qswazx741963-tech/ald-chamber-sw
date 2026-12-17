using System.Text;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 保養 → 鋼瓶（前驅物）：6 口卡片、單口設定、更換紀錄，與換鋼瓶精靈（2026-12-17 使用者確認示意圖）。
/// 精靈：自動步驟機台跑、人工步驟逐項勾選（記帳號 / 時間）、不能跳步、斷電可續做；
/// 自燃性口在拆瓶 / 裝瓶 / 開瓶要第二人（另一個工程師帳號密碼）覆核。開始時 PM 自動設為維修中。
/// 限工程師、OFFLINE、沒有其他流程、PM 沒有晶圓。
/// </summary>
public partial class MainWindow
{
    private CanisterStore? _cans;
    private CanisterChangeJob? _can;
    private int _canSetPort;
    private DateTime _canCardsAt = DateTime.MinValue;
    private bool _canDirty = true;
    private string _canStepShown = "";
    private int _canLogShown = -1;

    private bool CanRunning => _can is { Finished: false, State: SequencerState.Running };
    private bool CanActive => _can is { Finished: false };

    private static readonly IBrush CanOrange = new SolidColorBrush(Color.Parse("#E65100"));
    private static readonly IBrush CanBlue = new SolidColorBrush(Color.Parse("#1565C0"));
    private static readonly IBrush CanGreen = new SolidColorBrush(Color.Parse("#1F8A3A"));
    private static readonly IBrush CanGray = new SolidColorBrush(Color.Parse("#B8C1CB"));
    private static readonly IBrush CanRed = new SolidColorBrush(Color.Parse("#B03030"));
    private static readonly IBrush CanLine = new SolidColorBrush(Color.Parse("#B8C4D0"));

    private double ValveOpens(int valve) =>
        _maint?.Rows().FirstOrDefault(r => r.Item.Id == $"ald_v{valve}")?.Total ?? 0;

    private void WireCanister()
    {
        if (_m is null) return;
        var cfg = _m.Config.Canister;
        _cans = new CanisterStore(cfg.Path);
        if (_cans.Note.Length > 0) _alarmLog?.Add("鋼瓶", "Warning", _cans.Note, evt: "EVENT");
        _cans.Changed += () => _canDirty = true;

        // 斷電 / 重開後找回進行中的換鋼瓶
        _can = CanisterChangeJob.Resume(_m, cfg, _cans, ValveOpens);
        if (_can is not null)
        {
            HookCan(_can);
            _alarmLog?.Add("鋼瓶", "Warning", $"找到未完成的換鋼瓶（{_can.Port.Title}，停在「{_can.Current.Title}」），到 保養 → 鋼瓶 繼續", evt: "EVENT");
        }

        // 單口設定
        var valves = Enumerable.Range(1, 7).Select(i => $"AV{i}" + (_valveNames.Length >= i && !string.IsNullOrWhiteSpace(_valveNames[i - 1]) ? $"（{_valveNames[i - 1]}）" : "")).ToList();
        C<ComboBox>("CmbCsValve").ItemsSource = valves;
        C<ComboBox>("CmbCsHeater").ItemsSource = new[] { "無（沒有加熱）" }.Concat(_m.Config.Heaters.Channels.Select((h, i) => $"{i + 1}. {h.Name}")).ToList();
        C<ComboBox>("CmbCsMfc").ItemsSource = new[] { "無（只抽真空清管）" }.Concat(_m.Config.Mfc.Channels.Select((c, i) => $"MFC{i + 1} {c.Name}")).ToList();
        C<Button>("BtnCsCancel").Click += (_, _) => C<Border>("PnlCanSet").IsVisible = false;
        C<Button>("BtnCsOk").Click += async (_, _) => await SaveCanPort();

        // 精靈
        C<Button>("BtnCanRun").Click += async (_, _) => await RunCanAuto();
        C<Button>("BtnCanPause").Click += (_, _) => _can?.Pause();
        C<Button>("BtnCanBack").Click += async (_, _) =>
        {
            if (_can is null || !await Confirm("回到裝瓶重做", "驗漏不合格：回到「換新墊片、鎖扭力」，重新換墊片、鎖扭力（勾選與覆核要重做），再驗漏一次。")) return;
            _can.BackToInstall();
        };
        C<Button>("BtnCanAbort").Click += async (_, _) =>
        {
            if (_can is null) return;
            string? why = await Ask("中止換鋼瓶",
                $"中止後：自動步驟停下、關 ALD 閥與載氣，寫一筆「中止」紀錄；PM 維持維修中。\n" +
                $"⚠ 管路可能還沒清管或鋼瓶還沒鎖好，請照現場狀態處理後再重新開始。\n請填中止原因：", danger: true, input: "中止原因");
            if (why is null) return;
            _can.Abort(_user ?? "", why);
            _alarmLog?.Add(OpSource, "Warning", $"換鋼瓶中止：{_can.Port.Title}：{why}", evt: "OPERATOR");
            _canDirty = true;
        };
        C<Button>("BtnCanInfo").Click += (_, _) =>
        {
            if (_can is null) return;
            var serial = (C<TextBox>("TxtCanSerial").Text ?? "").Trim();
            if (serial.Length == 0) { _status = "請輸入新瓶序號"; return; }
            _can.SetNewInfo(serial, C<TextBox>("TxtCanLot").Text ?? "", (double)(C<NumericUpDown>("NumCanWeight").Value ?? 0));
            _status = $"新瓶資料已存：{serial}";
        };
        C<Button>("BtnCanReview").Click += (_, _) => CanReview();
        C<Button>("BtnCanNext").Click += async (_, _) => await CanNext();
        C<ListBox>("LstCanHist").SelectionChanged += (_, _) => ShowCanMarks();
    }

    private void HookCan(CanisterChangeJob j) =>
        j.Logged += msg => _alarmLog?.Add("換鋼瓶", msg.StartsWith("失敗") ? "Alarm" : "Info", $"{j.Port.Title}：{msg}", evt: "STEP");

    // ------------------------------------------------------------ 開始

    /// <summary>不能開始換鋼瓶的原因。</summary>
    private List<string> CanStartProblems()
    {
        var e = new List<string>();
        if (_m is null) { e.Add("沒有連線"); return e; }
        if (!Access.Can(_role, Permission.Maintenance)) e.Add("需要工程師以上");
        if (_mode != ControlMode.Offline) e.Add("要先切 OFFLINE");
        if (Busy) e.Add("有其他流程在執行");
        if (CanActive) e.Add("已有換鋼瓶在進行");
        if (_wafers?.Pm != false) e.Add(_wafers?.Pm == true ? "PM 有晶圓，請先取片" : "PM 晶圓位置不明");
        var s = _m.Snapshot;
        if (!s.Connected) e.Add("主控板未連線");
        else if (s.SafeState) e.Add("安全狀態，請先 Reset");
        return e;
    }

    private async Task StartCan(int no)
    {
        if (_m is null || _cans is null) return;
        var e = CanStartProblems();
        if (e.Count > 0) { _status = "不能開始換鋼瓶：" + string.Join("；", e); return; }
        var p = _cans.Port(no);
        var pe = p.Problems().ToList();
        if (pe.Count > 0) { _status = $"口 {no} 設定不完整：{string.Join("；", pe)}（按「設定…」）"; return; }
        int n = CanisterProcedure.Steps(p, !p.Installed).Count;
        var c = _m.Config.Canister;
        string body = (p.Installed ? $"更換 {p.Title}（舊瓶 {Dash(p.Serial)}）" : $"在口 {no} 安裝新鋼瓶（{p.Chemical}）") +
            $"，共 {n} 步，不能跳步，中途可暫停、斷電後可續做。\n" +
            $"• 開始後 PM 設為「維修中」（Sequence 不用 PM、不能 Go Online），完成後跑過測試配方再到 PM 分頁解除。\n" +
            $"• 機台會關 Turbo GV、用 Dry pump 抽；清管 拆前 ×{c.PrePurgeCycles} / 裝後 ×{c.PostPurgeCycles}" +
            (p.HasBypass && p.CarrierMfc > 0 ? $"（抽到 {c.PumpTorr:0.##} Torr ↔ MFC{p.CarrierMfc} 充 N2 到 {c.FillTorr:0} Torr）" : "（只抽真空）") + "。\n" +
            (p.NeedsReview ? "• 這口要第二人覆核（另一位工程師的帳號密碼）。\n" : "") +
            $"• 驗漏上限 {c.LeakLimitMtorrPerMin:0.##} mTorr/min。";
        if (!await Confirm(p.Installed ? "開始換鋼瓶" : "開始安裝新鋼瓶", body, danger: p.Pyrophoric)) return;
        try
        {
            _can = CanisterChangeJob.Start(_m, c, _cans, no, _user ?? "", ValveOpens);
            HookCan(_can);
            if (_chamber is { State.PmMaintenance: false })
                _chamber.Set(true, $"換鋼瓶（{p.Title}）", _user ?? "");
            _alarmLog?.Add(OpSource, "Warning", $"{(p.Installed ? "開始換鋼瓶" : "開始安裝新鋼瓶")}：{p.Title}（PM 設為維修中）", evt: "OPERATOR");
            _canStepShown = "";
            await RunCanAuto();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException) { _status = $"不能開始：{ex.Message}"; }
    }

    private async Task RunCanAuto()
    {
        if (_can is null || _can.Current.Kind != CanStepKind.Auto) return;
        if (!_m!.Snapshot.Connected || _m.Snapshot.SafeState) { _status = "主控板未連線或在安全狀態，不能跑自動步驟"; return; }
        await _can.RunAutoAsync();
    }

    private async Task CanNext()
    {
        if (_can is null) return;
        var e = _can.AdvanceProblems();
        if (e.Count > 0) { _status = "還不能下一步：" + e[0]; return; }
        if (_can.Current.Id == "finish")
        {
            if (!await Confirm("完成換鋼瓶", $"寫入更換紀錄、{_can.Port.Title} 用量歸零（新瓶 {_can.St.NewSerial}）。\nPM 維持維修中，跑過測試配方確認後到 PM 分頁解除。")) return;
            _can.Advance();
            _alarmLog?.Add(OpSource, "Info", $"換鋼瓶完成：{_can.Port.Title} 新瓶 {_can.St.NewSerial}", evt: "OPERATOR");
            _status = "換鋼瓶完成";
            _canDirty = true;
            return;
        }
        _can.Advance();
        if (_can.Current.Kind == CanStepKind.Auto) await RunCanAuto();
    }

    private void CanReview()
    {
        if (_can is null || _users is null) return;
        string name = (C<TextBox>("TxtCanRvName").Text ?? "").Trim();
        string pw = C<TextBox>("TxtCanRvPw").Text ?? "";
        C<TextBox>("TxtCanRvPw").Text = "";
        if (name.Length == 0) { _status = "請輸入覆核者帳號"; return; }
        var role = _users.Login(name, pw);
        if (role is null) { _status = "覆核失敗：帳號或密碼不對（或已鎖定）"; return; }
        if (role < UserRole.Engineer) { _status = "覆核失敗：覆核者要工程師以上"; return; }
        if (_can.Review(name) is { } err) { _status = "覆核失敗：" + err; return; }
        _status = $"覆核完成（{name}）";
        C<TextBox>("TxtCanRvName").Text = "";
    }

    // ------------------------------------------------------------ 單口設定

    private void OpenCanSet(int no)
    {
        if (_cans is null) return;
        if (!Can(Permission.Maintenance)) { _status = "鋼瓶設定需要工程師以上、OFFLINE"; return; }
        if (CanActive && _can!.Port.No == no) { _status = "這口正在換鋼瓶，不能改設定"; return; }
        var p = _cans.Port(no);
        _canSetPort = no;
        C<TextBlock>("TxtCanSetTitle").Text = $"口 {no} 設定";
        C<TextBox>("TxtCsChem").Text = p.Chemical;
        C<TextBox>("TxtCsUse").Text = p.Use;
        C<ComboBox>("CmbCsValve").SelectedIndex = Math.Clamp(p.AldValve, 1, 7) - 1;
        C<ComboBox>("CmbCsHeater").SelectedIndex = Math.Clamp(p.Heater, 0, 16);
        C<ComboBox>("CmbCsMfc").SelectedIndex = Math.Clamp(p.CarrierMfc, 0, 8);
        C<NumericUpDown>("NumCsWarn").Value = (decimal)p.WarnOpens;
        C<CheckBox>("ChkCsBypass").IsChecked = p.HasBypass;
        C<CheckBox>("ChkCsPyro").IsChecked = p.Pyrophoric;
        C<CheckBox>("ChkCsForce").IsChecked = p.ForceReview;
        C<CheckBox>("ChkCsInst").IsChecked = p.Installed;
        C<TextBox>("TxtCsSerial").Text = p.Serial;
        C<TextBlock>("TxtCsErr").Text = p.Installed ? "已安裝的口：取消「已安裝」= 標記為已拆除（不走精靈，會留紀錄）。" : "";
        C<Border>("PnlCanSet").IsVisible = true;
    }

    private async Task SaveCanPort()
    {
        if (_cans is null) return;
        var old = _cans.Port(_canSetPort);
        bool inst = C<CheckBox>("ChkCsInst").IsChecked == true;
        var p = old with
        {
            Chemical = (C<TextBox>("TxtCsChem").Text ?? "").Trim(),
            Use = (C<TextBox>("TxtCsUse").Text ?? "").Trim(),
            AldValve = C<ComboBox>("CmbCsValve").SelectedIndex + 1,
            Heater = Math.Max(0, C<ComboBox>("CmbCsHeater").SelectedIndex),
            CarrierMfc = Math.Max(0, C<ComboBox>("CmbCsMfc").SelectedIndex),
            WarnOpens = (double)(C<NumericUpDown>("NumCsWarn").Value ?? 0),
            HasBypass = C<CheckBox>("ChkCsBypass").IsChecked == true,
            Pyrophoric = C<CheckBox>("ChkCsPyro").IsChecked == true,
            ForceReview = C<CheckBox>("ChkCsForce").IsChecked == true,
            Installed = inst,
            Serial = (C<TextBox>("TxtCsSerial").Text ?? "").Trim(),
        };
        if (inst && !old.Installed) p = p with { InstalledUtc = DateTime.UtcNow, OpensBaseline = ValveOpens(p.AldValve) };
        if (!inst) p = p with { Serial = "" };
        var e = inst ? p.Problems().ToList() : new List<string>();
        if (e.Count > 0) { C<TextBlock>("TxtCsErr").Text = string.Join("；", e); return; }
        var diff = Diff(old, p);
        if (diff.Length == 0) { C<Border>("PnlCanSet").IsVisible = false; return; }
        C<Border>("PnlCanSet").IsVisible = false;
        if (!await Confirm($"存檔：口 {p.No} 設定", diff)) { C<Border>("PnlCanSet").IsVisible = true; return; }
        try
        {
            _cans.SetPort(p);
            if (old.Installed != inst)
                _cans.AddRecord(new CanisterChangeRecord
                {
                    StartUtc = DateTime.UtcNow, EndUtc = DateTime.UtcNow, Port = p.No, Chemical = p.Chemical,
                    OldSerial = old.Serial, NewSerial = p.Serial, Operator = _user ?? "",
                    Result = inst ? "建檔（現有鋼瓶，未走精靈）" : "標記拆除（未走精靈）",
                });
            _alarmLog?.Add(OpSource, "Info", $"鋼瓶口 {p.No} 設定變更：{diff.Replace('\n', '；')}", evt: "OPERATOR");
            _status = $"口 {p.No} 設定已存";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { _status = $"存檔失敗：{ex.Message}"; }
    }

    private static string Diff(CanisterPort a, CanisterPort b)
    {
        var l = new List<string>();
        void D(string n, object? x, object? y) { if (!Equals(x, y)) l.Add($"{n}：{x} → {y}"); }
        D("名稱", a.Chemical, b.Chemical); D("用途", a.Use, b.Use); D("ALD 閥", $"AV{a.AldValve}", $"AV{b.AldValve}");
        D("加熱組", a.Heater, b.Heater); D("載氣 MFC", a.CarrierMfc, b.CarrierMfc); D("提醒", a.WarnOpens, b.WarnOpens);
        D("兩口鋼瓶", a.HasBypass, b.HasBypass); D("自燃性", a.Pyrophoric, b.Pyrophoric); D("強制覆核", a.ForceReview, b.ForceReview);
        D("已安裝", a.Installed, b.Installed); D("序號", a.Serial, b.Serial);
        return string.Join("\n", l);
    }

    private static string Dash(string s) => s.Length == 0 ? "—" : s;

    // ------------------------------------------------------------ 畫面

    private void RenderCanister()
    {
        if (_cans is null || _m is null) return;
        bool wiz = CanActive;
        C<DockPanel>("PnlCanList").IsVisible = !wiz;
        C<Grid>("PnlCanWiz").IsVisible = wiz;
        if (wiz) RenderCanWizard();
        else if (_canDirty || DateTime.Now - _canCardsAt > TimeSpan.FromSeconds(3)) RenderCanCards();
    }

    private void RenderCanCards()
    {
        _canDirty = false;
        _canCardsAt = DateTime.Now;
        var grid = C<UniformGrid>("GrdCan");
        grid.Children.Clear();
        var startErr = CanStartProblems();
        bool canSet = Can(Permission.Maintenance);
        foreach (var p in _cans!.Ports) grid.Children.Add(CanCard(p, startErr, canSet));

        C<TextBlock>("TxtCanHistHead").Text =
            $"{Pad("完成時間", 16)}  {Pad("口", 2)}  {Pad("前驅物", 10)}  {Pad("舊瓶 → 新瓶", 28)}  {Pad("執行 / 覆核", 20)}  {Pad("驗漏", 26)}  結果";
        var h = _cans.History;
        C<ListBox>("LstCanHist").ItemsSource = h.Select(r =>
            $"{(r.EndUtc ?? r.StartUtc).ToLocalTime():yyyy-MM-dd HH:mm}  {r.Port,-2}  {Pad(r.Chemical, 10)}  {Pad($"{Dash(r.OldSerial)} → {Dash(r.NewSerial)}", 28)}  " +
            $"{Pad($"{Dash(r.Operator)} / {Dash(r.Reviewer)}", 20)}  {Pad(Dash(r.Leak.Split('（')[0]), 26)}  {r.Result}").ToList();
        if (h.Count == 0) C<TextBlock>("TxtCanMarks").Text = "還沒有更換紀錄。";
    }

    private static string Pad(string s, int w)
    {
        int len = s.Sum(c => c > 0x2E80 ? 2 : 1);
        return len >= w ? s : s + new string(' ', w - len);
    }

    private void ShowCanMarks()
    {
        int i = C<ListBox>("LstCanHist").SelectedIndex;
        var h = _cans?.History;
        if (h is null || i < 0 || i >= h.Count) return;
        var r = h[i];
        var sb = new StringBuilder($"口 {r.Port} {r.Chemical}  開始 {r.StartUtc.ToLocalTime():MM-dd HH:mm}  批號 {Dash(r.Lot)}  重量 {r.WeightG:0.#} g  驗漏 {Dash(r.Leak)}\n");
        sb.Append(string.Join("\n", r.Marks.Select(m => "  ✓ " + m)));
        C<TextBlock>("TxtCanMarks").Text = sb.ToString();
    }

    private Control CanCard(CanisterPort p, List<string> startErr, bool canSet)
    {
        var head = new DockPanel { Margin = new(10, 6) };
        var chip = new Border
        {
            Background = p.Installed ? CanGreen : CanGray, CornerRadius = new(9), Padding = new(8, 1),
            Child = new TextBlock { Text = p.Installed ? "使用中" : "未安裝", Foreground = p.Installed ? Brushes.White : Brushes.Black, FontSize = 12 },
        };
        DockPanel.SetDock(chip, Dock.Right);
        head.Children.Add(chip);
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock { Text = p.Title, FontWeight = FontWeight.Bold, FontSize = 14 });
        if (p.Pyrophoric)
            title.Children.Add(new Border { Background = CanRed, CornerRadius = new(3), Padding = new(6, 0), Child = new TextBlock { Text = "⚠ 自燃性", Foreground = Brushes.White, FontSize = 12 } });
        head.Children.Add(title);

        var body = new StackPanel { Margin = new(10, 4), Spacing = 2 };
        double used = Math.Max(0, ValveOpens(p.AldValve) - p.OpensBaseline);
        if (p.Installed)
        {
            string heater = p.Heater > 0 ? _m!.Config.Heaters.Channels[p.Heater - 1].Name : "無";
            body.Children.Add(Row("用途", Dash(p.Use)));
            body.Children.Add(Row("ALD 閥", $"AV{p.AldValve}　加熱組 {heater}"));
            body.Children.Add(Row("鋼瓶序號", Dash(p.Serial)));
            body.Children.Add(Row("上次更換", p.InstalledUtc?.ToLocalTime().ToString("yyyy-MM-dd") ?? "—"));
            bool warn = p.WarnOpens > 0 && used >= p.WarnOpens;
            var u = Row("用量", $"{used:#,0} 次" + (p.WarnOpens > 0 ? $" / 約 {used / p.WarnOpens * 100:0}%" + (warn ? "  ⚠ 快用完" : "") : ""));
            if (warn) ((TextBlock)u.Children[1]).Foreground = CanRed;
            body.Children.Add(u);
            if (p.WarnOpens > 0)
                body.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Min(100, used / p.WarnOpens * 100), Height = 5, MinHeight = 5, Margin = new(70, 2, 20, 0), Foreground = warn ? CanRed : CanBlue });
        }
        else
        {
            body.Children.Add(new TextBlock { Text = "這個口目前沒裝鋼瓶", Foreground = Brushes.Gray });
            body.Children.Add(new TextBlock
            {
                Text = p.Chemical.Length > 0 ? $"預定：{p.Chemical}（AV{p.AldValve}）" : "（設定好名稱、閥、加熱組才能用）", Foreground = Brushes.Gray,
            });
        }

        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new(10, 6) };
        var go = new Button { Content = p.Installed ? "換鋼瓶…" : "安裝新鋼瓶…" };
        if (p.Installed) { go.Background = CanOrange; go.Foreground = Brushes.White; go.FontWeight = FontWeight.Bold; }
        var probs = startErr.Concat(p.Problems()).ToList();
        go.IsEnabled = probs.Count == 0;
        ToolTip.SetTip(go, probs.Count == 0 ? null : string.Join("\n", probs));
        go.Click += async (_, _) => await StartCan(p.No);
        var set = new Button { Content = "設定…", IsEnabled = canSet };
        set.Click += (_, _) => OpenCanSet(p.No);
        foot.Children.Add(go);
        foot.Children.Add(set);

        var dp = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        dp.Children.Add(head);
        dp.Children.Add(foot);
        dp.Children.Add(body);
        return new Border
        {
            Background = p.Installed ? Brushes.White : new SolidColorBrush(Color.Parse("#F4F6F8")),
            BorderBrush = CanLine, BorderThickness = new(1), CornerRadius = new(4), Margin = new(4), Child = dp,
        };

        static StackPanel Row(string k, string v)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = k, Width = 70, Foreground = Brushes.Gray });
            sp.Children.Add(new TextBlock { Text = v });
            return sp;
        }
    }

    private void RenderCanWizard()
    {
        var j = _can!;
        var cur = j.Current;
        int idx = j.St.Index;
        C<TextBlock>("TxtCanStepsHead").Text = $"步驟（{j.Steps.Count} 步，不能跳步）";
        C<TextBlock>("TxtCanHead").Text = $"{(j.St.Install ? "安裝新鋼瓶" : "換鋼瓶")}：{j.Port.Title}{(j.Port.Pyrophoric ? "  ⚠ 自燃性" : "")}" +
            $"   執行 {j.St.Operator}{(j.St.Reviews.Count > 0 ? "  覆核 " + string.Join(", ", j.St.Reviews.Values.Distinct()) : "")}   開始 {j.St.StartUtc.ToLocalTime():MM-dd HH:mm}";
        C<TextBlock>("TxtCanNo").Text = $"第 {idx + 1} / {j.Steps.Count} 步";
        C<TextBlock>("TxtCanStep").Text = $"{idx + 1}  {(cur.Phase.Length > 0 ? cur.Phase + "：" : "")}{cur.Title}（{(cur.Kind == CanStepKind.Auto ? "自動" : "人工")}）";
        bool auto = cur.Kind == CanStepKind.Auto;
        bool running = j.State == SequencerState.Running;
        bool eng = Access.Can(_role, Permission.Maintenance);

        // 左邊步驟清單：✓ 完成 ▶ 目前 ○ 自動 □ 人工
        string key = $"{idx}|{j.State}";
        if (key != _canStepShown)
        {
            _canStepShown = key;
            C<ListBox>("LstCanSteps").ItemsSource = j.Steps.Select((s, i) =>
                $"{(i < idx ? "✓" : i == idx ? "▶" : s.Kind == CanStepKind.Auto ? "○" : "□")} {Pad(s.Phase, 8)} {s.Title}  [{(s.Kind == CanStepKind.Auto ? "自動" : "人工")}]").ToList();
            C<ListBox>("LstCanSteps").SelectedIndex = idx;
            BuildCanChecks(j);
            if (cur.Input)
            {
                C<TextBox>("TxtCanSerial").Text = j.St.NewSerial;
                C<TextBox>("TxtCanLot").Text = j.St.NewLot;
                C<NumericUpDown>("NumCanWeight").Value = (decimal)j.St.NewWeightG;
            }
        }

        var hint = cur.Hint;
        if (cur.Id is "remove" && j.Port.HasBypass) hint += $"{(hint.Length > 0 ? " " : "")}管路目前 {P(_m!.Snapshot.ChamberPressureTorr)} Torr（N2 微正壓時拆，N2 會往外流是正常的）。";
        C<Border>("BdCanHint").IsVisible = hint.Length > 0;
        C<TextBlock>("TxtCanHint").Text = hint;

        C<StackPanel>("PnlCanAuto").IsVisible = auto;
        C<StackPanel>("PnlCanChecks").IsVisible = !auto;
        C<StackPanel>("PnlCanInput").IsVisible = !auto && cur.Input;
        C<StackPanel>("PnlCanInput").IsEnabled = eng;
        C<StackPanel>("PnlCanChecks").IsEnabled = eng;
        bool rv = !auto && j.NeedsReview;
        C<Border>("BdCanReview").IsVisible = rv;
        if (rv)
        {
            C<TextBlock>("TxtCanReview").Text = j.Reviewer is { } r ? $"✓ 第二人覆核：{r}" : "第二人覆核（自燃性前驅物必填）：由另一位工程師輸入帳號密碼確認，不能跟執行者同一人";
            C<StackPanel>("PnlCanReviewIn").IsVisible = j.Reviewer is null;
        }
        if (auto)
        {
            C<TextBlock>("TxtCanDetail").Text = j.State switch
            {
                SequencerState.Idle => j.Detail.Length > 0 ? j.Detail : "按「開始這一步」",
                _ => j.Detail,
            };
            C<ProgressBar>("PbCan").Value = j.Percent;
            C<TextBlock>("TxtCanErr").Text = j.State == SequencerState.Failed ? "失敗：" + j.Error : "";
            var run = C<Button>("BtnCanRun");
            run.IsVisible = !running && j.State != SequencerState.Done;
            run.Content = j.State == SequencerState.Failed ? "重試這一步" : "開始這一步";
            run.IsEnabled = eng;
            C<Button>("BtnCanBack").IsVisible = cur.Id == "leak" && j.State == SequencerState.Failed;
        }
        else UpdateCanMarks(j);

        C<Button>("BtnCanPause").IsEnabled = running;
        C<Button>("BtnCanAbort").IsEnabled = eng && !running;
        var probs = j.AdvanceProblems();
        var next = C<Button>("BtnCanNext");
        next.IsEnabled = eng && probs.Count == 0;
        next.Content = cur.Id == "finish" ? "完成 ✓" : "下一步 ▶";
        C<TextBlock>("TxtCanWhy").Text = !eng ? "需要工程師以上、OFFLINE 才能操作" : probs.Count == 0 ? "" : probs[0] + (probs.Count > 1 ? $"（另 {probs.Count - 1} 項）" : "");

        if (j.St.Log.Count != _canLogShown)
        {
            _canLogShown = j.St.Log.Count;
            C<ListBox>("LstCanLog").ItemsSource = j.St.Log.AsEnumerable().Reverse().ToList();
        }
    }

    private void BuildCanChecks(CanisterChangeJob j)
    {
        var pnl = C<StackPanel>("PnlCanChecks");
        pnl.Children.Clear();
        var cur = j.Current;
        for (int i = 0; i < cur.Checks.Length; i++)
        {
            int item = i;
            var cb = new CheckBox { Content = cur.Checks[i], FontSize = 15, IsChecked = j.IsChecked(i) };
            cb.IsCheckedChanged += (_, _) =>
            {
                bool on = cb.IsChecked == true;
                if (on != j.IsChecked(item)) j.Check(item, on, _user ?? "");
            };
            var who = new TextBlock { Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, Tag = item };
            var row = new DockPanel();
            DockPanel.SetDock(who, Dock.Right);
            row.Children.Add(who);
            row.Children.Add(cb);
            pnl.Children.Add(new Border { BorderBrush = CanLine, BorderThickness = new(1), CornerRadius = new(3), Padding = new(10, 8), Background = Brushes.White, Child = row });
        }
    }

    private void UpdateCanMarks(CanisterChangeJob j)
    {
        foreach (var b in C<StackPanel>("PnlCanChecks").Children.OfType<Border>())
            if (b.Child is DockPanel dp && dp.Children[0] is TextBlock who && who.Tag is int i)
                who.Text = j.Mark(i) is { } m ? $"{m.By}  {m.Utc.ToLocalTime():HH:mm:ss}" : "";
    }
}
