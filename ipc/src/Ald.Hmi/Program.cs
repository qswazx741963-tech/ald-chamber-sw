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
        // AldChamber --upgrade-recipes 資料夾 → 把舊格式配方存成目前格式（原檔備份成 .bak，內容不變只換格式）
        i = Array.IndexOf(args, "--upgrade-recipes");
        if (i >= 0)
        {
            if (i + 1 >= args.Length) { Console.Error.WriteLine("用法：AldChamber --upgrade-recipes 配方資料夾"); Environment.Exit(2); }
            int n = 0;
            foreach (var f in Directory.GetFiles(args[i + 1], "*.json"))
            {
                var text = File.ReadAllText(f);
                int ver = Ald.Core.DataFormat.Check(text, Ald.Core.DataFormat.Recipe, f);
                if (ver >= Ald.Core.DataFormat.Recipe) continue;
                var r = Ald.Core.RecipeFile.Parse(text);
                File.Copy(f, f + $".v{ver}.bak", overwrite: true);
                Ald.Core.RecipeFile.Save(f, r);
                Console.WriteLine($"{Path.GetFileName(f)}：第 {ver} 版 → 第 {Ald.Core.DataFormat.Recipe} 版");
                n++;
            }
            Console.WriteLine($"共升級 {n} 個配方");
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
