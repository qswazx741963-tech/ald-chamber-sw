using Ald.Core;
using Ald.Data;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Ald.Hmi;

/// <summary>
/// 登入與權限：未登入 = 檢視；權限表在 Ald.Core.Access。安全停止 / 中止流程永遠不鎖。
/// config hmi.idleLogoutMinutes 沒有操作自動登出。登入、登出、帳號異動都寫進事件記錄。
/// </summary>
public partial class MainWindow
{
    private readonly UserStore? _users;
    private string? _user;
    private UserRole _role = UserRole.Viewer;
    private DateTime _lastInput = DateTime.Now;
    private bool _defaultPw;
    private DateTime _loginAt;

    private void OpenLogin(bool switching)
    {
        C<TextBlock>("TxtLoginTitle").Text = switching ? "切換使用者" : "登入";
        C<TextBlock>("TxtLoginWho").Text = _user is null ? "目前：未登入（檢視）"
            : $"目前：{_user}（{Access.Text(_role)}），{_loginAt:HH:mm} 登入；{Math.Max(0, (IdleLogout - (DateTime.Now - _lastInput)).TotalMinutes):0} 分鐘沒操作會自動登出";
        C<TextBox>("TxtLoginName").Text = "";
        C<TextBox>("TxtLoginPw").Text = "";
        C<TextBlock>("TxtLoginErr").Text = _users is null ? "沒有帳號資料庫" : "";
        C<Border>("PnlLogin").IsVisible = true;
        C<TextBox>("TxtLoginName").Focus();
    }

    private void OpenPw()
    {
        foreach (var n in new[] { "TxtMyOld", "TxtMyNew", "TxtMyNew2" }) C<TextBox>(n).Text = "";
        C<TextBlock>("TxtPwTitle").Text = $"變更密碼（{_user}）";
        C<TextBlock>("TxtPwErr").Text = _role == UserRole.Service ? "原廠服務沒有帳號密碼可改" : "";
        C<Border>("PnlPw").IsVisible = true;
        C<TextBox>("TxtMyOld").Focus();
    }

    private TimeSpan IdleLogout => TimeSpan.FromMinutes(_m?.Config.Hmi.IdleLogoutMinutes ?? 30);
    /// <summary>權限 = 登入等級夠 且 目前控制模式允許（ONLINE 鎖手動 / 編輯 / 保養）。</summary>
    private bool Can(Permission p) => Access.Can(_role, p) && ControlModes.Allowed(_mode, p);
    /// <summary>登入 / 登出（舊選單項目用，現在由使用者鈕呼叫）。</summary>
    private Action LoginClicked = () => { };
    private string OpSource => $"操作:{_user ?? "未登入"}";

    private void WireAccess()
    {
        AddHandler(PointerPressedEvent, (_, _) => _lastInput = DateTime.Now, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, _) => _lastInput = DateTime.Now, RoutingStrategies.Tunnel, handledEventsToo: true);
        _defaultPw = _users?.DefaultPasswordInUse ?? false;

