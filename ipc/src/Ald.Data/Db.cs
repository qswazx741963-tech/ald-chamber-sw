using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Ald.Data;

/// <summary>
/// SQLite 共用工具：開檔、資料表版本升級、時間格式。
///
/// 資料表版本（50 年壽命審查 2026-12-15）：
/// - 每個元件（alarm / runs / trend / users / maint）在 schema_info 表記自己的版本號，
///   開檔時依序執行還沒跑過的升級步驟（每步一個交易，中途斷電不會半套）。
/// - 升級步驟只能「加」在最後面，已發布的步驟永遠不改，舊資料庫才能一路升上來。
/// - 資料庫版本比程式新（新版軟體寫過、又裝回舊版）→ 拒絕開啟，不冒險寫壞資料。
/// - PRAGMA user_version = 1 表示這個檔使用 schema_info 制度。
///
/// 時間格式：一律存 UTC，固定格式 yyyy-MM-ddTHH:mm:ss.fffZ（字串排序 = 時間排序，
/// SQLite 的 strftime 也讀得懂）；讀出來轉成本機時間給畫面用。
/// </summary>
public static class Db
{
    public const int FileFormat = 1;
    private const string TsFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    internal static SqliteConnection Open(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var db = new SqliteConnection($"Data Source={path}");
        db.Open();
        var file = Scalar(db, "PRAGMA user_version");
        if (file > FileFormat)
        {
            db.Dispose();
            throw new InvalidDataException(
                $"資料庫 {Path.GetFileName(path)} 是第 {file} 版檔案格式，比這版程式（第 {FileFormat} 版）新；請改用較新版程式（檔案未被修改）。");
        }
        Exec(db, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");   // 斷電時資料庫不會壞
        Exec(db, "CREATE TABLE IF NOT EXISTS schema_info (component TEXT PRIMARY KEY, version INTEGER NOT NULL, updated TEXT NOT NULL);");
        if (file < FileFormat) Exec(db, $"PRAGMA user_version = {FileFormat};");
        return db;
    }

    internal static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    /// <summary>元件目前的資料表版本（0 = 沒記錄，舊版程式建的或全新檔）。</summary>
    public static int Version(SqliteConnection db, string component)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT version FROM schema_info WHERE component = $c";
        cmd.Parameters.AddWithValue("$c", component);
        return cmd.ExecuteScalar() is long v ? (int)v : 0;
    }

    /// <summary>
    /// 依序執行升級步驟：steps[0] 把版本 0 → 1，steps[1] 把 1 → 2，以此類推。
    /// 版本 0 → 1 的步驟必須用 IF NOT EXISTS（相容沒有 schema_info 之前建的資料庫）。
    /// </summary>
    internal static void Migrate(SqliteConnection db, string component, params string[] steps)
    {
        int v = Version(db, component);
        if (v > steps.Length)
            throw new InvalidDataException(
                $"資料庫的 {component} 資料表是第 {v} 版，比這版程式（第 {steps.Length} 版）新；請改用較新版程式，或先備份後換新資料庫。");
        for (; v < steps.Length; v++)
        {
            using var tx = db.BeginTransaction();
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = steps[v];
                cmd.ExecuteNonQuery();
            }
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO schema_info(component, version, updated) VALUES ($c, $v, $t) "
                                + "ON CONFLICT(component) DO UPDATE SET version = $v, updated = $t";
                cmd.Parameters.AddWithValue("$c", component);
                cmd.Parameters.AddWithValue("$v", v + 1);
                cmd.Parameters.AddWithValue("$t", Ts(DateTime.UtcNow));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// 升級步驟用：把舊版存的時間欄位（本機時間 + 時區，例如 2026-12-15T09:00:00.0000000+08:00）
    /// 改成 UTC 固定格式。沒有時區的舊值當成本機時間；已經是 Z 結尾的不動。
    /// </summary>
    internal static string ToUtcSql(string table, params string[] columns)
        => string.Concat(columns.Select(c =>
            $"UPDATE OR REPLACE {table} SET {c} = CASE "
          + $"WHEN {c} IS NULL OR {c} LIKE '%Z' THEN {c} "
          + $"WHEN {c} GLOB '*[+-][0-9][0-9]:[0-9][0-9]' THEN strftime('%Y-%m-%dT%H:%M:%fZ', {c}) "
          + $"ELSE strftime('%Y-%m-%dT%H:%M:%fZ', {c}, 'utc') END;"));

    /// <summary>寫入資料庫的時間字串（UTC）。Kind 未指定的當成本機時間。</summary>
    public static string Ts(DateTime t)
        => (t.Kind == DateTimeKind.Utc ? t : t.ToUniversalTime()).ToString(TsFormat, CultureInfo.InvariantCulture);

    /// <summary>讀出資料庫的時間字串 → 本機時間（畫面、匯出用）。舊格式（含時區）也讀得懂。</summary>
    public static DateTime ParseTs(string s)
        => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal)
                   .ToLocalTime();
}
