using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 確認視窗（規格書第 5 章，2026-12-15 使用者要求「所有按鍵都要彈出確認」）：
/// 會讓機台動作或改設定的按鈕，按下先跳這個視窗，按「確定」才執行並寫 Event Log；按取消不記錄。
/// 預設焦點在「取消」（Enter 不會誤觸執行），Esc = 取消。危險動作紅色標題，要先勾「我已確認」。
/// 不跳確認：安全停止、消音、切頁 / 查詢 / 匯出。
/// </summary>
public partial class MainWindow
{
    private TaskCompletionSource<string?>? _cfm;
    private bool _cfmDanger, _cfmNeedInput;
    private static readonly IBrush CfmNormal = new SolidColorBrush(Color.Parse("#1F2A36"));

    private void WireConfirm()
    {
        var pnl = C<Border>("PnlConfirm");
        C<Button>("BtnCfmCancel").Click += (_, _) => CloseConfirm(null);
        C<Button>("BtnCfmOk").Click += (_, _) =>
        {
            if (_cfmDanger && C<CheckBox>("ChkCfmDanger").IsChecked != true)
            {
                C<TextBlock>("TxtCfmErr").Text = "危險動作：請先勾選「我已確認」";
                return;
            }
            var text = (C<TextBox>("TxtCfmInput").Text ?? "").Trim();
            if (_cfmNeedInput && text.Length == 0)
            {
                C<TextBlock>("TxtCfmErr").Text = "請填寫上面的欄位";
                return;
            }
            CloseConfirm(text);
        };
        pnl.KeyDown += (_, e) => { if (e.Key == Key.Escape) { CloseConfirm(null); e.Handled = true; } };
        C<CheckBox>("ChkCfmDanger").IsCheckedChanged += (_, _) => C<TextBlock>("TxtCfmErr").Text = "";
    }

    private void CloseConfirm(string? result)
    {
        C<Border>("PnlConfirm").IsVisible = false;
        var t = _cfm;
        _cfm = null;
        t?.TrySetResult(result);
    }

    /// <summary>跳確認視窗；回傳 null = 取消，否則 = 輸入欄位內容（沒有輸入欄位時是空字串）。</summary>
    /// <param name="input">要人填的欄位提示（例如維修原因）；null = 沒有輸入欄位</param>
    private Task<string?> Ask(string title, string body, bool danger = false, string? input = null, string okText = "確定")
    {
        _cfm?.TrySetResult(null);   // 前一個還開著就當取消
        _cfm = new TaskCompletionSource<string?>();
        _cfmDanger = danger;
        _cfmNeedInput = input is not null;
        var t = C<TextBlock>("TxtCfmTitle");
        t.Text = (danger ? "⚠ " : "") + title;
        t.Foreground = danger ? HAlarm : CfmNormal;
        C<TextBlock>("TxtCfmBody").Text = body;
        C<TextBlock>("TxtCfmErr").Text = "";
        var box = C<TextBox>("TxtCfmInput");
        box.IsVisible = input is not null;
        box.Watermark = input;
        box.Text = "";
        var chk = C<CheckBox>("ChkCfmDanger");
        chk.IsVisible = danger;
        chk.IsChecked = false;
        var ok = C<Button>("BtnCfmOk");
        ok.Content = okText;
        ok.Background = danger ? HAlarm : new SolidColorBrush(Color.Parse("#1565C0"));
        C<Border>("PnlConfirm").IsVisible = true;
        if (input is not null) box.Focus(); else C<Button>("BtnCfmCancel").Focus();
        return _cfm.Task;
    }

    private async Task<bool> Confirm(string title, string body, bool danger = false, string okText = "確定")
        => await Ask(title, body, danger, null, okText) is not null;

    private string PmDangerousText() => PmDangerous(out var why) ? why : "";

    /// <summary>PM 有片或高溫：Vent / 中止這類動作算危險（要勾「我已確認」）。</summary>
    private bool PmDangerous(out string why)
    {
        why = "";
        if (_m is null) return false;
        var parts = new List<string>();
        if (_wafers?.Pm != false) parts.Add(_wafers?.Pm == true ? $"PM 有片{(_wafers.PmId.Length > 0 ? " " + _wafers.PmId : "")}" : "PM 晶圓位置不明");
        double hot = _m.Config.Hmi.VentHotDegC;
        var ch = _m.Config.Heaters.Channels;
        var s = _m.Snapshot;
        for (int i = 0; i < ch.Count && i < s.TempC.Length; i++)
            if (ch[i].Name.StartsWith("CHUCK", StringComparison.OrdinalIgnoreCase) && s.TempC[i] > hot)
            { parts.Add($"{ch[i].Name} {s.TempC[i]:0.0} °C（> {hot:0} °C）"); break; }
        why = string.Join("、", parts);
        return parts.Count > 0;
    }
}
