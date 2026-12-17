using Ald.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// PM 分頁的加熱條列表（規格書 4.4，2026-12-15 使用者要求條列式）：一組一列 名稱 / 狀態 / PV / SP / 偏差 / 輸出 % / 上限 / 新設定。
/// 偏差超過 ±3 °C 整列變黃，輸出 % 超過 90 變紅。常駐設定：套用 / 關閉成功就寫進 HeaterPreset（斷電後比對、人員按恢復）。
/// 權限與鎖定同手動操作（工程師、OFFLINE、連線、沒有流程）；一鍵升溫 / 降溫在 MainWindow.HeatProfile.cs。
/// </summary>
public partial class MainWindow
{
    private sealed class HeatRow
    {
        public required Grid Row;
        public required TextBlock Name, State, Pv, Sp, Dev, Out, Limit;
        public required Border Chip, OutBar, OutCell;
        public required NumericUpDown New;
        public required Button Apply, Off;
        public bool Touched;   // 人員改過新設定（還沒套用）就不要被刷新蓋掉
    }
    private readonly HeatRow[] _heatRows = new HeatRow[16];
    private bool _heatSpLoaded;
    // 2026-12-17 PM 頁改成左管路圖、右精簡加熱表：偏差、上限兩欄收起（偏差看實際值顏色，上限在新設定的提示）
    private const string HeatCols = "108,58,60,44,0,56,0,60,Auto,Auto";

    private static readonly IBrush HeatOffBg = new SolidColorBrush(Color.Parse("#E3E8EE"));
    private static readonly IBrush HeatRampBg = new SolidColorBrush(Color.Parse("#F0A030"));
    private static readonly IBrush HeatOkBg = new SolidColorBrush(Color.Parse("#2E9E4F"));
    private static readonly IBrush HeatErrBg = new SolidColorBrush(Color.Parse("#D23C3C"));
    private static readonly IBrush RowWarn = new SolidColorBrush(Color.Parse("#FFF3CD"));
    private static readonly IBrush OutHot = new SolidColorBrush(Color.Parse("#FDE2E2"));
    private static readonly IBrush RowLine = new SolidColorBrush(Color.Parse("#E3E8EE"));

    private static TextBlock Cell(string text = "", bool bold = false, double size = 13, TextAlignment align = TextAlignment.Right) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeight.Bold : FontWeight.Normal, TextAlignment = align,
        VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static void Put(Grid g, Control c, int col) { Grid.SetColumn(c, col); g.Children.Add(c); }

