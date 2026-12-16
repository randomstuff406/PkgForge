using System.Text.RegularExpressions;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.Core.Online;

/// <summary>Where a piece of online information came from. Always shown to the user.</summary>
public sealed record OnlineSource(string Name, string Url);

/// <summary>What is needed to look a title up online. Only these values ever leave the machine.</summary>
public sealed partial class OnlineQuery
{
    public string TitleId { get; init; } = "";
    public string ContentId { get; init; } = "";
    public bool IsPs5 { get; init; }
    /// <summary>PS5 only: the update address stored in the package's param.json.</summary>
    public string? VersionFileUri { get; init; }

    public string Region => Format.RegionFromContentId(ContentId);

    [GeneratedRegex(@"^[A-Z]{4}\d{5}$")]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"^[A-Z]{2}\d{4}-([A-Z]{4}\d{5})_00-[A-Z0-9]{16}$")]
    private static partial Regex ContentRegex();

    public static bool IsPs5TitleId(string titleId) =>
        titleId.StartsWith("PPS", StringComparison.OrdinalIgnoreCase)
        || titleId.StartsWith("ECAS", StringComparison.OrdinalIgnoreCase)
        || titleId.StartsWith("ELAS", StringComparison.OrdinalIgnoreCase)
        || titleId.StartsWith("ELJM", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses "CUSA00001", "CUSA00001_00" or a full content ID. Returns null for anything else.</summary>
    public static OnlineQuery? Parse(string text)
    {
        text = text.Trim().ToUpperInvariant();
        if (text.EndsWith("_00", StringComparison.Ordinal) && text.Length == 12) text = text[..9];
        if (TitleRegex().IsMatch(text))
            return new OnlineQuery { TitleId = text, IsPs5 = IsPs5TitleId(text) };
        var m = ContentRegex().Match(text);
        if (m.Success)
            return new OnlineQuery { TitleId = m.Groups[1].Value, ContentId = text, IsPs5 = IsPs5TitleId(m.Groups[1].Value) };
        return null;
    }

    public static OnlineQuery FromPackage(PackageInfo info)
    {
        string uri = info.SfoValue("versionFileUri").Trim();
        return new OnlineQuery
        {
            TitleId = info.TitleId.ToUpperInvariant(),
            ContentId = info.ContentId,
            IsPs5 = info.Format == PackageFormat.Ps5 || IsPs5TitleId(info.TitleId),
            VersionFileUri = uri.Length > 0 ? uri : null,
        };
    }

    public bool IsValid => TitleRegex().IsMatch(TitleId);
}

/// <summary>Public catalogue information about a title.</summary>
public sealed class TitleMetadata
{
    public bool Found { get; set; }
    public string TitleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Edition { get; set; } = "";
    public string ReleaseDate { get; set; } = "";
    public List<string> Genres { get; set; } = new();
    public string ContentId { get; set; } = "";
    public string Region { get; set; } = "";
    public string ConceptId { get; set; } = "";
    /// <summary>The same game's title IDs in other regions.</summary>
    public List<string> RelatedTitleIds { get; set; } = new();
    public string CoverUrl { get; set; } = "";
    public string BackgroundUrl { get; set; } = "";
    public string StoreUrl { get; set; } = "";
    public List<string> Notes { get; set; } = new();
    public List<OnlineSource> Sources { get; set; } = new();
}

/// <summary>One downloadable file of an update.</summary>
public sealed class UpdatePiece
{
    public string Url { get; set; } = "";
    public long Offset { get; set; }
    public long Size { get; set; }
    /// <summary>Hex hash of this piece as published by the server (SHA-1 or SHA-256 by length).</summary>
    public string Hash { get; set; } = "";
}

/// <summary>One official update package as published by Sony's update server.</summary>
public sealed class UpdatePackage
{
    public string Platform { get; set; } = "";
    public string TitleId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ContentId { get; set; } = "";
    public string Version { get; set; } = "";
    public long Size { get; set; }
    public string RequiredFirmware { get; set; } = "";
    public bool Mandatory { get; set; }
    /// <summary>e.g. "cumulative", or "optional pre-download".</summary>
    public string Kind { get; set; } = "";
    public string Digest { get; set; } = "";
    public string ManifestUrl { get; set; } = "";
    public string DeltaUrl { get; set; } = "";
    public List<UpdatePiece> Pieces { get; set; } = new();

    public string SuggestedFileName
    {
        get
        {
            if (Pieces.Count > 0)
            {
                // "…-A0136-V0100_0.pkg" → "…-A0136-V0100.pkg"
                string name = Path.GetFileName(new Uri(Pieces[0].Url).AbsolutePath);
                name = Regex.Replace(name, @"_(0|sc)\.pkg$", ".pkg", RegexOptions.IgnoreCase);
                if (name.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)) return PathSafety.SafeFileName(name, 180);
            }
            string id = ContentId.Length > 0 ? ContentId : TitleId;
            return PathSafety.SafeFileName($"{id}-v{Version}.pkg", 180);
        }
    }
}

public sealed class UpdateLookup
{
    public string TitleId { get; set; } = "";
    public string? Error { get; set; }
    public List<string> Notes { get; set; } = new();
    public List<UpdatePackage> Updates { get; set; } = new();
    public List<OnlineSource> Sources { get; set; } = new();
    /// <summary>Community page that archives older versions, to open in a browser.</summary>
    public string HistoryUrl { get; set; } = "";
}

public sealed record DownloadResult(bool Ok, string Message, string? Path);
