using Ald.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Ald.Hmi;

/// <summary>
/// 截圖用（開發 / 文件，不給操作員用）：AldChamber --shot 檔名.png [--tab 頁名] [--shot-role Engineer] [--shot-show 控制項名稱] [--shot-delay 秒]
/// 開機後等幾秒切到指定頁、截整個視窗存 PNG 後關閉程式。--shot-role 只影響這次截圖的畫面權限顯示。
/// </summary>
public partial class MainWindow
{
    public void ScheduleShot(string file, string? tab, string? role, string? show, double delayS)
    {
        if (role is not null && Enum.TryParse<UserRole>(role, out var r)) { _user = "screenshot"; _role = r; }
        DispatcherTimer.RunOnce(() =>
        {
            if (tab is not null) GoTab(tab);
            if (show is not null)
                foreach (var name in show.Split(','))
                    switch (name)
                    {
                        case "Recovery": if (_ckpt is not null) OpenRecovery(); break;
                        case "HeatUp": OpenHeatProfile(true); break;
                        case "Login": OpenLogin(false); break;
                        case "WaferPop": OpenWaferPopup(C<Button>("BtnWaferReg")); break;   // 小窗是獨立視窗，要用螢幕擷取（import -window root）
                        case "Confirm": _ = Confirm("ALD V1 開", "按「確定」送出命令。"); break;
                        case "Danger": _ = Ask("PM 回填大氣", "注意：PM 有片 W01。\n回填後 PM 回到大氣。", danger: true); break;
                        case "TvPop": OpenOvPopup(C<OverviewView>("OvPm"), "TV"); break;   // 控壓閥圖示小窗（螢幕擷取）
                        case "CanSet": OpenCanSet(1); break;
                        case "ExpManual": C<Expander>("ExpManual").IsExpanded = true; break;
                        case "ManualEnd":   // 條列手動操作展開並捲到最下面（控壓閥 / 氣體偵測）
                            C<Expander>("ExpManual").IsExpanded = true;
                            DispatcherTimer.RunOnce(() => (C<Grid>("PnlManual").Parent as ScrollViewer)?.ScrollToEnd(), TimeSpan.FromSeconds(1));
                            break;
                        case var x when x.StartsWith("Sel:"):   // 選子分頁：Sel:TabItem名稱
                            if (this.FindControl<TabItem>(x[4..]) is { } ti) ti.IsSelected = true;
                            break;
                        default: if (this.FindControl<Control>(name) is { } c) c.IsVisible = true; break;
                    }
            DispatcherTimer.RunOnce(() =>
            {
                var size = new PixelSize((int)Bounds.Width * 2, (int)Bounds.Height * 2);
                using var bmp = new RenderTargetBitmap(size, new Vector(192, 192));
                bmp.Render(this);
                bmp.Save(file);
                Close();
            }, TimeSpan.FromSeconds(1.5));
        }, TimeSpan.FromSeconds(delayS));
    }
}
