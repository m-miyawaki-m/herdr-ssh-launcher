using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HerdrLauncher;

internal sealed record Settings(string Host, string Root)
{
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
}

/// <summary>A named connection tab: display name, SSH host alias and WSL search root.</summary>
internal sealed record Profile(string Name, string Host, string Root)
{
    internal const int MaxNameLength = 40;

    internal Settings Connection => new(Host, Root);

    internal string? ValidationError
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength || Name.Any(char.IsControl))
                return $"タブの表示名は {MaxNameLength} 文字以内で入力してください。";
            return Connection.ValidationError;
        }
    }
}

internal sealed record ProfileStore(Profile[] Profiles, int Selected)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static readonly ProfileStore Empty = new([], 0);

    internal int SelectedIndex => Profiles.Length == 0 ? -1 : Math.Clamp(Selected, 0, Profiles.Length - 1);

    internal Profile? Active => Profiles.Length == 0 ? null : Profiles[SelectedIndex];

    /// <summary>Replaces the profile at <paramref name="index"/>, or appends it, and selects it.</summary>
    internal ProfileStore Put(int index, Profile profile)
    {
        if (index < 0 || index > Profiles.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        Profile[] profiles = index == Profiles.Length ? [.. Profiles, profile] : Profiles.ToArray();
        profiles[index] = profile;
        return new ProfileStore(profiles, index);
    }

    internal ProfileStore Select(int index)
    {
        if (index < 0 || index >= Profiles.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        return this with { Selected = index };
    }

    internal static ProfileStore Load(string file)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Empty;
        }

        if (JsonNode.Parse(text) is not JsonObject document)
            throw new JsonException("設定ファイルの形式が不正です。");

        if (!document.ContainsKey("profiles"))
        {
            // The single-connection format before named tabs becomes the first tab.
            var legacy = document.Deserialize<Settings>(Json) ?? throw new JsonException("設定ファイルの形式が不正です。");
            var name = string.IsNullOrWhiteSpace(legacy.Host) ? "接続1" : legacy.Host;
            return new ProfileStore([new Profile(name, legacy.Host ?? "", legacy.Root ?? "")], 0);
        }

        var stored = document.Deserialize<ProfileStore>(Json);
        if (stored?.Profiles is null || stored.Profiles.Any(profile => profile is null))
            throw new JsonException("設定ファイルの接続タブの形式が不正です。");
        var profiles = stored.Profiles
            .Select(profile => new Profile(profile.Name ?? "", profile.Host ?? "", profile.Root ?? ""))
            .ToArray();
        return new ProfileStore(profiles, stored.Selected);
    }

    internal void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this with { Selected = SelectedIndex }, Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
