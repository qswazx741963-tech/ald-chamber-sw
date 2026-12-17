using Ald.Core;
using Avalonia.Controls;

namespace Ald.Hmi;

/// <summary>
/// 一鍵升溫 / 一鍵降溫（規格書 4.4）：PM 加熱表上方兩個按鈕，跳視窗選溫度組合（預設 = 常駐設定）、看兩批順序與開始前檢查，
/// 按「開始」後在背景執行（可以切頁），PM 狀態列與加熱表上方顯示進度。
/// 升溫完成後這組溫度成為新的常駐設定；降溫完成後常駐設定改為全關。套用：操作員；存 / 刪組合：工程師；都只能 OFFLINE。
/// </summary>
public partial class MainWindow
{
    private HeaterProfileStore? _profiles;
    private HeatStageJob? _heatJob;
    private bool _hpUp;
    private DateTime _heatJobStart;
    private string _heatJobMsg = "";
    private const string PresetItem = "常駐設定（目前）";

    private void WireHeatProfile()
    {
        if (_m is null) return;
        _profiles = new HeaterProfileStore(_m.Config.Heaters.ProfilesPath);
        if (_profiles.Note.Length > 0) _alarmLog?.Add("加熱", "Warning", _profiles.Note, evt: "EVENT");

        C<Button>("BtnHeatUp").Click += (_, _) => OpenHeatProfile(up: true);
        C<Button>("BtnHeatDown").Click += (_, _) => OpenHeatProfile(up: false);
        C<Button>("BtnHeatStop").Click += async (_, _) =>
        {
            if (_heatJob?.State != SequencerState.Running) return;
            if (!await Confirm(_heatJob.Up ? "停止一鍵升溫" : "停止一鍵降溫", "已設定的溫度維持在當下，不會自動關。")) return;
            _alarmLog?.Add(OpSource, "Info", "停止一鍵升 / 降溫", evt: "OPERATOR");
            _heatJob.Abort();
        };
        C<Button>("BtnHpCancel").Click += (_, _) => C<Border>("PnlHeatProfile").IsVisible = false;
        C<ComboBox>("CmbHeatProfile").SelectionChanged += (_, _) => RenderHeatPlan();
        C<Button>("BtnHpSave").Click += async (_, _) =>
        {
            var name = (C<TextBox>("TxtHpName").Text ?? "").Trim();
            if (!Can(Permission.EditHeaterProfile)) return;
            var sp = Enumerable.Range(0, 16).Select(i => _m.HeaterSetpoint(i)).ToArray();
            if (!await Confirm($"存成溫度組合「{name}」", "把目前 16 組加熱設定存成這個名稱（同名會覆蓋）：\n" + PlanText(sp))) return;
            try
            {
                _profiles.Save(new HeaterProfile(name, sp));
                _alarmLog?.Add(OpSource, "Info", $"存溫度組合 {name}", evt: "OPERATOR");
                FillProfiles(name);
            }
            catch (Exception e) when (e is ArgumentException or IOException) { C<TextBlock>("TxtHpErr").Text = e.Message; }
        };
        C<Button>("BtnHpDelete").Click += async (_, _) =>
        {
            if (C<ComboBox>("CmbHeatProfile").SelectedItem is not string name || name == PresetItem) return;
            if (!await Confirm($"刪除溫度組合「{name}」", "只刪除組合，不影響目前的加熱。")) return;
            try { _profiles.Delete(name); _alarmLog?.Add(OpSource, "Info", $"刪除溫度組合 {name}", evt: "OPERATOR"); FillProfiles(null); }
            catch (Exception e) when (e is ArgumentException or IOException) { C<TextBlock>("TxtHpErr").Text = e.Message; }
        };
        C<Button>("BtnHpOk").Click += (_, _) =>
        {
            var errs = HpProblems();
            if (errs.Count > 0) { C<TextBlock>("TxtHpErr").Text = "不能開始：\n" + string.Join("\n", errs); return; }
            C<Border>("PnlHeatProfile").IsVisible = false;
            if (_hpUp) StartHeatUp(HpTarget(), (C<ComboBox>("CmbHeatProfile").SelectedItem as string) ?? PresetItem);
            else StartCoolDown();
        };
    }

