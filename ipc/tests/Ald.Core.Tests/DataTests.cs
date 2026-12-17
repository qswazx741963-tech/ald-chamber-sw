using Ald.Core;
using Ald.Data;
using Xunit;

namespace Ald.Core.Tests;

public sealed class DataTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"ald-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _db, _db + "-wal", _db + "-shm" }) File.Delete(f);
    }

    [Fact]
    public void Access_Table()
    {
        Assert.True(Access.Can(UserRole.Viewer, Permission.Stop));                // 停機永遠能按
        Assert.False(Access.Can(UserRole.Viewer, Permission.Reset));
        Assert.True(Access.Can(UserRole.Operator, Permission.RunRecipe));
        Assert.False(Access.Can(UserRole.Operator, Permission.ManualControl));
        Assert.False(Access.Can(UserRole.Operator, Permission.EditRecipe));
        Assert.True(Access.Can(UserRole.Engineer, Permission.ManualControl));
        Assert.False(Access.Can(UserRole.Engineer, Permission.ManageUsers));
        Assert.All(Enum.GetValues<Permission>().Where(p => p != Permission.ServiceConfig), p => Assert.True(Access.Can(UserRole.Admin, p)));
    }

    [Fact]
    public void Users_DefaultAdmin_LoginAndChange()
    {
        using var u = new UserStore(_db);
        Assert.True(u.DefaultPasswordInUse);
        Assert.Equal(UserRole.Admin, u.Login("admin", "admin"));
        Assert.Equal(UserRole.Admin, u.Login(" ADMIN ", "admin"));   // 帳號不分大小寫、去空白
        Assert.Null(u.Login("admin", "wrong"));
        Assert.Null(u.Login("nobody", "admin"));

        u.SetPassword("admin", "s3cret-pw");
        Assert.False(u.DefaultPasswordInUse);
        Assert.Null(u.Login("admin", "admin"));
        Assert.Equal(UserRole.Admin, u.Login("admin", "s3cret-pw"));
    }

    [Fact]
    public void Users_FactoryPassword_FromConfigHash()
    {
        var hash = UserStore.EncodeHash("Factory#123");
        Assert.StartsWith("pbkdf2-sha256$100000$", hash);
        Assert.NotEqual(hash, UserStore.EncodeHash("Factory#123"));   // 每次 salt 不同
        using var u = new UserStore(_db, hash);
        Assert.Equal(UserRole.Admin, u.Login("admin", "Factory#123"));
        Assert.Null(u.Login("admin", "admin"));
        Assert.True(u.DefaultPasswordInUse);
        u.SetPassword("admin", "changed!!");
        Assert.False(u.DefaultPasswordInUse);
    }

    [Fact]
    public void RepoConfig_HasFactoryPasswordHash_NotPlainText()
    {
        var h = Repo.Config.Hmi;
        Assert.StartsWith("pbkdf2-sha256$", h.DefaultAdminPasswordHash);
        Assert.Equal(30, h.IdleLogoutMinutes);
        using var u = new UserStore(_db, h.DefaultAdminPasswordHash);
        Assert.Null(u.Login("admin", "admin"));
        Assert.True(u.DefaultPasswordInUse);
        Assert.Throws<FormatException>(() => new UserStore(_db + "2", "plain-text"));
    }

    [Fact]
    public void Users_AddRoleDelete_KeepsOneAdmin()
    {
        using (var u = new UserStore(_db))
        {
            u.Add("op1", UserRole.Operator, "12345678");
            u.Add("陳工程師", UserRole.Engineer, "abcdefgh");
            Assert.Throws<ArgumentException>(() => u.Add("OP1", UserRole.Operator, "12345678"));     // 重複
            Assert.Throws<ArgumentException>(() => u.Add("x", UserRole.Operator, "1234567"));        // 密碼少於 8 字
            Assert.Throws<ArgumentException>(() => u.Add("v", UserRole.Viewer, "12345678"));
            Assert.Throws<ArgumentException>(() => u.Add("svc", UserRole.Service, "12345678"));   // 原廠不建帳號
            Assert.Throws<ArgumentException>(() => u.SetRole("op1", UserRole.Service));
            Assert.Equal(UserRole.Engineer, u.Login("陳工程師", "abcdefgh"));

            Assert.Throws<InvalidOperationException>(() => u.Delete("admin"));                  // 唯一的管理員
            Assert.Throws<InvalidOperationException>(() => u.SetRole("admin", UserRole.Operator));
            u.SetRole("op1", UserRole.Admin);
            u.SetRole("admin", UserRole.Operator);                                               // 還有 op1 是管理員
            u.Delete("admin");
            Assert.Throws<ArgumentException>(() => u.Delete("admin"));
        }
        using (var u2 = new UserStore(_db))   // 重開不會再建 admin
        {
            Assert.Equal(new[] { "op1", "陳工程師" }, u2.List().Select(x => x.Name));
            Assert.Null(u2.Login("admin", "admin"));
        }
    }

    [Fact]
    public void Users_FiveFailures_Lock15Minutes()
    {
        using var u = new UserStore(_db);
        var now = new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc);
        u.Now = () => now;
        u.Add("op1", UserRole.Operator, "12345678");
        for (int k = 0; k < 4; k++) Assert.Null(u.Login("op1", "bad"));
        Assert.Equal(4, u.Failures("op1"));
        Assert.Equal(UserRole.Operator, u.Login("op1", "12345678"));   // 第 5 次前答對 → 歸零
        Assert.Equal(0, u.Failures("op1"));
        for (int k = 0; k < 5; k++) Assert.Null(u.Login("OP1", "bad"));
        Assert.NotNull(u.LockRemaining("op1"));
        Assert.Null(u.Login("op1", "12345678"));                       // 鎖住中，對的也不行
        now += TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1);
        Assert.Null(u.LockRemaining("op1"));
        Assert.Equal(UserRole.Operator, u.Login("op1", "12345678"));
    }

    [Fact]
    public void ServiceCode_DailyAndKeyed()
    {
        var d = new DateOnly(2026, 12, 15);
        var c = ServiceCode.For("k3y", "ALD-0002", d);
        Assert.Matches("^[0-9]{8}$", c);
        Assert.True(ServiceCode.Verify("k3y", "ald-0002", d, c));             // 序號不分大小寫
        Assert.False(ServiceCode.Verify("k3y", "ALD-0002", d.AddDays(1), c)); // 隔天失效
        Assert.False(ServiceCode.Verify("other", "ALD-0002", d, c));
        Assert.False(ServiceCode.Verify("k3y", "ALD-0003", d, c));
        Assert.False(ServiceCode.Verify("", "ALD-0002", d, c));               // 沒金鑰 = 停用
        Assert.Equal("", Repo.Config.Hmi.ServiceKey);                          // repo 不放金鑰

        using var u = new UserStore(_db);
        Assert.Equal(UserRole.Service, u.Login("Service", c, x => ServiceCode.Verify("k3y", "ALD-0002", d, x)));
        Assert.Null(u.Login("service", "00000000", x => ServiceCode.Verify("k3y", "ALD-0002", d, x)));
        Assert.Null(u.Login("service", c));                                     // 沒開放原廠登入
        Assert.Throws<ArgumentException>(() => u.Add("service", UserRole.Engineer, "12345678"));
    }

    [Fact]
    public void Access_FiveLevels()
    {
        Assert.True(Access.Can(UserRole.Operator, Permission.HeaterProfile));
        Assert.False(Access.Can(UserRole.Operator, Permission.EditHeaterProfile));
        Assert.True(Access.Can(UserRole.Operator, Permission.Recovery));
        Assert.False(Access.Can(UserRole.Operator, Permission.ResumeAld));
        Assert.True(Access.Can(UserRole.Engineer, Permission.ResumeAld));
        Assert.True(Access.Can(UserRole.Engineer, Permission.ChamberMaintenance));
        Assert.False(Access.Can(UserRole.Admin, Permission.ServiceConfig));    // 客戶管理員不能改互鎖類
        Assert.All(Enum.GetValues<Permission>(), p => Assert.True(Access.Can(UserRole.Service, p)));
        Assert.False(ControlModes.Allowed(ControlMode.Online, Permission.HeaterProfile));
        Assert.True(ControlModes.Allowed(ControlMode.Online, Permission.Recovery));    // 一鍵復原 ONLINE 也能用
    }

    [Fact]
    public void Trend_QueryMany_Downsamples_AndExportsCsv()
    {
        using var t = new TrendLog(_db, TimeSpan.Zero);
        var t0 = new DateTime(2026, 11, 11, 14, 0, 0, DateTimeKind.Local);
        for (int i = 0; i < 100; i++)
        {
            var temp = Enumerable.Repeat(double.NaN, 16).ToArray();
            temp[6] = 25 + i;
            Assert.True(t.Add(new MachineSnapshot { Connected = true, Time = t0.AddSeconds(i), ChamberPressureTorr = 760.0 / (i + 1), TempC = temp }));
        }
        Assert.False(t.Add(new MachineSnapshot { Connected = false, Time = t0.AddSeconds(200) }));   // 沒連線不記

        var (time, d) = t.QueryMany(new[] { "pm_torr", "t07", "t01" }, t0, t0.AddSeconds(99));
        Assert.Equal(100, time.Length);
        Assert.Equal(760, d["pm_torr"][0]);
        Assert.Equal(124, d["t07"][99]);
        Assert.True(double.IsNaN(d["t01"][5]));

        var (ts, ds) = t.QueryMany(new[] { "t07" }, t0, t0.AddSeconds(99), maxPoints: 10);
        Assert.Equal(10, ts.Length);
        Assert.Equal(new double[] { 25, 35, 45, 55, 65, 75, 85, 95, 105, 115 }, ds["t07"]);
        Assert.Throws<ArgumentException>(() => t.QueryMany(new[] { "t07; DROP TABLE trend" }, t0, t0));

        var csv = _db + ".csv";
        try
        {
            Assert.Equal(100, t.ExportCsv(csv, t0, t0.AddSeconds(99)));
            var lines = File.ReadAllLines(csv);
            Assert.Equal(101, lines.Length);
            Assert.StartsWith("time,pm_torr,", lines[0].TrimStart('﻿'));
            Assert.StartsWith("2026-11-11 14:00:00.000,760,", lines[1]);
        }
        finally { File.Delete(csv); }
    }

    [Fact]
    public void AlarmLog_Query_FilterAndCsv()
    {
        using var a = new AlarmLog(_db);
        var t0 = new DateTime(2026, 11, 11, 8, 0, 0, DateTimeKind.Local);
        a.Add("真空", "Alarm", "Dry pump 警報", "DRYPUMP", "RAISE", t0);
        a.Add("真空", "Alarm", "Dry pump 警報", "DRYPUMP", "CLEAR", t0.AddMinutes(1));
        a.Add("操作", "Info", "配方 \"50%_test\", 開始", evt: "OPERATOR", time: t0.AddMinutes(2));
        a.Add("加熱", "Warning", "溫度未到", time: t0.AddDays(2));

        Assert.Equal(3, a.Query(t0, t0.AddHours(1)).Count);
        Assert.Equal("配方 \"50%_test\", 開始", a.Query(t0, t0.AddHours(1))[0].Message);   // 新的在前
        Assert.Equal(2, a.Query(t0, t0.AddHours(1), level: "Alarm").Count);
        Assert.Equal(2, a.Query(t0, t0.AddDays(3), keyword: "dry PUMP").Count);              // 不分大小寫
        Assert.Single(a.Query(t0, t0.AddDays(3), keyword: "50%_"));                          // % _ 當一般字
        Assert.Empty(a.Query(t0, t0.AddDays(3), keyword: "5%t"));
        Assert.Single(a.Query(t0, t0.AddDays(3), keyword: "真空", level: "Alarm", limit: 1));

        var csv = _db + ".csv";
        try
        {
            Assert.Equal(3, a.ExportCsv(csv, t0, t0.AddHours(1)));
            var lines = File.ReadAllLines(csv);
            Assert.Equal("time,event,level,source,message,code", lines[0].TrimStart('\uFEFF'));
            Assert.StartsWith("2026-11-11 08:00:00.000,RAISE,Alarm,真空,", lines[1]);           // 舊的在前
            Assert.Equal("2026-11-11 08:02:00.000,OPERATOR,Info,操作,\"配方 \"\"50%_test\"\", 開始\",", lines[3]);
        }
        finally { File.Delete(csv); }
    }

    [Fact]
    public void RunLog_StartEnd_Query_Interrupted_Csv()
    {
        var t0 = new DateTime(2026, 11, 11, 9, 0, 0, DateTimeKind.Local);
        var r = new LegacyRecipe { Name = "Al2O3 100c", Ald = new AldRecipe { Cycles = 100 } };
        long a, b, c;
        using (var log = new RunLog(_db))
        {
            a = log.Start("自動跑片", " W01 ", r, "op1", time: t0);
            log.End(a, "Done", "", t0.AddMinutes(12));
            b = log.Start("批次", "W02", r, "op1", "B20261111-0912", t0.AddMinutes(13));
            log.End(b, "Failed", "ALD 中斷在 cycle 40/100", t0.AddMinutes(20));
            c = log.Start("批次", "W03", r, "op1", "B20261111-0912", t0.AddMinutes(21));   // 斷電，沒有 End
        }
        using var log2 = new RunLog(_db);
        Assert.Equal(1, log2.CloseDangling(t0.AddHours(1)));
        Assert.Equal(0, log2.CloseDangling());

        var all = log2.Query(t0, t0.AddHours(2));
        Assert.Equal(new[] { c, b, a }, all.Select(x => x.Id));
        Assert.Equal(RunLog.Interrupted, all[0].Result);
        Assert.Equal("W01", all[2].WaferId);
        Assert.Equal(TimeSpan.FromMinutes(12), all[2].Duration);
        Assert.Equal(100, RecipeFile.Parse(all[2].RecipeJson).AldSegments.First().Cycles);              // 配方整份留存

        Assert.Equal(2, log2.Query(t0, t0.AddHours(2), keyword: "b20261111").Count);
        Assert.Single(log2.Query(t0, t0.AddHours(2), keyword: "cycle 40"));
        Assert.Single(log2.Query(t0, t0.AddHours(2), result: "Failed"));
        Assert.Empty(log2.Query(t0.AddHours(1), t0.AddHours(2)));

        var csv = _db + ".runs.csv";
        try
        {
            Assert.Equal(3, log2.ExportCsv(csv, t0, t0.AddHours(2)));
            var lines = File.ReadAllLines(csv);
            Assert.Equal("id,start,end,duration_s,kind,wafer_id,recipe,batch,result,message,user", lines[0].TrimStart('\uFEFF'));
            Assert.Equal($"{a},2026-11-11 09:00:00,2026-11-11 09:12:00,720,自動跑片,W01,Al2O3 100c,,Done,,op1", lines[1]);
        }
        finally { File.Delete(csv); }
    }
}