        // 頂部使用者鈕（2026-12-15：登入 / 換使用者不放選單）：未登入 → 登入視窗；已登入 → 切換使用者 / 變更密碼 / 登出
        var panel = C<Border>("PnlLogin");
        var userMenu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Item(string text, Action a) { var mi = new MenuItem { Header = text, FontSize = 15, MinWidth = 200 }; mi.Click += (_, _) => a(); userMenu.Items.Add(mi); }
        Item("切換使用者…", () => OpenLogin(switching: true));
        Item("變更密碼…", OpenPw);
        userMenu.Items.Add(new Separator());
        Item("登出（回到檢視）", () => Logout("登出"));
        C<Button>("BtnUser").Click += (_, _) =>
        {
            if (_user is null) OpenLogin(switching: false);
            else userMenu.ShowAt(C<Button>("BtnUser"));
        };
        LoginClicked = () => { if (_user is null) OpenLogin(false); else Logout("登出"); };
        C<Button>("BtnLoginCancel").Click += (_, _) => panel.IsVisible = false;
        C<Button>("BtnLoginOk").Click += (_, _) =>
        {
            if (_users is null) return;
            string name = (C<TextBox>("TxtLoginName").Text ?? "").Trim();
            var hmi = _m?.Config.Hmi;
            Func<string, bool>? service = hmi is { ServiceKey.Length: > 0 }
                ? code => ServiceCode.Verify(hmi.ServiceKey, hmi.MachineSerial, DateOnly.FromDateTime(DateTime.Now), code) : null;
            var role = _users.Login(name, C<TextBox>("TxtLoginPw").Text ?? "", service);
            if (role is null)
            {
                var lockLeft = _users.LockRemaining(name);
                int fails = _users.Failures(name);
                C<TextBlock>("TxtLoginErr").Text = lockLeft is { } l
                    ? $"這個帳號連錯 {UserStore.MaxFailures} 次，已鎖住，{Math.Ceiling(l.TotalMinutes):0} 分鐘後再試"
                    : string.Equals(name, UserStore.ServiceAccount, StringComparison.OrdinalIgnoreCase) && service is null
                        ? "這台機台沒有設定原廠服務碼金鑰，不能用原廠登入"
                        : $"帳號或密碼錯誤{(fails > 0 ? $"（再錯 {UserStore.MaxFailures - fails} 次會鎖住 15 分鐘）" : "")}";
                C<TextBox>("TxtLoginPw").Text = "";
                _alarmLog?.Add("登入", "Warning", $"登入失敗：{name}{(lockLeft is not null ? "（帳號已鎖住）" : "")}", evt: "OPERATOR");
                return;
            }
            var prev = _user;
            _user = role == UserRole.Service ? "原廠服務"
                : _users.List().FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? name;
            _role = role.Value;
            _lastInput = DateTime.Now;
            _loginAt = DateTime.Now;
            panel.IsVisible = false;
            _status = $"{_user}（{Access.Text(_role)}）已登入" + (_defaultPw ? "。admin 還是出廠預設密碼，請按使用者鈕 → 變更密碼" : "");
            _alarmLog?.Add("登入", "Info", prev is null ? $"{_user}（{Access.Text(_role)}）登入" : $"切換使用者 {prev} → {_user}（{Access.Text(_role)}）", evt: "OPERATOR");
            RefreshUsers();
        };

