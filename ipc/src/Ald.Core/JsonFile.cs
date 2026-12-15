using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ald.Core;

/// <summary>
/// 小型狀態檔（中斷點、Chamber 維修、溫度組合）的讀寫：先寫暫存檔再取代（斷電不會留下半個檔），
/// 讀檔照 DataFormat 規則檢查版本。檔案壞掉回傳 null，由呼叫端決定怎麼提示。
/// </summary>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <exception cref="FormatException">檔案版本比程式新（不覆蓋）。</exception>
    public static T? Read<T>(string path, int version, string what) where T : class
    {
        if (!File.Exists(path)) return null;
        string json;
        try { json = File.ReadAllText(path); }
        catch (IOException) { return null; }
        if (string.IsNullOrWhiteSpace(json)) return null;
        DataFormat.Check(json, version, what);
        try { return JsonSerializer.Deserialize<T>(json, Options); }
        catch (JsonException) { return null; }
    }

    public static void Write<T>(string path, T data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null) Directory.CreateDirectory(dir);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(data, Options));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }
}
