namespace PkgForge.Core.Online;

/// <summary>Whether a content source is run by Sony or by the community.</summary>
public enum SourceTag
{
    Official,
    Unofficial,
}

/// <summary>
/// One place the app is allowed to fetch content from. Every source carries a tag that is shown in
/// front of it, so an unofficial community archive is never mistaken for Sony's own servers.
/// </summary>
public sealed class ContentSource
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required SourceTag Tag { get; init; }
    public required string Description { get; init; }
    /// <summary>Domain suffixes this source covers, e.g. "playstation.net" or "orbispatches.com".</summary>
    public required IReadOnlyList<string> Domains { get; init; }
    public string? HomeUrl { get; init; }
    /// <summary>A search address template; "{0}" is replaced with the query. Opened in a browser.</summary>
    public string? SearchUrl { get; init; }
    public bool Enabled { get; set; } = true;

    public bool MatchesHost(string host) =>
        host.Length > 0
        && Domains.Any(d => host.Equals(d, StringComparison.OrdinalIgnoreCase)
                         || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));

    public string TagLabel => Tag == SourceTag.Official ? "official" : "unofficial";
}

/// <summary>
/// The hosts the app will contact: Sony's own servers plus a few community archives, each tagged.
/// Any other host is refused. The user can add more hosts in Settings.
/// </summary>
public static class SourceRegistry
{
    private static readonly List<ContentSource> s_sources = BuildDefaults();
    private static List<string> s_extraHosts = new();

    public static IReadOnlyList<ContentSource> Sources => s_sources;
    public static IReadOnlyList<string> ExtraHosts => s_extraHosts;

    /// <summary>Applies the user's settings: which sources are on, and any extra hosts they added.</summary>
    public static void Configure(IEnumerable<string>? extraHosts, IEnumerable<string>? disabledIds)
    {
        s_extraHosts = (extraHosts ?? Enumerable.Empty<string>())
            .Select(NormalizeHost).Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var disabled = new HashSet<string>(disabledIds ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var s in s_sources) s.Enabled = !disabled.Contains(s.Id);
    }

    public static void AddExtraHost(string host)
    {
        string h = NormalizeHost(host);
        if (h.Length > 0 && !s_extraHosts.Contains(h, StringComparer.OrdinalIgnoreCase)) s_extraHosts.Add(h);
    }

    public static bool RemoveExtraHost(string host)
    {
        string h = NormalizeHost(host);
        return s_extraHosts.RemoveAll(x => x.Equals(h, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    /// <summary>True when the app is allowed to contact this host.</summary>
    public static bool IsAllowed(string host) =>
        host.Length > 0
        && (s_sources.Any(s => s.Enabled && s.MatchesHost(host))
            || s_extraHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase)
                                  || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The built-in source a host belongs to, when it is one of them.</summary>
    public static ContentSource? ForHost(string host) =>
        s_sources.FirstOrDefault(s => s.Enabled && s.MatchesHost(host));

    /// <summary>Turns a search query into a source's search address, when it has one.</summary>
    public static string? SearchUrlFor(ContentSource source, string query) =>
        source.SearchUrl?.Replace("{0}", Uri.EscapeDataString(query.Trim()));

    private static string NormalizeHost(string host)
    {
        host = host.Trim();
        if (host.Length == 0) return "";
        if (host.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(host, UriKind.Absolute, out var u)) host = u.Host;
        else if (host.Contains('/', StringComparison.Ordinal)) host = host.Split('/')[0];
        return host.Trim('.').ToLowerInvariant();
    }

    private static List<ContentSource> BuildDefaults() => new()
    {
        new()
        {
            Id = "sony", Name = "Sony update servers", Tag = SourceTag.Official,
            Description = "Sony's own update, catalogue and title-database servers. The only official source.",
            Domains = new[] { "playstation.net", "playstation.com" },
            HomeUrl = "https://www.playstation.com",
        },
        new()
        {
            Id = "orbispatches", Name = "OrbisPatches", Tag = SourceTag.Unofficial,
            Description = "Community archive of every PS4 update version, including the ones Sony no longer lists. Sits behind a bot check; copy a link from it and paste it in.",
            Domains = new[] { "orbispatches.com" },
            HomeUrl = "https://orbispatches.com",
            SearchUrl = "https://orbispatches.com/search?q={0}",
        },
        new()
        {
            Id = "prosperopatches", Name = "ProsperoPatches", Tag = SourceTag.Unofficial,
            Description = "Community archive of every PS5 update version. Sits behind a bot check; copy a link from it and paste it in.",
            Domains = new[] { "prosperopatches.com" },
            HomeUrl = "https://prosperopatches.com",
            SearchUrl = "https://prosperopatches.com/search?q={0}",
        },
    };
}