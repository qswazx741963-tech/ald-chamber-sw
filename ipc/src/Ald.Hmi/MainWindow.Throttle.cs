using System.Text;
using Ald.Core;
using Avalonia.Controls;

namespace Ald.Hmi;

/// <summary>
/// 控壓閥（Nor-Cal TBV + IQ+，裝在 Dry pump 粗抽管）手動操作，與氣體偵測器（Midas-M）狀態，2026-12-17。
/// 主控板在 PM vent 時強制關、安全狀態強制全開，這裡顯示「實際送出」的模式。
/// 氣體偵測的互鎖靠硬線（AL2 / Fault → 安全狀態），這裡只顯示濃度與復歸偵測器的閂鎖警報。
/// </summary>
public partial class MainWindow
{
    private static readonly string[] TvModeText = { "全開", "全關", "開度 %", "壓力 Torr" };

    private void WireThrottleGas()
    {
        if (_m is null) return;
        var cmb = C<ComboBox>("CmbTvMode");
        cmb.ItemsSource = new[] { TvModeText[2], TvModeText[3] };
        cmb.SelectedIndex = 1;
        var num = C<NumericUpDown>("NumTvValue");
        void Limits()
        {
            bool pres = cmb.SelectedIndex == 1;
            num.Maximum = pres ? (decimal)Math.Min(_m.Config.ThrottleValve.GaugeFullScaleTorr, 10) : 100;
            num.Increment = pres ? 0.1m : 1m;
            C<TextBlock>("TxtTvUnit").Text = pres ? "Torr" : "%";
        }
        cmb.SelectionChanged += (_, _) => Limits();
        Limits();
        C<Button>("BtnTvApply").Click += (_, _) =>
        {
            double v = (double)(num.Value ?? 0);
            var s = cmb.SelectedIndex == 1 ? new ThrottleSetting(ThrottleMode.Pressure, v) : new ThrottleSetting(ThrottleMode.Position, v);
            Cmd($"控壓閥 → {s}", () => _m.SetThrottleValve(s));
        };
        C<Button>("BtnTvOpen").Click += (_, _) => Cmd("控壓閥全開", () => _m.SetThrottleValve(ThrottleSetting.FullOpen));
        C<Button>("BtnTvClose").Click += (_, _) => Cmd("控壓閥全關", () => _m.SetThrottleValve(new ThrottleSetting(ThrottleMode.Close)));
        C<Button>("BtnGasReset").Click += (_, _) => Cmd("復歸氣體偵測器閂鎖警報",
            () => _status = $"氣體偵測器復歸：{_m.ResetGasDetectors()} / {_m.Config.GasDetectors.Count} 台成功（硬線警報消失後，安全狀態仍要按 Reset）",
            detail: "經網路送出 Midas-M 的「復歸警報與故障」命令（同前面板按鈕）。氣體還在的話警報會再出現。");
    }

    private void RenderThrottleGas(MachineSnapshot s)
    {
        if (_m is null) return;
        bool tv = _m.Config.ThrottleValve.Enabled;
        foreach (var n in new[] { "CmbTvMode", "NumTvValue", "BtnTvApply", "BtnTvOpen", "BtnTvClose" }) C<Control>(n).IsEnabled = tv;
        C<TextBlock>("TxtTvInfo").Text = tv ? ThrottleLine(s) + $"\n命令 {_m.ThrottleCommand}" : "沒有安裝（config throttleValve.enabled = false）";
        C<TextBlock>("TxtGasInfo").Text = _m.Config.GasDetectors.Count == 0 ? "沒有設定（config gasDetectors）" : GasText(s);
        C<Button>("BtnGasReset").IsEnabled = _m.Config.GasDetectors.Any(g => g.Host.Length > 0);
    }

    /// <summary>一行控壓閥狀態（手動頁、製程監看共用）。</summary>
    private static string ThrottleLine(MachineSnapshot s)
    {
        if (!s.TvEnabled) return "控壓閥                     主控板尚未啟用";
        string mode = TvModeText[(int)s.TvModeOut % 4] + (s.TvForcedClose ? "（vent 強制關）" : s.TvForcedOpen ? "（安全狀態強制全開）" : "");
        string st = !s.TvOnline ? "  ⚠ 通訊中斷" : s.TvFault ? "  ⚠ 控制器故障" : "";
        return $"控壓閥 {mode,-12} {P(s.TvPressureTorr)} Torr  開度 {(double.IsNaN(s.TvPositionPct) ? "--" : $"{s.TvPositionPct:0.0}")} %{st}";
    }

    /// <summary>製程監看用：有警報才顯示一行。</summary>
    private string GasLine(MachineSnapshot s)
    {
        if (_m is null || _m.Config.GasDetectors.Count == 0 || !s.AnyGasRelay) return "";
        return "⚠ 氣體偵測：" + string.Join("、", _m.Config.GasDetectors.Take(3).Select((g, i) => (g, r: s.GasRelays[i], u: i + 1))
            .Where(x => x.r.Any).Select(x => $"{x.u} 號 {(x.r.Al2 ? "AL2" : x.r.Fault ? "Fault" : "AL1")}"));
    }

    private string GasText(MachineSnapshot s)
    {
        var t = new StringBuilder();
        for (int i = 0; i < _m!.Config.GasDetectors.Count && i < 3; i++)
        {
            var g = _m.Config.GasDetectors[i];
            var r = s.GasRelays[i];
            string relay = r.Al2 ? "AL2 ⚠" : r.Fault ? "Fault ⚠" : r.Al1 ? "AL1 ⚠" : "正常";
            t.Append($"{i + 1} 號 {(g.Location.Length > 0 ? g.Location : g.Name)}：{relay}");
            var rd = s.GasReadings.FirstOrDefault(x => x.Unit == i + 1);
            if (g.Host.Length == 0) t.Append("（只接硬線）");
            else if (rd is not { Online: true }) t.Append("（網路讀值中斷）");
            else t.Append("　" + string.Join("  ", rd.Channels.Select(c => $"{c.Gas} {c.Value:G3} {c.Unit}{(c.Al2 ? "‼" : c.Al1 ? "!" : "")}")));
            t.AppendLine();
        }
        if (s.GasTrip) t.Append("主控板已因氣體警報進安全狀態（警報消失後按 Reset）");
        return t.ToString().TrimEnd();
    }
}
