using System.Text.Json;
using System.Text.RegularExpressions;

namespace HerdrLauncher;

internal sealed record Settings(string Host, string Root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string LocalFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HerdrSshLauncher", "settings.json");

    internal string? ValidationError
    {
        get
        {
            if (string.IsNullOrEmpty(Host) || !Regex.IsMatch(Host, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))
                return "Windows OpenSSH の Host 別名を入力してください。";
            if (string.IsNullOrEmpty(Root) || Root.Any(char.IsControl)
                || !(Root == "~" || Root.StartsWith("~/", StringComparison.Ordinal) || Root.StartsWith('/')))
                return "検索ルートは WSL の絶対パスか ~/ から始まるパスを入力してください。";
            return null;
        }
    }

    internal static Settings? Load(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(file), Json)
                ?? throw new JsonException("設定ファイルの形式が不正です。");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal void Save(string file)
    {
        if (ValidationError is { } problem)
            throw new ArgumentException(problem);

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
