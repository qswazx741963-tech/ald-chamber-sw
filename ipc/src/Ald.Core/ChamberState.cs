namespace Ald.Core;

/// <summary>
/// Chamber 維修狀態（規格書 3.3，取代整機維修模式）：設為維修的 Chamber，Sequence 不會用它，Go Online 也擋。
/// 只能在 OFFLINE、工程師以上切換，原因與設定者存檔（重開機仍維持）並寫 Event Log。
/// </summary>
public sealed record ChamberMaint
{
    public int SchemaVersion { get; init; } = DataFormat.ChamberState;
    public bool PmMaintenance { get; init; }
    public string Reason { get; init; } = "";
    public string By { get; init; } = "";
    public DateTime? SinceUtc { get; init; }
}

public sealed class ChamberMaintStore
{
    private readonly string _path;
    public ChamberMaint State { get; private set; } = new();
    public string Note { get; private set; } = "";

    public ChamberMaintStore(string path)
    {
        _path = path;
        try { State = JsonFile.Read<ChamberMaint>(path, DataFormat.ChamberState, "Chamber 狀態檔") ?? new(); }
        catch (FormatException e) { Note = e.Message; State = new() { PmMaintenance = true, Reason = "狀態檔版本不符，先當作維修中" }; }
    }

    public void Set(bool maintenance, string reason, string by)
    {
        if (maintenance && string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("請填維修原因");
        var st = maintenance
            ? new ChamberMaint { PmMaintenance = true, Reason = reason.Trim(), By = by, SinceUtc = DateTime.UtcNow }
            : new ChamberMaint();
        JsonFile.Write(_path, st);
        State = st;
    }

    /// <summary>切換前檢查（回傳不能切的原因）。</summary>
    public static List<string> SwitchProblems(UserRole role, ControlMode mode, bool busy)
    {
        var e = new List<string>();
        if (!Access.Can(role, Permission.ChamberMaintenance)) e.Add($"需要{Access.Text(Access.Required(Permission.ChamberMaintenance))}以上登入");
        if (mode != ControlMode.Offline) e.Add("只能在 OFFLINE 切換");
        if (busy) e.Add("有流程正在執行");
        return e;
    }
}
