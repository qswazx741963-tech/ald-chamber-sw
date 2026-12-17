using System.Security.Cryptography;
using Ald.Core;
using Microsoft.Data.Sqlite;

namespace Ald.Data;

/// <summary>
/// 使用者帳號（SQLite users 表）。密碼只存 PBKDF2-SHA256 雜湊 + 隨機 salt，不存明碼。
/// 第一次啟動沒有任何帳號時建立 admin，密碼 = config hmi.defaultAdminPasswordHash（出廠密碼，只存雜湊；空白 = admin），
/// 還沒改之前畫面會提醒。至少要留一個管理員。
/// 2026-12-15 帳號規則：密碼 8–64 字；同一帳號連錯 5 次鎖 15 分鐘（記在記憶體，重開程式解除）；
/// 「原廠服務」不建帳號（用當天服務碼，見 ServiceCode）。
/// </summary>
public sealed class UserStore : IDisposable
{
    public const string DefaultAdmin = "admin";
    /// <summary>原廠服務登入用的保留帳號（不存在資料庫，密碼 = 當天服務碼）。</summary>
    public const string ServiceAccount = "service";
    private const int Iterations = 100_000;
    public const int MinPassword = 8, MaxPassword = 64, MaxFailures = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (int Count, DateTime Until)> _fail = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>時間來源（測試用）。</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
    private readonly SqliteConnection _db;
    private readonly object _lock = new();
    private readonly (byte[] Salt, byte[] Hash, int Iter) _default;

    public sealed record User(string Name, UserRole Role, DateTime Created);

    /// <param name="defaultAdminHash">EncodeHash 格式；null / 空白 = 密碼 admin</param>
    public UserStore(string path, string? defaultAdminHash = null)
    {
        if (string.IsNullOrWhiteSpace(defaultAdminHash))
        {
            var (salt, hash) = Hash(DefaultAdmin);   // 沒設出廠密碼 = admin（只給開發 / 模擬，第一次登入後就要改）
            _default = (salt, hash, Iterations);
        }
        else _default = DecodeHash(defaultAdminHash);
        _db = Db.Open(path);
        Db.Migrate(_db, "users",
            """
            CREATE TABLE IF NOT EXISTS users (
                name TEXT PRIMARY KEY COLLATE NOCASE,
                role INTEGER NOT NULL,
                salt BLOB NOT NULL,
                hash BLOB NOT NULL,
                iter INTEGER NOT NULL,
                created TEXT NOT NULL);
            """,
            Db.ToUtcSql("users", "created"));
        if (List().Count == 0) Insert(DefaultAdmin, UserRole.Admin, _default.Salt, _default.Hash, _default.Iter);
    }