    private void FillProfiles(string? select)
    {
        var cmb = C<ComboBox>("CmbHeatProfile");
        var items = new List<string> { PresetItem };
        items.AddRange(_profiles!.List.Select(p => p.Name));
        cmb.ItemsSource = items;
        cmb.SelectedItem = select is not null && items.Contains(select) ? select : PresetItem;
    }

    private void OpenHeatProfile(bool up)
    {
        if (_m is null) return;
        _hpUp = up;
        C<TextBlock>("TxtHpTitle").Text = up ? "一鍵升溫" : "一鍵降溫";
        C<StackPanel>("PnlHpPick").IsVisible = up;
        C<StackPanel>("PnlHpSave").IsVisible = up && Can(Permission.EditHeaterProfile);
        C<Button>("BtnHpOk").Content = up ? "開始升溫" : "開始降溫";
        C<TextBlock>("TxtHpErr").Text = "";
        C<TextBox>("TxtHpName").Text = "";
        if (up) FillProfiles(C<ComboBox>("CmbHeatProfile").SelectedItem as string);
        RenderHeatPlan();
        C<Border>("PnlHeatProfile").IsVisible = true;
    }

    /// <summary>選的溫度組合；常駐設定沒存過就用目前加熱板設定。</summary>
    private double?[] HpTarget()
    {
        var sel = C<ComboBox>("CmbHeatProfile").SelectedItem as string;
        if (sel is not null && sel != PresetItem && _profiles!.List.FirstOrDefault(p => p.Name == sel) is { } p) return p.SpDegC.ToArray();
        return Enumerable.Range(0, 16).Select(i => _heaters is { Defined: true } h ? (h[i].Enable ? h[i].SpDegC : (double?)null) : _m!.HeaterSetpoint(i)).ToArray();
    }

    private string PlanText(double?[] sp)
    {
        var ch = _m!.Config.Heaters.Channels;
        string List(Func<HeaterChannelConfig, bool> f) => string.Join("、",
            Enumerable.Range(0, 16).Where(i => f(ch[i]) && sp[i] is > 0).Select(i => $"{ch[i].Name} {sp[i]:0}")) is { Length: > 0 } t ? t : "（無）";
        return _hpUp
            ? $"第 1 批（腔體 / 閥組 / 管路）：{List(c => !HeatStageJob.IsSource(c))}\n第 2 批（鋼瓶，第 1 批全部到溫才開始）：{List(HeatStageJob.IsSource)}"
            : $"先關鋼瓶：{List(HeatStageJob.IsSource)}\n鋼瓶降到原設定以下 {_m.Config.Heaters.CoolDownMarginC:0} °C 再關：{List(c => !HeatStageJob.IsSource(c))}";
    }

    private List<string> HpProblems()
    {
        var e = new List<string>();
        if (!Access.Can(_role, Permission.HeaterProfile)) e.Add("需要操作員以上登入");
        if (_mode != ControlMode.Offline) e.Add("只能在 OFFLINE 使用");
        if (_heatJob?.State == SequencerState.Running) e.Add("一鍵升 / 降溫已在執行");
        if (_hpUp) e.AddRange(HeatStageJob.HeatUpProblems(HpTarget(), _m!.Snapshot, _m.Config.Heaters, Busy));
        else
        {
            if (Busy) e.Add("有流程正在執行");
            if (Enumerable.Range(0, 16).All(i => _m!.HeaterSetpoint(i) is null)) e.Add("目前沒有加熱在開");
        }
        return e.Distinct().ToList();
    }

