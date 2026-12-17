using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Ald.Comm.Generated;
using Ald.Core;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ald.Hmi;

/// <summary>
/// 系統頁：版本（人機 / 各板韌體 / 暫存器表）、時間與 NTP、磁碟與資料庫大小、備份（config + data 打包 zip）、
/// 關閉人機 / IPC 重新開機 / 關機（Linux systemctl；Windows 不提供，請用系統關機）。
/// 備份、關閉、重開都要管理員、OFFLINE、沒有流程。還原備份要先關人機、解壓覆蓋（避免執行中換掉資料庫）。
/// </summary>
public partial class MainWindow
{
    private TextBlock? _sysInfo, _sysMsg;
    private Button? _sysBackup, _sysClose, _sysReboot, _sysOff;
    private DateTime _sysAt = DateTime.MinValue, _sysSlowAt = DateTime.MinValue;
    private readonly DateTime _hmiStart = DateTime.Now;
    private string _sysSlow = "";
    private bool _sysSlowBusy;

    private static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    private void WireSystem()
    {
        var root = new DockPanel();
        var head = new TextBlock { Text = "系統", FontSize = 18, FontWeight = FontWeight.Bold, Margin = new(0, 0, 0, 6) };
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var right = new StackPanel { Width = 380, Spacing = 8, Margin = new(12, 0, 0, 0) };
        right.Children.Add(new TextBlock { Text = "備份", FontWeight = FontWeight.Bold, FontSize = 15 });
        right.Children.Add(new TextBlock
        {
            Text = "把 config 與 data（配方以外的設定、帳號、記錄資料庫、晶圓位置、保養、鋼瓶…）打包成 zip，存在資料夾 backup/。建議每次改設定或保養後做一次，複製到隨身碟保存。",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray,
        });
        _sysBackup = new Button { Content = "立即備份…" };
        _sysBackup.Click += async (_, _) => await Backup();
        right.Children.Add(_sysBackup);
        right.Children.Add(new TextBlock
        {
            Text = "還原：先關閉人機，把備份 zip 解壓縮覆蓋到程式資料夾（config/、data/），再開人機。執行中不提供還原，避免資料庫被換掉。",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray,
        });
        right.Children.Add(new Separator { Margin = new(0, 6) });
        right.Children.Add(new TextBlock { Text = "關閉 / 重新開機", FontWeight = FontWeight.Bold, FontSize = 15 });
        right.Children.Add(new TextBlock
        {
            Text = "人機關掉後主控板會因看門狗逾時進安全狀態（輸出全關），這是正常保護。要 OFFLINE、沒有流程、管理員以上。",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray,
        });
        var row = new WrapPanel();
        _sysClose = new Button { Content = "關閉人機…", Margin = new(0, 0, 8, 6) };
        _sysClose.Click += async (_, _) => await SysPower("close");
        _sysReboot = new Button { Content = "IPC 重新開機…", Margin = new(0, 0, 8, 6) };
        _sysReboot.Click += async (_, _) => await SysPower("reboot");
        _sysOff = new Button { Content = "IPC 關機…", Margin = new(0, 0, 8, 6), Background = new SolidColorBrush(Color.Parse("#B03030")), Foreground = Brushes.White };
        _sysOff.Click += async (_, _) => await SysPower("poweroff");
        row.Children.Add(_sysClose); row.Children.Add(_sysReboot); row.Children.Add(_sysOff);
        right.Children.Add(row);
        _sysMsg = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#4A5866")) };
        right.Children.Add(_sysMsg);
        DockPanel.SetDock(right, Dock.Right);
        root.Children.Add(right);

        _sysInfo = new SelectableTextBlock { FontFamily = new FontFamily("monospace"), FontSize = 13, Margin = new(10) };
        root.Children.Add(new Border
        {
            Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.Parse("#B8C4D0")), BorderThickness = new(1),
            Child = new ScrollViewer { Content = _sysInfo },
        });
        C<Border>("HostSys").Child = root;
    }

    private bool SysOpOk(out string why)
    {
        why = "";
        if (_role < UserRole.Admin) why = "要管理員以上";
        else if (_mode != ControlMode.Offline) why = "要先切 OFFLINE";
        else if (Busy || CanActive) why = "有流程在執行";
        return why.Length == 0;
    }

    private void RenderSystem()
    {
        if (_sysInfo is null || !C<Border>("HostSys").IsEffectivelyVisible) return;
        bool ok = SysOpOk(out var why);
        foreach (var b in new[] { _sysBackup!, _sysClose! }) { b.IsEnabled = ok; ToolTip.SetTip(b, ok ? null : why); }
        foreach (var b in new[] { _sysReboot!, _sysOff! })
        {
            b.IsEnabled = ok && IsLinux;
            ToolTip.SetTip(b, !IsLinux ? "Windows 試用版不提供，請用系統的關機" : ok ? null : why);
        }
        if (DateTime.Now - _sysAt < TimeSpan.FromSeconds(1)) return;
        _sysAt = DateTime.Now;
        if (DateTime.Now - _sysSlowAt > TimeSpan.FromSeconds(15) && !_sysSlowBusy) _ = SlowInfo();

        var sb = new StringBuilder();
        var asm = Assembly.GetExecutingAssembly();
        string ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm.GetName().Version?.ToString() ?? "?";
        sb.AppendLine("── 軟體 ──");
        sb.AppendLine($"人機版本      {ver}");
        sb.AppendLine($".NET          {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"作業系統      {RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）");
        sb.AppendLine($"電腦名稱      {Environment.MachineName}");
        sb.AppendLine($"人機已執行    {(DateTime.Now - _hmiStart):d\\.hh\\:mm\\:ss}");
        sb.AppendLine($"設定檔        {Path.GetFullPath(ConfigPath)}");
        sb.AppendLine();
        sb.AppendLine("── 控制板 ──");
        sb.AppendLine($"暫存器表版本  IPC {RegisterMap.MapVersion}，主控板回報 {(_m?.Snapshot.Connected == true ? _m.Snapshot.MapVersionSeen.ToString() : "—")}");
        foreach (var b in IoBoards)
        {
            var d = _m?.RawInput(b.Slot);
            string fw = d is { Length: > 1 } ? $"v{d[1] >> 8}.{d[1] & 0xFF}" : "離線";
            sb.AppendLine($"{IoBoardText.GetValueOrDefault(b.Name, b.Name),-12}  韌體 {fw}");
        }
        sb.AppendLine();
        sb.AppendLine("── 時間 ──");
        sb.AppendLine($"IPC 時間      {DateTime.Now:yyyy-MM-dd HH:mm:ss}（{TimeZoneInfo.Local.DisplayName}）");
        sb.Append(_sysSlow);
        _sysInfo.Text = sb.ToString();
    }

    /// <summary>比較慢的資訊（NTP、磁碟、資料夾大小）背景算，15 秒一次。</summary>
    private async Task SlowInfo()
    {
        _sysSlowBusy = true;
        _sysSlowAt = DateTime.Now;
        string dbPath = _m?.Config.DataLog.Path ?? "data/ald.db";
        try
        {
            _sysSlow = await Task.Run(() =>
            {
                var sb = new StringBuilder();
                if (IsLinux)
                {
                    string ntp = Run("timedatectl", "show -p NTPSynchronized --value").Trim();
                    sb.AppendLine($"NTP 校時      {(ntp == "yes" ? "已同步" : ntp == "no" ? "未同步（檢查網路 / NTP 伺服器）" : "無法取得")}");
                }
                else sb.AppendLine("NTP 校時      Windows：請看系統「日期和時間」設定");
                sb.AppendLine();
                sb.AppendLine("── 磁碟與資料 ──");
                var full = Path.GetFullPath(dbPath);
                try
                {
                    var drive = new DriveInfo(Path.GetPathRoot(full)!);
                    double freePct = drive.TotalSize > 0 ? drive.AvailableFreeSpace * 100.0 / drive.TotalSize : 0;
                    sb.AppendLine($"磁碟 {drive.Name,-8} 可用 {Gb(drive.AvailableFreeSpace)} / 共 {Gb(drive.TotalSize)}（{freePct:0}%）{(freePct < 10 ? "  ⚠ 空間不足" : "")}");
                }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { sb.AppendLine($"磁碟          讀不到：{e.Message}"); }
                sb.AppendLine($"記錄資料庫    {full}  {Mb(FileLen(full))}");
                var dir = Path.GetDirectoryName(full)!;
                sb.AppendLine($"data 資料夾   {Mb(DirLen(dir))}");
                sb.AppendLine($"保留天數      {_m?.Config.DataLog.KeepDays} 天（Config → 資料記錄）");
                var bk = BackupDir;
                if (Directory.Exists(bk))
                {
                    var last = new DirectoryInfo(bk).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
                    sb.AppendLine($"最近備份      {(last is null ? "沒有" : $"{last.LastWriteTime:yyyy-MM-dd HH:mm}  {last.Name}  {Mb(last.Length)}")}");
                }
                else sb.AppendLine("最近備份      沒有");
                return sb.ToString();
            });
        }
        finally { _sysSlowBusy = false; }

        static string Gb(long b) => $"{b / 1024.0 / 1024 / 1024:0.0} GB";
        static string Mb(long b) => $"{b / 1024.0 / 1024:0.0} MB";
        static long FileLen(string p) => File.Exists(p) ? new FileInfo(p).Length : 0;
        static long DirLen(string p)
        {
            try { return Directory.Exists(p) ? new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        }
    }

    private static string Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (p is null) return "";
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return o;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return ""; }
    }

    private string DataDir => Path.GetDirectoryName(Path.GetFullPath(_m?.Config.DataLog.Path ?? "data/ald.db"))!;
    private string BackupDir => Path.Combine(Path.GetDirectoryName(DataDir) ?? ".", "backup");

    private async Task Backup()
    {
        if (!SysOpOk(out var why)) { _status = "不能備份：" + why; return; }
        var cfgDir = Path.GetDirectoryName(Path.GetFullPath(ConfigPath))!;
        if (!await Confirm("備份", $"打包：\n• {cfgDir}\n• {DataDir}（資料庫用複本，不影響執行）\n存到 {BackupDir}")) return;
        var zip = Path.Combine(BackupDir, $"ALD-backup-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        _sysMsg!.Text = "備份中…";
        try
        {
            string data = DataDir, bkDir = BackupDir;
            int n = await Task.Run(() =>
            {
                Directory.CreateDirectory(bkDir);
                int count = 0;
                using var z = ZipFile.Open(zip, ZipArchiveMode.Create);
                void AddDir(string dir, string prefix)
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        if (f.StartsWith(bkDir, StringComparison.Ordinal) || f.EndsWith(".tmp")) continue;
                        var rel = prefix + "/" + Path.GetRelativePath(dir, f).Replace('\\', '/');
                        // 資料庫執行中：用共享讀取開，複製當下內容
                        using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var dst = z.CreateEntry(rel, CompressionLevel.Optimal).Open();
                        src.CopyTo(dst);
                        count++;
                    }
                }
                AddDir(cfgDir, "config");
                if (!Path.GetFullPath(data).StartsWith(Path.GetFullPath(cfgDir), StringComparison.Ordinal)) AddDir(data, "data");
                return count;
            });
            _sysMsg.Text = $"備份完成：{n} 個檔案\n{zip}";
            _alarmLog?.Add(OpSource, "Info", $"系統備份 {Path.GetFileName(zip)}（{n} 個檔案）", evt: "OPERATOR");
            _sysSlowAt = DateTime.MinValue;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _sysMsg.Text = "備份失敗：" + e.Message; }
    }

    private async Task SysPower(string what)
    {
        if (!SysOpOk(out var why)) { _status = "不能執行：" + why; return; }
        string title = what switch { "close" => "關閉人機", "reboot" => "IPC 重新開機", _ => "IPC 關機" };
        if (!await Confirm(title, $"{title}後主控板會因看門狗逾時進安全狀態（輸出全關、加熱停），確認機台可以停下。" +
                                  (what == "poweroff" ? "\n關機後要到現場按 IPC 電源才能再開。" : ""), danger: true)) return;
        _alarmLog?.Add(OpSource, "Warning", title, evt: "OPERATOR");
        if (what == "close")
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) d.Shutdown();
            else Close();
            return;
        }
        string o = Run("systemctl", what);
        _sysMsg!.Text = $"已送出 systemctl {what}{(o.Length > 0 ? "：" + o : "")}（沒反應的話：此帳號可能沒有權限，請用 sudo 或系統關機）";
    }
}