    /// <summary>admin 還是出廠密碼（要提醒改）：比對雜湊，不需要知道明碼。</summary>
    public bool DefaultPasswordInUse
    {
        get
        {
            lock (_lock)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT hash FROM users WHERE name = $n";
                cmd.Parameters.AddWithValue("$n", DefaultAdmin);
                return cmd.ExecuteScalar() is byte[] h && h.AsSpan().SequenceEqual(_default.Hash);
            }
        }
    }

    /// <summary>產生 config 用的雜湊字串：pbkdf2-sha256$次數$salt$hash（base64）。</summary>
    public static string EncodeHash(string password)
    {
        CheckPassword(password);
        var (salt, hash) = Hash(password);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static (byte[] Salt, byte[] Hash, int Iter) DecodeHash(string s)
    {
        var p = s.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], out var iter) || iter < 1000)
            throw new FormatException("出廠密碼雜湊格式錯誤（用 --hash-password 產生）");
        return (Convert.FromBase64String(p[2]), Convert.FromBase64String(p[3]), iter);
    }

    public IReadOnlyList<User> List()
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT name, role, created FROM users ORDER BY role DESC, name";
            using var r = cmd.ExecuteReader();
            var list = new List<User>();
            while (r.Read()) list.Add(new(r.GetString(0), (UserRole)r.GetInt32(1), Db.ParseTs(r.GetString(2))));
            return list;
        }
    }

    /// <summary>帳號密碼正確回傳等級，錯誤或鎖住中回傳 null（不分帳號不存在或密碼錯）。</summary>
    /// <param name="serviceCode">帳號 service 時用來驗證當天服務碼；null = 不開放原廠登入</param>
    public UserRole? Login(string name, string password, Func<string, bool>? serviceCode = null)
    {
        name = name.Trim();
        lock (_lock)
        {
            if (LockRemaining(name) is not null) return null;
            var role = string.Equals(name, ServiceAccount, StringComparison.OrdinalIgnoreCase)
                ? (serviceCode?.Invoke(password) == true ? UserRole.Service : null)
                : Check(name, password);
            if (role is null)
            {
                var c = _fail.TryGetValue(name, out var f) ? f.Count + 1 : 1;
                _fail[name] = c >= MaxFailures ? (0, Now() + LockTime) : (c, DateTime.MinValue);
            }
            else _fail.Remove(name);
            return role;
        }
    }

    /// <summary>帳號鎖住剩下的時間；沒鎖 = null。</summary>
    public TimeSpan? LockRemaining(string name)
    {
        lock (_lock)
        {
            if (!_fail.TryGetValue(name.Trim(), out var f) || f.Until == DateTime.MinValue) return null;
            var left = f.Until - Now();
            if (left > TimeSpan.Zero) return left;
            _fail.Remove(name.Trim());
            return null;
        }
    }

    /// <summary>目前連錯次數（給畫面提示「再錯 N 次會鎖住」）。</summary>
    public int Failures(string name)
    {
        lock (_lock) return _fail.TryGetValue(name.Trim(), out var f) ? f.Count : 0;
    }

    private UserRole? Check(string name, string password)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT role, salt, hash, iter FROM users WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var role = (UserRole)r.GetInt32(0);
        var salt = (byte[])r[1];
        var hash = (byte[])r[2];
        var test = Rfc2898DeriveBytes.Pbkdf2(password, salt, r.GetInt32(3), HashAlgorithmName.SHA256, hash.Length);
        return CryptographicOperations.FixedTimeEquals(test, hash) ? role : null;
    }

    public void Add(string name, UserRole role, string password)
    {
        name = CheckName(name);
        CheckPassword(password);
        CheckRole(role);
        lock (_lock)
        {
            if (Exists(name)) throw new ArgumentException($"帳號 {name} 已存在");
            var (salt, hash) = Hash(password);
            Insert(name, role, salt, hash, Iterations);
        }
    }

    private void Insert(string name, UserRole role, byte[] salt, byte[] hash, int iter)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO users(name, role, salt, hash, iter, created) VALUES ($n, $r, $s, $h, $i, $c)";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$r", (int)role);
            cmd.Parameters.AddWithValue("$s", salt);
            cmd.Parameters.AddWithValue("$h", hash);
            cmd.Parameters.AddWithValue("$i", iter);
            cmd.Parameters.AddWithValue("$c", Db.Ts(DateTime.Now));
            cmd.ExecuteNonQuery();
        }
    }

    public void SetPassword(string name, string password)
    {
        CheckPassword(password);
        var (salt, hash) = Hash(password);
        Update(name, "UPDATE users SET salt = $s, hash = $h, iter = $i WHERE name = $n",
            c => { c.Parameters.AddWithValue("$s", salt); c.Parameters.AddWithValue("$h", hash); c.Parameters.AddWithValue("$i", Iterations); });
    }

    public void SetRole(string name, UserRole role)
    {
        CheckRole(role);
        lock (_lock)
        {
            if (role != UserRole.Admin) KeepOneAdmin(name);
            Update(name, "UPDATE users SET role = $r WHERE name = $n", c => c.Parameters.AddWithValue("$r", (int)role));
        }
    }

    public void Delete(string name)
    {
        lock (_lock)
        {
            KeepOneAdmin(name);
            Update(name, "DELETE FROM users WHERE name = $n", _ => { });
        }
    }

    private void KeepOneAdmin(string name)
    {
        var admins = List().Where(u => u.Role == UserRole.Admin).ToList();
        if (admins.Count == 1 && string.Equals(admins[0].Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("至少要留一個管理員帳號");
    }

    private void Update(string name, string sql, Action<SqliteCommand> p)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$n", name.Trim());
            p(cmd);
            if (cmd.ExecuteNonQuery() == 0) throw new ArgumentException($"沒有帳號 {name}");
        }
    }

    private bool Exists(string name)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM users WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return (long)(cmd.ExecuteScalar() ?? 0L) > 0;
    }

    private static (byte[] Salt, byte[] Hash) Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return (salt, Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32));
    }

    private static string CheckName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 32) throw new ArgumentException("帳號 1–32 個字");
        if (string.Equals(name, ServiceAccount, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("service 是原廠服務保留帳號");
        return name;
    }

    private static void CheckRole(UserRole role)
    {
        if (role == UserRole.Viewer) throw new ArgumentException("帳號等級至少是操作員");
        if (role == UserRole.Service) throw new ArgumentException("原廠服務不建帳號（用當天服務碼登入）");
    }

    public static void CheckPassword(string pw)
    {
        if (pw.Length is < MinPassword or > MaxPassword) throw new ArgumentException($"密碼 {MinPassword}–{MaxPassword} 個字");
    }

    public void Dispose() => _db.Dispose();
}
