using Avalonia;

namespace Ald.Hmi;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // AldChamber --hash-password 密碼 → 印出 config hmi.defaultAdminPasswordHash 用的字串（不開畫面）
        int i = Array.IndexOf(args, "--hash-password");
        if (i >= 0)
        {
            if (i + 1 >= args.Length) { Console.Error.WriteLine("用法：AldChamber --hash-password 密碼"); Environment.Exit(2); }
            Console.WriteLine(Ald.Data.UserStore.EncodeHash(args[i + 1]));
            return;
        }
        // AldChamber --service-code 金鑰 序號 [yyyy-MM-dd] → 印出當天原廠服務碼（設備商端用）
        i = Array.IndexOf(args, "--service-code");
        if (i >= 0)
        {
            if (i + 2 >= args.Length) { Console.Error.WriteLine("用法：AldChamber --service-code 金鑰 序號 [yyyy-MM-dd]"); Environment.Exit(2); }
            var day = i + 3 < args.Length ? DateOnly.Parse(args[i + 3]) : DateOnly.FromDateTime(DateTime.Now);
            Console.WriteLine($"{day:yyyy-MM-dd} {Ald.Core.ServiceCode.For(args[i + 1], args[i + 2], day)}");
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