    private void WireHeaterPage()
    {
        var head = C<Grid>("GrdHeatHead");
        head.ColumnDefinitions = new ColumnDefinitions(HeatCols);
        string[] titles = { "# 名稱", "狀態", "實際 °C", "設定", "偏差", "輸出 %", "上限", "新設定", "", "" };
        for (int c = 0; c < titles.Length; c++)
            Put(head, new TextBlock { Text = titles[c], FontWeight = FontWeight.Bold, FontSize = 12, Margin = new(4, 4), TextAlignment = c is 0 or 1 ? TextAlignment.Left : TextAlignment.Right, IsVisible = c is not (4 or 6) }, c);

        var rows = C<StackPanel>("PnlHeatRows");
        var names = HeaterNames;
        for (int i = 0; i < 16; i++)
        {
            int ch = i;
            double limit = _m?.Config.Heaters.Channels[i].LimitDegC ?? 650;
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions(HeatCols), MinHeight = 30, Background = Brushes.White };
            var name = Cell($"{i + 1,2} {names[i]}", align: TextAlignment.Left);
            var state = new TextBlock { Text = "關", FontSize = 11, Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center };
            var chip = new Border { Child = state, Background = HeatOffBg, CornerRadius = new(3), Padding = new(4, 1), Margin = new(2, 4), VerticalAlignment = VerticalAlignment.Center };
            var pv = Cell("---", bold: true, size: 14);
            var sp = Cell();
            var dev = Cell();
            var outTxt = Cell(size: 12);
            var bar = new Border { Background = HeatRampBg, Height = 4, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(4, 0, 4, 3) };
            var outCell = new Border { Child = new Panel { Children = { outTxt, bar } } };
            var lim = Cell($"{limit:0}", size: 12);
            lim.Foreground = new SolidColorBrush(Color.Parse("#5A6B7D"));
            var nu = new NumericUpDown { Minimum = 0, Maximum = (decimal)Math.Max(0, limit), Increment = 5, FormatString = "0", ShowButtonSpinner = false, Value = 0, MinHeight = 26, Margin = new(2, 2), FontSize = 13 };
            ToolTip.SetTip(nu, $"0–{limit:0} °C");
            var apply = new Button { Content = "套用", Padding = new(8, 2), Margin = new(2, 2), FontSize = 12 };
            var off = new Button { Content = "關", Padding = new(8, 2), Margin = new(2, 2), FontSize = 12 };
            var row = new HeatRow { Row = g, Name = name, State = state, Chip = chip, Pv = pv, Sp = sp, Dev = dev, Out = outTxt, OutBar = bar, OutCell = outCell, Limit = lim, New = nu, Apply = apply, Off = off };
            nu.ValueChanged += (_, _) => row.Touched = true;
            apply.Click += (_, _) =>
            {
                if (_m is null) return;
                double v = (double)(nu.Value ?? 0), ramp = (double)(C<NumericUpDown>("NumHeatRampAll").Value ?? 0);
                if (v <= 0) { _status = $"加熱 #{ch + 1}：設定要大於 0 °C（要關請按「關」）"; return; }
                var cur = _m.HeaterSetpoint(ch);
                Cmd($"加熱 #{ch + 1} {names[ch]} 設定", () =>
                {
                    _m.SetHeater(ch, v, true, ramp);
                    _heaters?.Set(ch, true, v, ramp, $"{_user} PM 加熱表設定 #{ch + 1}");
                    row.Touched = false;
                }, detail: $"#{ch + 1} {names[ch]}：{(cur is { } c0 ? $"{c0:0} °C" : "關")} → {v:0} °C{(ramp > 0 ? $"（{ramp:0.#} °C/min）" : "")}\n" +
                           "套用後成為常駐設定（斷電重開後要人員按「恢復」才會再加熱）。");
            };
            off.Click += (_, _) =>
            {
                if (_m is null) return;
                Cmd($"加熱 #{ch + 1} {names[ch]} 關閉", () =>
                {
                    _m.SetHeater(ch, 0, false);
                    _heaters?.Set(ch, false, 0, 0, $"{_user} PM 加熱表關閉 #{ch + 1}");
                    row.Touched = false;
                }, detail: $"#{ch + 1} {names[ch]}：{_m.HeaterSetpoint(ch):0} °C → 關。" +
                   (HeatStageJob.IsLine(_m.Config.Heaters.Channels[ch]) ? "\n注意：管路 / 閥組比鋼瓶冷時，前驅物可能凝結。" : ""));
            };
            Put(g, name, 0); Put(g, chip, 1); Put(g, pv, 2); Put(g, sp, 3); Put(g, dev, 4); Put(g, outCell, 5); Put(g, lim, 6);
            dev.IsVisible = lim.IsVisible = false;
            Put(g, nu, 7); Put(g, apply, 8); Put(g, off, 9);
            rows.Children.Add(new Border { Child = g, BorderBrush = RowLine, BorderThickness = new(0, 0, 0, 1) });
            _heatRows[i] = row;
        }
        C<Button>("BtnHeatAllOff2").Click += (_, _) =>
        {
            if (_m is null) return;
            Cmd("加熱全部關閉", () =>
            {
                for (int i = 0; i < 16; i++) _m.SetHeater(i, 0, false);
                _heaters?.TakeCurrent(_ => null, $"{_user} 加熱全部關閉");
                foreach (var r in _heatRows) r.Touched = false;
            }, danger: true, detail: "16 組加熱馬上全部關閉（緊急用）。\n要依順序降溫（先關鋼瓶再關管路，避免前驅物凝結）請改用「一鍵降溫」。");
        };
        C<CheckBox>("ChkHeatHide").IsCheckedChanged += (_, _) => _heatHideChanged = true;
    }

