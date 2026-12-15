namespace Ald.Core;

/// <summary>
/// 使用者等級（2026-12-15 定案 5 級）。未登入 = 檢視（只能看、按安全停止 / 中止）。
/// 原廠服務 = 設備商專用：不建帳號，用「機台序號 + 日期」算出的當天服務碼登入（ServiceCode）；客戶的管理員也不能改互鎖類參數。
/// </summary>
public enum UserRole { Viewer = 0, Operator = 1, Engineer = 2, Admin = 3, Service = 4 }

/// <summary>人機上需要權限的動作。</summary>
public enum Permission
{
    /// <summary>安全停止、中止流程：任何人都能按（停機永遠不鎖）。</summary>
    Stop,
    /// <summary>Reset（解除安全狀態）。</summary>
    Reset,
    /// <summary>執行配方（含總覽的抽真空 / 回填）。</summary>
    RunRecipe,
    /// <summary>Loadlock 抽氣 / 洩壓 / 開關 SV。</summary>
    Loadlock,
    /// <summary>傳片（送片 / 取片流程）。</summary>
    Transfer,
    /// <summary>手動修改晶圓位置記錄（確認實物後）。</summary>
    EditWaferMap,
    /// <summary>手動操作頁（各閥、加熱、MFC、馬達）。</summary>
    ManualControl,
    /// <summary>編輯 / 存檔配方。</summary>
    EditRecipe,
    /// <summary>使用者管理。</summary>
    ManageUsers,
    /// <summary>漏率測試、保養計數歸零 / 改提醒上限。</summary>
    Maintenance,
    /// <summary>切到 ONLINE（生產）。</summary>
    GoOnline,
    /// <summary>切回 OFFLINE（工程 / 保養）。</summary>
    GoOffline,
    /// <summary>切換製程模式（PEALD / O3），只能在 OFFLINE。</summary>
    SwitchProcessMode,
    /// <summary>一鍵升溫 / 一鍵降溫（套用已存好的溫度組合），只能在 OFFLINE。</summary>
    HeaterProfile,
    /// <summary>新增 / 修改溫度組合。</summary>
    EditHeaterProfile,
    /// <summary>Chamber 設為維修 / 結束維修，只能在 OFFLINE。</summary>
    ChamberMaintenance,
    /// <summary>一鍵復原（製程中斷後回到安全狀態、取片或續跑非 ALD 步驟）。</summary>
    Recovery,
    /// <summary>ALD 步驟中斷後從中斷的 cycle 續跑（2026-12-15 使用者選：限工程師）。</summary>
    ResumeAld,
    /// <summary>原廠服務：互鎖參數、通訊與槽位、壓力計、韌體更新。</summary>
    ServiceConfig,
}

/// <summary>權限表：等級 ≥ 需求等級即可。改權限分配只改這裡。</summary>
public static class Access
{
    public static UserRole Required(Permission p) => p switch
    {
        Permission.Stop => UserRole.Viewer,
        Permission.Reset or Permission.RunRecipe or Permission.Loadlock or Permission.Transfer or Permission.GoOnline or Permission.GoOffline
            or Permission.HeaterProfile or Permission.Recovery => UserRole.Operator,
        Permission.ManualControl or Permission.EditRecipe or Permission.EditWaferMap or Permission.Maintenance or Permission.SwitchProcessMode
            or Permission.EditHeaterProfile or Permission.ChamberMaintenance or Permission.ResumeAld => UserRole.Engineer,
        Permission.ManageUsers => UserRole.Admin,
        Permission.ServiceConfig => UserRole.Service,
        _ => UserRole.Admin,
    };

    public static bool Can(UserRole role, Permission p) => role >= Required(p);

    public static string Text(UserRole r) => r switch
    {
        UserRole.Operator => "操作員",
        UserRole.Engineer => "工程師",
        UserRole.Admin => "管理員",
        UserRole.Service => "原廠服務",
        _ => "檢視",
    };
}