        // 變更自己的密碼（使用者鈕 → 變更密碼）
        C<Button>("BtnPwCancel").Click += (_, _) => C<Border>("PnlPw").IsVisible = false;
        C<Button>("BtnMyPw").Click += (_, _) =>
        {
            try
            {
                if (_user is null || _users is null || _role == UserRole.Service) throw new InvalidOperationException("原廠服務沒有帳號密碼可改");
                if (_users.Login(_user, C<TextBox>("TxtMyOld").Text ?? "") is null) throw new ArgumentException("目前密碼不對");
                var a = C<TextBox>("TxtMyNew").Text ?? "";
                if (a != (C<TextBox>("TxtMyNew2").Text ?? "")) throw new ArgumentException("兩次輸入的新密碼不一樣");
                _users.SetPassword(_user, a);
                C<Border>("PnlPw").IsVisible = false;
                _defaultPw = _users.DefaultPasswordInUse;
                _status = $"{_user} 變更密碼完成";
                _alarmLog?.Add(OpSource, "Info", $"{_user} 變更密碼", evt: "OPERATOR");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { C<TextBlock>("TxtPwErr").Text = e.Message; }
        };

        // 使用者管理（管理員）
        var roles = new[] { UserRole.Operator, UserRole.Engineer, UserRole.Admin };
        var cmbRole = C<ComboBox>("CmbURole");
        cmbRole.ItemsSource = roles.Select(Access.Text).ToList();
        cmbRole.SelectedIndex = 0;
        UserRole SelRole() => roles[Math.Max(0, cmbRole.SelectedIndex)];
        string UName() => (C<TextBox>("TxtUName").Text ?? "").Trim();
        string UPw() => C<TextBox>("TxtUPw").Text ?? "";
        var lst = C<ListBox>("LstUsers");
        lst.SelectionChanged += (_, _) =>
        {
            if (lst.SelectedItem is not string row || _users is null) return;
            var u = _users.List().FirstOrDefault(x => row.StartsWith(x.Name + " "));
            if (u is null) return;
            C<TextBox>("TxtUName").Text = u.Name;
            cmbRole.SelectedIndex = Array.IndexOf(roles, u.Role);
        };
        C<Button>("BtnUAdd").Click += (_, _) => UserOp("新增帳號", () => { _users!.Add(UName(), SelRole(), UPw()); return $"新增帳號 {UName()}（{Access.Text(SelRole())}）"; });
        C<Button>("BtnURole").Click += (_, _) => UserOp("改等級", () => { _users!.SetRole(UName(), SelRole()); return $"{UName()} 改為 {Access.Text(SelRole())}"; });
        C<Button>("BtnUPw").Click += (_, _) => UserOp("重設密碼", () => { _users!.SetPassword(UName(), UPw()); return $"重設 {UName()} 的密碼"; });
        C<Button>("BtnUDel").Click += (_, _) => UserOp("刪除帳號", () =>
        {
            if (string.Equals(UName(), _user, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("不能刪除自己");
            _users!.Delete(UName());
            return $"刪除帳號 {UName()}";
        });
        RefreshUsers();
    }

    private async void UserOp(string what, Func<string> act)
    {
        if (!await Confirm(what, $"帳號：{(C<TextBox>("TxtUName").Text ?? "").Trim()}\n按「確定」執行（會寫進 Event Log）。")) return;
        try
        {
            var msg = act();
            _status = msg;
            C<TextBox>("TxtUPw").Text = "";
            _defaultPw = _users?.DefaultPasswordInUse ?? false;
            _alarmLog?.Add(OpSource, "Info", msg, evt: "OPERATOR");
            RefreshUsers();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { _status = $"{what}失敗：{e.Message}"; }
    }

    private void RefreshUsers()
    {
        if (_users is null) return;
        C<ListBox>("LstUsers").ItemsSource = Can(Permission.ManageUsers)
            ? _users.List().Select(u => $"{u.Name} — {Access.Text(u.Role)}（建立 {u.Created:yyyy-MM-dd}）").ToList()
            : new List<string>();
    }

    private void Logout(string why)
    {
        _alarmLog?.Add("登入", "Info", $"{_user} {why}", evt: "OPERATOR");
        _status = $"{_user} {why}";
        _user = null;
        _role = UserRole.Viewer;
        RefreshUsers();
    }

    private void RenderAccess()
    {
        if (_user is not null && DateTime.Now - _lastInput > IdleLogout) Logout($"{IdleLogout.TotalMinutes:0} 分鐘沒有操作，自動登出");

        C<TextBlock>("TxtUser").Text = _user is null ? "🔑 登入" : $"👤 {_user}（{Access.Text(_role)}）▾";
        C<Button>("BtnReset").IsEnabled = Can(Permission.Reset);
        foreach (var b in new[] { "BtnLlPump", "BtnLlVent", "BtnSvOpen", "BtnSvClose" }) C<Button>(b).IsEnabled = Can(Permission.Loadlock) && !XferRunning && _auto?.State != SequencerState.Running && !BatchRunning;
        C<StackPanel>("PnlUsers").IsEnabled = Can(Permission.ManageUsers);
        C<TextBlock>("TxtMe").Text = _user is null ? "請先登入" : $"目前登入：{_user}（{Access.Text(_role)}）"
            + (_defaultPw ? "\n⚠ admin 還是出廠預設密碼，請盡快變更（使用者鈕 → 變更密碼）" : "");
    }
}
