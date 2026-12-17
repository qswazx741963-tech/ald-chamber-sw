using Ald.Comm;
using Ald.Core;
using Ald.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Ald.Core.Tests;

/// <summary>
/// 50 年壽命審查（2026-12-15）的保護測試：資料格式版本、資料庫升級與 UTC 時間、分層不被破壞。
/// </summary>
public sealed class LongevityTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"ald-long-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _db, _db + "-wal", _db + "-shm" }) File.Delete(f);
    }

    // ---------- JSON 格式版本 ----------

    [Fact]
    public void DataFormat_NoField_IsVersion1()
        => Assert.Equal(1, DataFormat.Check("""{ "name": "x" }""", 2, "測試檔"));

    [Fact]
    public void DataFormat_NewerThanProgram_IsRejected()
    {
        var e = Assert.Throws<FormatException>(() => DataFormat.Check("""{ "schemaVersion": 3 }""", 2, "測試檔"));
        Assert.Contains("第 3 版", e.Message);
        Assert.Throws<FormatException>(() => DataFormat.Check("""{ "schemaVersion": "abc" }""", 2, "測試檔"));
    }

    [Fact]
    public void Recipe_SaveWritesCurrentVersion_LegacyUpgrades()
    {
        var legacy = """
            { "name": "舊配方", "ald": { "cycles": 5, "steps": [ { "label": "A", "valveMask": 1, "durationMs": 100 } ] } }
            """;
        var r = RecipeFile.Parse(legacy);
        Assert.Equal(DataFormat.Recipe, r.SchemaVersion);
        Assert.Single(r.AldSegments);
        var json = RecipeFile.ToJson(r);
        Assert.StartsWith($"{{\n  \"schemaVersion\": {DataFormat.Recipe},", json.Replace("\r", ""));
        Assert.Equal(json, RecipeFile.ToJson(RecipeFile.Parse(json)));
    }

    [Fact]
    public void Recipe_FromNewerProgram_IsRejected()
        => Assert.Throws<FormatException>(() => RecipeFile.Parse("""{ "schemaVersion": 99, "name": "未來" }"""));

    [Fact]
    public void MachineConfig_FromNewerProgram_IsRejected()
        => Assert.Throws<InvalidDataException>(() => MachineConfig.Parse("""{ "schemaVersion": 99 }"""));

    [Fact]
    public void RepoDataFiles_CarryCurrentVersion()
    {
        var root = RepoRoot();
        foreach (var f in Directory.GetFiles(Path.Combine(root, "recipes"), "*.json"))
            Assert.Equal(DataFormat.Recipe, DataFormat.Check(File.ReadAllText(f), DataFormat.Recipe, f));
        var cfg = Path.Combine(root, "ipc", "config", "machine.json");
        Assert.Equal(DataFormat.MachineConfig, DataFormat.Check(File.ReadAllText(cfg), DataFormat.MachineConfig, cfg));
    }

    // ---------- SQLite 版本與 UTC ----------

    [Fact]
    public void Ts_IsUtcFixedFormat_AndRoundTrips()
    {
        var local = new DateTime(2026, 12, 15, 9, 30, 15, 123, DateTimeKind.Local);
        var s = Db.Ts(local);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", s);
        Assert.Equal(local, Db.ParseTs(s));
        Assert.Equal(Db.Ts(local.ToUniversalTime()), s);
    }

    [Fact]
    public void OldDatabase_LocalTimes_AreConvertedToUtc()
    {
        // 模擬加入版本制度之前的資料庫：沒有 schema_info，時間是「本機時間 + 時區」
        var oldTime = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.FromHours(8));
        using (var c = new SqliteConnection($"Data Source={_db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE alarm (id INTEGER PRIMARY KEY AUTOINCREMENT, time TEXT NOT NULL, source TEXT NOT NULL,
                  level TEXT NOT NULL, message TEXT NOT NULL, code TEXT NOT NULL DEFAULT '', event TEXT NOT NULL DEFAULT '');
                INSERT INTO alarm(time, source, level, message) VALUES ($t, 'PM', 'Alarm', '舊資料');
                """;
            cmd.Parameters.AddWithValue("$t", oldTime.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using (var log = new AlarmLog(_db))
        {
            var row = Assert.Single(log.Recent());
            Assert.Equal(oldTime.LocalDateTime, row.Time);
            log.Add("PM", "Info", "新資料");
            Assert.Equal(2, log.Query(oldTime.LocalDateTime.AddMinutes(-1), DateTime.Now.AddMinutes(1)).Count);
        }
        SqliteConnection.ClearAllPools();

        using var raw = new SqliteConnection($"Data Source={_db}");
        raw.Open();
        Assert.Equal("2026-12-15T01:00:00.000Z", Scalar(raw, "SELECT time FROM alarm ORDER BY id LIMIT 1"));
        Assert.Equal(2L, Scalar(raw, "SELECT version FROM schema_info WHERE component = 'alarm'"));
        Assert.Equal((long)Db.FileFormat, Scalar(raw, "PRAGMA user_version"));
    }

    [Fact]
    public void Database_FromNewerProgram_IsRejected()
    {
        using (var log = new AlarmLog(_db)) { }
        SqliteConnection.ClearAllPools();
        using (var c = new SqliteConnection($"Data Source={_db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE schema_info SET version = 99 WHERE component = 'alarm'";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Assert.Throws<InvalidDataException>(() => new AlarmLog(_db));
    }

    [Fact]
    public void Database_WithNewerFileFormat_IsRejectedBeforeAnyChange()
    {
        using (var c = new SqliteConnection($"Data Source={_db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {Db.FileFormat + 1};";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Assert.Throws<InvalidDataException>(() => new AlarmLog(_db));
        SqliteConnection.ClearAllPools();
        using var raw = new SqliteConnection($"Data Source={_db}");
        raw.Open();
        Assert.Equal(0L, Scalar(raw, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'schema_info'"));
    }

    [Fact]
    public void AllStores_ShareOneFile_AndMigrateIndependently()
    {
        using (new AlarmLog(_db))
        using (new RunLog(_db))
        using (new TrendLog(_db, TimeSpan.FromSeconds(1)))
        using (new UserStore(_db))
        using (new MaintenanceStore(_db)) { }
        SqliteConnection.ClearAllPools();
        using var raw = new SqliteConnection($"Data Source={_db}");
        raw.Open();
        Assert.Equal(5L, Scalar(raw, "SELECT COUNT(*) FROM schema_info"));
        // 第二次開啟：版本已到位，不會重跑升級
        SqliteConnection.ClearAllPools();
        using (new AlarmLog(_db)) { }
    }

    // ---------- 分層：換人機框架不能動到核心 ----------

    [Fact]
    public void CoreLayers_DoNotDependOnUiFramework()
    {
        foreach (var asm in new[] { typeof(IMachine).Assembly, typeof(AlarmLog).Assembly, typeof(MainBoardLink).Assembly })
            Assert.DoesNotContain(asm.GetReferencedAssemblies(), a => a.Name!.StartsWith("Avalonia") || a.Name!.StartsWith("ScottPlot"));
        var core = typeof(IMachine).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain("Ald.Data", core);
        Assert.DoesNotContain("Ald.Comm", core);
        Assert.DoesNotContain("Ald.Hmi", core);
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "recipes"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("找不到 repo 根目錄");
    }
}
