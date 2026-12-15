using System.Security.Cryptography;
using System.Text;

namespace Ald.Core;

/// <summary>
/// 原廠服務當天服務碼（2026-12-15 定案）：設備商用「機台序號 + 日期（機台當地日期）」算出 8 位數字，只當天有效。
/// 客戶不建原廠帳號，也不能自己改互鎖類參數。金鑰空白 = 停用原廠服務登入。
/// 設備商端用同一個函式（或 <c>AldChamber --service-code 序號 日期</c>）算碼給現場人員。
/// </summary>
public static class ServiceCode
{
    public static string For(string key, string serial, DateOnly day)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("沒有設定原廠服務碼金鑰");
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes($"{serial.Trim().ToUpperInvariant()}|{day:yyyyMMdd}"));
        var n = BitConverter.ToUInt64(mac, 0) % 100_000_000UL;
        return n.ToString("D8");
    }

    /// <summary>驗證輸入的服務碼（只接受今天的）。金鑰空白一律失敗。</summary>
    public static bool Verify(string key, string serial, DateOnly today, string code)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(code)) return false;
        var want = Encoding.ASCII.GetBytes(For(key, serial, today));
        var got = Encoding.ASCII.GetBytes(code.Trim());
        return CryptographicOperations.FixedTimeEquals(want, got);
    }
}