    private bool _heatHideChanged = true;

    /// <summary>加熱操作為什麼鎖住；空字串 = 可以操作。</summary>
    private string HeaterLockText(MachineSnapshot s) =>
        _mode == ControlMode.Online ? "ONLINE（生產模式）：加熱設定已鎖住，要修改請先切 OFFLINE" :
        !Can(Permission.ManualControl) ? "修改加熱設定需要工程師以上權限（一鍵升溫 / 降溫：操作員），溫度可以直接看" :
        !s.Connected ? "主控板未連線" :
        _heatJob?.State == SequencerState.Running ? "一鍵升溫 / 降溫執行中，個別設定先鎖住（可按「停止升 / 降溫」）" :
        Busy ? "流程執行中，加熱設定已鎖住" :
        s.SafeState ? "系統在安全狀態：加熱板只保溫，請先按 Reset" : "";

    private void RenderHeaterPage(MachineSnapshot s)
    {
        if (_m is null) return;
        bool locked = !s.Connected || Busy || !Can(Permission.ManualControl) || _heatJob?.State == SequencerState.Running;
        C<TextBlock>("TxtHeatLock").Text = HeaterLockText(s);
        C<Button>("BtnHeatAllOff2").IsEnabled = s.Connected && !Busy && Can(Permission.ManualControl);
        bool hide = C<CheckBox>("ChkHeatHide").IsChecked == true;
        double tol = _m.Config.Heaters.AtTempToleranceC;
        bool known = _m.HeaterSetpointsKnown;
        for (int i = 0; i < 16; i++)
        {
            var r = _heatRows[i];
            var sp = _m.HeaterSetpoint(i);
            double t = s.TempC.Length > i ? s.TempC[i] : double.NaN;
            bool broken = double.IsNaN(t);
            double duty = s.HeaterDutyPct.Length > i ? s.HeaterDutyPct[i] : 0;
            if (_heatHideChanged) ((Border)r.Row.Parent!).IsVisible = !hide || sp is not null;
            r.Pv.Text = broken ? "斷線" : $"{t:0.0}";
            r.Pv.Foreground = broken ? HeatErrBg : Brushes.Black;
            r.Sp.Text = sp is { } v ? $"{v:0}" : "-";
            r.Dev.Text = sp is { } v1 && !broken ? $"{t - v1:+0.0;-0.0;0.0}" : "";
            ToolTip.SetTip(r.Pv, r.Dev.Text.Length > 0 ? $"偏差 {r.Dev.Text} °C" : null);
            r.Out.Text = sp is null ? "" : $"{duty:0}";
            r.OutBar.Width = sp is null ? 0 : Math.Clamp(duty, 0, 100) / 100 * 64;
            r.OutBar.Background = duty > 90 ? HeatErrBg : HeatRampBg;
            r.OutCell.Background = sp is not null && duty > 90 ? OutHot : null;
            bool near = sp is { } v2 && !broken && Math.Abs(t - v2) <= tol;
            r.Row.Background = sp is not null && !broken && !near ? RowWarn : Brushes.White;
            (r.State.Text, r.Chip.Background, r.State.Foreground) =
                broken && sp is not null ? ("熱電偶斷線", HeatErrBg, Brushes.White)
                : sp is null ? ("關", HeatOffBg, Brushes.Black)
                : near ? ("到溫", HeatOkBg, Brushes.White)
                : (t < sp ? "升溫中" : "降溫中", HeatRampBg, Brushes.White);
            r.New.IsEnabled = r.Apply.IsEnabled = !locked;
            r.Off.IsEnabled = !locked && sp is not null;
            if (known && (!_heatSpLoaded || !r.Touched) && !r.New.IsFocused)
            {
                r.New.Value = (decimal)(sp ?? 0);
                r.Touched = false;
            }
        }
        _heatHideChanged = hide;   // 勾選時每次更新都重算（設定變了列要出現 / 消失）
        if (known) _heatSpLoaded = true;
    }
}
