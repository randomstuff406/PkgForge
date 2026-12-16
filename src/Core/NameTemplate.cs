using System.Text;
using System.Text.RegularExpressions;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.Core;

/// <summary>
/// Expands naming templates such as "{title} [{title_id}] v{app_ver}" for output folders,
/// built packages and batch renaming.
/// </summary>
public static partial class NameTemplate
{
    public const string DefaultFolder = "{file_name}";
    public const string DefaultRename = "{title} [{title_id}] [{type}] v{app_ver}";

    /// <summary>Token name → description, for showing a legend in the UI.</summary>
    public static readonly IReadOnlyList<(string Token, string Description)> Tokens = new[]
    {
        ("{file_name}", "Source file name without .pkg"),
        ("{title}", "Title from param.sfo"),
        ("{title_id}", "Title ID, e.g. CUSA00001"),
        ("{content_id}", "Full content ID"),
        ("{region}", "Region from the content ID (US, EU, JP…)"),
        ("{type}", "Game, Update, DLC…"),
        ("{category}", "param.sfo CATEGORY (gd, gp, ac…)"),
        ("{app_ver}", "Application version (APP_VER, or VERSION when absent)"),
        ("{version}", "Master version (VERSION)"),
        ("{sys_ver}", "Required firmware"),
        ("{platform}", "PS4 or PS5"),
        ("{label}", "Last part of the content ID"),
    };

    public static readonly IReadOnlyList<string> Presets = new[]
    {
        "{file_name}",
        "{title} [{title_id}]",
        "{title} [{title_id}] [{type}] v{app_ver}",
        "{title_id} - {title} ({region}) v{app_ver}",
        "{content_id}",
        "{title_id}_{type}_v{app_ver}",
    };

    [GeneratedRegex(@"\{([a-z_]+)\}", RegexOptions.IgnoreCase)]
    private static partial Regex TokenRegex();

    /// <summary>Expands the template into a single safe file-system name (no directory separators).</summary>
    public static string Expand(string? template, PackageInfo info)
    {
        if (string.IsNullOrWhiteSpace(template)) template = DefaultFolder;
        string fileStem = Path.GetFileNameWithoutExtension(info.Path);
        string raw = TokenRegex().Replace(template, m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "file_name" => fileStem,
            "title" => info.Title,
            "title_id" => info.TitleId,
            "content_id" => info.ContentId,
            "region" => info.Region,
            "type" => info.KindName,
            "category" => info.Category,
            "app_ver" => info.AppVersion.Length > 0 ? info.AppVersion : info.Version,
            "version" => info.Version,
            "sys_ver" => info.SystemVersion,
            "platform" => info.Format == PackageFormat.Ps5 || info.TitleId.StartsWith("PPSA", StringComparison.OrdinalIgnoreCase) ? "PS5" : "PS4",
            "label" => info.ContentId.Length == 36 ? info.ContentId[20..] : "",
            _ => m.Value,
        });
        raw = CleanEmptyGroups(raw);
        string safe = PathSafety.SafeFileName(raw);
        // A template made only of tokens that are empty for this package falls back to the file name
        return safe == "_" || safe.Length == 0 ? PathSafety.SafeFileName(fileStem) : safe;
    }

    /// <summary>Removes leftovers such as "[]", "()" or a dangling "v" when a token expanded to nothing.</summary>
    private static string CleanEmptyGroups(string s)
    {
        var sb = new StringBuilder(s);
        sb.Replace("[]", "").Replace("()", "").Replace("{}", "");
        string r = Regex.Replace(sb.ToString(), @"\s+", " ");
        r = Regex.Replace(r, @"(?<=^|\s)v(?=\s|$)", "");
        r = Regex.Replace(r, @"\s+", " ");
        return r.Trim(' ', '-', '_');
    }
}