    private void RenderHeatPlan()
    {
        if (_m is null) return;
        var sp = _hpUp ? HpTarget() : Enumerable.Range(0, 16).Select(i => _m.HeaterSetpoint(i)).ToArray();
        C<TextBlock>("TxtHpPlan").Text = PlanText(sp) + (_hpUp
            ? $"\n單組超過 {_m.Config.Heaters.HeatUpTimeoutMin:0} 分鐘沒到溫發警告；管路沒到溫時鋼瓶不升溫。完成後這組成為常駐設定。"
            : "\n要馬上全關（緊急）請用「全部關閉」。完成後常駐設定改為全關。");
        var errs = HpProblems();
        C<TextBlock>("TxtHpErr").Text = errs.Count > 0 ? "開始前檢查：\n" + string.Join("\n", errs) : "";
        C<Button>("BtnHpOk").IsEnabled = errs.Count == 0;
        C<Button>("BtnHpDelete").IsVisible = Can(Permission.EditHeaterProfile) && C<ComboBox>("CmbHeatProfile").SelectedItem is string s && s != PresetItem;
    }

    private async void StartHeatUp(double?[] target, string name)
    {
        double ramp = (double)(C<NumericUpDown>("NumHeatRampAll").Value ?? 0);
        _heatJob = NewHeatJob();
        _alarmLog?.Add(OpSource, "Info", $"一鍵升溫：{name}", evt: "OPERATOR");
        var st = await _heatJob.HeatUpAsync(target, ramp);
        if (st == SequencerState.Done)
            for (int i = 0; i < 16; i++) _heaters?.Set(i, target[i] is > 0, target[i] ?? 0, ramp, $"{_user} 一鍵升溫 {name}");
    }

    private async void StartCoolDown()
    {
        _heatJob = NewHeatJob();
        _alarmLog?.Add(OpSource, "Info", "一鍵降溫", evt: "OPERATOR");
        var st = await _heatJob.CoolDownAsync(_m!.HeaterSetpoint);
        if (st == SequencerState.Done) _heaters?.TakeCurrent(_ => null, $"{_user} 一鍵降溫");
    }

    private HeatStageJob NewHeatJob()
    {
        var job = new HeatStageJob(_m!, _m!.Config.Heaters);
        _heatJobStart = DateTime.Now;
        _heatJobMsg = "";
        job.Progress += p =>
        {
            string what = job.Up ? "一鍵升溫" : "一鍵降溫";
            _status = $"{what}：{p.Step} {p.Message}".Trim();
            if (p.Message.Length > 0) _heatJobMsg = p.Message;
            _alarmLog?.Add("加熱", p.State == SequencerState.Failed || p.Message.StartsWith("逾時") ? "Warning" : "Info", _status, evt: "STEP");
        };
        return job;
    }

    /// <summary>加熱表上方 / PM 狀態列的進度文字。</summary>
    private string HeatJobText()
    {
        if (_heatJob is null) return "";
        string what = _heatJob.Up ? "一鍵升溫" : "一鍵降溫";
        return _heatJob.State switch
        {
            SequencerState.Running => $"{what}：{_heatJob.Step}（{_heatJob.AtTemp}/{_heatJob.Total}，已 {(DateTime.Now - _heatJobStart).TotalMinutes:0} 分鐘）",
            SequencerState.Done => $"{what}完成",
            SequencerState.Failed => $"{what}停止：{_heatJobMsg}",
            SequencerState.Aborted => $"{what}已停止（溫度維持在當下）",
            _ => "",
        };
    }

    private void RenderHeatProfile()
    {
        bool running = _heatJob?.State == SequencerState.Running;
        bool can = Access.Can(_role, Permission.HeaterProfile) && _mode == ControlMode.Offline && !Busy && !running && _m?.Snapshot.Connected == true;
        C<Button>("BtnHeatUp").IsEnabled = can;
        C<Button>("BtnHeatDown").IsEnabled = can;
        C<Button>("BtnHeatStop").IsEnabled = running;
        C<TextBlock>("TxtHeatJob").Text = HeatJobText();
        if (C<Border>("PnlHeatProfile").IsVisible && DateTime.Now.Millisecond < 200) RenderHeatPlan();   // 約每秒更新一次檢查
    }
}
