using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PkgForge.Core.Extract;
using PkgForge.Core.Util;

namespace PkgForge.Core.Online;

/// <summary>
/// Talks to Sony's public update and catalogue servers. Nothing is sent except the title ID (or the
/// address being fetched); there is no account, cookie or identifier involved.
///
/// Endpoints and their URL schemes follow long-published open-source implementations
/// (e.g. andshrew/PS4-Updates-Python, andshrew/PS5-Updates-Python, knutwurst/ps5-patchdl).
/// </summary>
public sealed class OnlineClient : IDisposable
{
    // URL-derivation keys for Sony's title-update and title-metadata paths, as published in the
    // open-source projects named above. They only form a URL path; they decrypt nothing.
    private static readonly byte[] Ps4UpdateKey = Convert.FromHexString("AD62E37F905E06BC19593142281C112CEC0E7EC3E97EFDCAEFCDBAAFA6378D84");
    private static readonly byte[] TmdbKey = Convert.FromHexString("F5DE66D2680E255B2DF79E74F890EBF349262F618BCAE2A9ACCDEE5156CE8DF2CDF2D48C71173CDC2594465B87405D197CF1AED3B7E9671EEB56CA6753C2E6B0");

    /// <summary>SHA-256 fingerprint of "SCEI DNAS Root 05", the private root Sony's update hosts chain to.</summary>
    private const string SonyRootSha256 = "51D5A7833F67F1D1C6212F75997E4B83DADA0F7910BA4B5A3FA4E9B7B9BC827C";

    private readonly HttpClient _http;
    private readonly HttpClient _download;

    public OnlineClient()
    {
        _http = Create(TimeSpan.FromSeconds(30));
        _download = Create(Timeout.InfiniteTimeSpan);
    }

    private static HttpClient Create(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = ValidateCertificate;
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PkgForge/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    public void Dispose()
    {
        _http.Dispose();
        _download.Dispose();
    }

    // ------------------------------------------------------------------ hosts and TLS

    /// <summary>True for hosts operated by Sony's PlayStation network.</summary>
    public static bool IsSonyHost(string host) =>
        host.EndsWith(".playstation.net", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".playstation.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for any host the app may contact: Sony's servers plus the community sources.</summary>
    public static bool IsAllowedHost(string host) => SourceRegistry.IsAllowed(host);

    private static Uri RequireAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Not a web address: " + url);
        if (!SourceRegistry.IsAllowed(uri.Host))
            throw new InvalidOperationException($"Only addresses on the allowed hosts are accepted; \"{uri.Host}\" is not one. Allowed: Sony's servers and the community sources in Settings → Sources.");
        return uri;
    }

    /// <summary>
    /// Normal certificate validation, plus one exception: Sony's download hosts use a private root.
    /// For those hosts only, the chain is accepted when it really ends in that pinned root.
    /// </summary>
    private static bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate == null || chain == null) return false;
        string host = sender is SslStream ssl ? ssl.TargetHostName : "";
        if (!host.EndsWith(".dl.playstation.net", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var leaf = new X509Certificate2(certificate);
            X509Certificate2? root = null;
            foreach (var element in chain.ChainElements)
            {
                if (string.Equals(element.Certificate.GetCertHashString(HashAlgorithmName.SHA256), SonyRootSha256, StringComparison.OrdinalIgnoreCase))
                {
                    root = element.Certificate;
                    break;
                }
            }
            if (root == null) return false;
            using var pinned = new X509Chain();
            pinned.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            pinned.ChainPolicy.CustomTrustStore.Add(root);
            foreach (var element in chain.ChainElements) pinned.ChainPolicy.ExtraStore.Add(element.Certificate);
            pinned.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (!pinned.Build(leaf)) return false;
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            {
                // These certificates carry the host only in the subject common name
                string cn = leaf.GetNameInfo(X509NameType.SimpleName, false) ?? "";
                if (!HostMatches(cn, host)) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HostMatches(string pattern, string host)
    {
        if (string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase)) return true;
        if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return false;
        int dot = host.IndexOf('.');
        return dot > 0 && string.Equals(host[(dot + 1)..], pattern[2..], StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> GetAsync(string url, CancellationToken ct, int maxBytes = 32 << 20)
    {
        var uri = RequireAllowed(url);
        // Follow a few redirects by hand so every hop is checked to be a Sony host
        for (int hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                uri = RequireAllowed(new Uri(uri, location).ToString());
                continue;
            }
            if (!response.IsSuccessStatusCode) return (response.StatusCode, Array.Empty<byte>());
            if (response.Content.Headers.ContentLength > maxBytes)
                throw new InvalidOperationException("The server's answer is unexpectedly large.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buffer, 0, n);
                if (ms.Length > maxBytes) throw new InvalidOperationException("The server's answer is unexpectedly large.");
            }
            return (response.StatusCode, ms.ToArray());
        }
        throw new InvalidOperationException("Too many redirects.");
    }

    /// <summary>Downloads a small file such as a cover image from a Sony host.</summary>
    public async Task<byte[]?> GetImageAsync(string url, CancellationToken ct = default)
    {
        try
        {
            var (status, body) = await GetAsync(url, ct, 24 << 20).ConfigureAwait(false);
            return status == HttpStatusCode.OK && body.Length > 0 ? body : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    // ------------------------------------------------------------------ URLs

    public static string Ps4UpdateXmlUrl(string titleId)
    {
        using var hmac = new HMACSHA256(Ps4UpdateKey);
        string hash = Convert.ToHexString(hmac.ComputeHash(Encoding.ASCII.GetBytes("np_" + titleId))).ToLowerInvariant();
        return $"http://gs-sec.ww.np.dl.playstation.net/plo/np/{titleId}/{hash}/{titleId}-ver.xml";
    }

    public static string TmdbUrl(string titleId)
    {
        string np = titleId + "_00";
        using var hmac = new HMACSHA1(TmdbKey);
        string hash = Convert.ToHexString(hmac.ComputeHash(Encoding.ASCII.GetBytes(np)));
        return $"https://tmdb.np.dl.playstation.net/tmdb2/{np}_{hash}/{np}.json";
    }

    public static string CatalogUrl(string titleId, string region)
    {
        var (country, language) = Locale(region);
        return $"https://m.np.playstation.com/api/catalog/v2/titles/{titleId}_00/concepts?age=99&country={country}&language={language}";
    }

    /// <summary>The community page that archives every version of a title's updates.</summary>
    public static string HistoryPageUrl(string titleId, bool ps5) =>
        (ps5 ? "https://prosperopatches.com/" : "https://orbispatches.com/") + titleId;

    private static (string Country, string Language) Locale(string region) => region switch
    {
        "EU" => ("GB", "en-GB"),
        "JP" => ("JP", "ja-JP"),
        "ASIA" => ("HK", "en-HK"),
        "KR" => ("KR", "ko-KR"),
        _ => ("US", "en-US"),
    };

    // ------------------------------------------------------------------ title metadata

    public async Task<TitleMetadata> GetTitleMetadataAsync(OnlineQuery q, CancellationToken ct = default)
    {
        var meta = new TitleMetadata { TitleId = q.TitleId, ContentId = q.ContentId, Region = q.Region, Platform = q.IsPs5 ? "PS5" : "PS4" };
        if (!q.IsValid) { meta.Notes.Add("Not a valid title ID."); return meta; }

        if (!q.IsPs5)
        {
            string url = TmdbUrl(q.TitleId);
            try
            {
                var (status, body) = await GetAsync(url, ct).ConfigureAwait(false);
                if (status == HttpStatusCode.OK) ParseTmdb(meta, body, url);
                else if (status is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
                    meta.Notes.Add($"Sony title database answered {(int)status}.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { meta.Notes.Add("Sony title database: " + e.Message); }
        }

        string catalog = CatalogUrl(q.TitleId, q.Region);
        try
        {
            var (status, body) = await GetAsync(catalog, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.OK) ParseCatalog(meta, body, catalog);
            else meta.Notes.Add($"PlayStation catalogue answered {(int)status}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { meta.Notes.Add("PlayStation catalogue: " + e.Message); }

        if (meta.Region.Length == 0 && meta.ContentId.Length > 0) meta.Region = Format.RegionFromContentId(meta.ContentId);
        if (!meta.Found && meta.Notes.Count == 0) meta.Notes.Add("This title is not listed in Sony's public catalogue.");
        return meta;
    }

    private static void ParseTmdb(TitleMetadata meta, byte[] body, string url)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        if (root.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
        {
            string? fallback = null;
            foreach (var n in names.EnumerateArray())
            {
                string name = Str(n, "name");
                if (name.Length == 0) continue;
                fallback ??= name;
                // The entry without a language is the default name
                if (!n.TryGetProperty("lang", out _)) { meta.Name = name; break; }
            }
            if (meta.Name.Length == 0 && fallback != null) meta.Name = fallback;
        }
        if (root.TryGetProperty("icons", out var icons) && icons.ValueKind == JsonValueKind.Array)
            foreach (var i in icons.EnumerateArray())
            {
                string icon = Str(i, "icon");
                if (icon.Length > 0) { meta.CoverUrl = Https(icon); break; }
            }
        string bg = Str(root, "backgroundImage");
        if (bg.Length > 0) meta.BackgroundUrl = Https(bg);
        string cid = Str(root, "contentId");
        if (cid.Length > 0 && meta.ContentId.Length == 0) meta.ContentId = cid;
        var extras = new List<string>();
        if (root.TryGetProperty("neoEnable", out var neo) && neo.ValueKind == JsonValueKind.Number && neo.GetInt32() == 1) extras.Add("PS4 Pro enhanced");
        if (root.TryGetProperty("psVr", out var vr) && vr.ValueKind == JsonValueKind.Number && vr.GetInt32() > 0) extras.Add("PlayStation VR");
        if (extras.Count > 0) meta.Notes.Add(string.Join(", ", extras));
        meta.Found = meta.Name.Length > 0;
        meta.Sources.Add(new OnlineSource("Sony title database (TMDB2)", url));
    }

    private static void ParseCatalog(TitleMetadata meta, byte[] body, string url)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return;
        var c = doc.RootElement[0];
        if (c.ValueKind != JsonValueKind.Object || c.TryGetProperty("errorCode", out _)) return;

        string name = Str(c, "name");
        if (name.Length > 0) meta.Name = name;
        string publisher = Str(c, "publisherName");
        if (publisher.Length > 0) meta.Publisher = publisher;
        if (c.TryGetProperty("id", out var id)) meta.ConceptId = id.ToString();
        if (c.TryGetProperty("titleIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            meta.RelatedTitleIds = ids.EnumerateArray().Select(x => (x.GetString() ?? "").Replace("_00", ""))
                .Where(x => x.Length > 0 && !string.Equals(x, meta.TitleId, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (c.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
            meta.Genres = genres.EnumerateArray()
                .Select(g => g.ValueKind == JsonValueKind.String ? g.GetString() ?? "" : Str(g, "name"))
                .Where(g => g.Length > 0).Select(Pretty).Distinct().ToList();

        string cover = "", hero = "";
        if (c.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object
            && media.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            var byType = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var img in images.EnumerateArray())
            {
                string type = Str(img, "type"), u = Str(img, "url");
                if (type.Length > 0 && u.Length > 0 && !byType.ContainsKey(type)) byType[type] = u;
            }
            foreach (string t in new[] { "MASTER", "GAMEHUB_COVER_ART", "PORTRAIT_BANNER", "FOUR_BY_THREE_BANNER" })
                if (byType.TryGetValue(t, out var u)) { cover = u; break; }
            foreach (string t in new[] { "GAMEHUB_COVER_ART", "BACKGROUND_LAYER_ART", "HERO_CHARACTER", "FOUR_BY_THREE_BANNER", "SCREENSHOT" })
                if (byType.TryGetValue(t, out var u) && u != cover) { hero = u; break; }
        }
        if (cover.Length > 0) meta.CoverUrl = Https(cover);
        if (hero.Length > 0) meta.BackgroundUrl = Https(hero);

        if (c.TryGetProperty("defaultProduct", out var product) && product.ValueKind == JsonValueKind.Object)
        {
            if (product.TryGetProperty("edition", out var edition) && edition.ValueKind == JsonValueKind.Object)
                meta.Edition = Str(edition, "name");
            string release = Str(product, "releaseDate");
            if (release.Length >= 10) meta.ReleaseDate = release[..10];
            string productId = Str(product, "id");
            if (productId.Length > 0)
            {
                if (meta.ContentId.Length == 0) meta.ContentId = productId;
                var (country, language) = Locale(meta.Region);
                meta.StoreUrl = $"https://store.playstation.com/{language.ToLowerInvariant()}/product/{productId}";
                _ = country;
            }
            if (product.TryGetProperty("targetPlatforms", out var platforms) && platforms.ValueKind == JsonValueKind.Array)
            {
                var list = platforms.EnumerateArray().Select(p => p.GetString() ?? "").Where(p => p.Length > 0).ToList();
                if (list.Count > 0) meta.Platform = string.Join(" / ", list);
            }
        }
        meta.Found = meta.Found || meta.Name.Length > 0;
        meta.Sources.Add(new OnlineSource("PlayStation catalogue", url));
    }

    private static string Pretty(string s) =>
        s.Length > 1 && s.All(ch => char.IsUpper(ch) || ch == '_') ? char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant().Replace('_', ' ') : s;

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>Image hosts serve the same file over HTTPS with a public certificate; prefer that.</summary>
    private static string Https(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out var u)
            && (u.Host.StartsWith("gs2-sec.", StringComparison.OrdinalIgnoreCase) || u.Host.StartsWith("image.api.", StringComparison.OrdinalIgnoreCase))
            ? "https://" + url[7..] : url;

    // ------------------------------------------------------------------ updates

    /// <summary>Asks Sony's update server for the current official update of a title.</summary>
    public async Task<UpdateLookup> GetUpdatesAsync(OnlineQuery q, CancellationToken ct = default)
    {
        var result = new UpdateLookup { TitleId = q.TitleId };
        if (!q.IsValid) { result.Error = "Not a valid title ID."; return result; }
        result.HistoryUrl = HistoryPageUrl(q.TitleId, q.IsPs5);
        result.Notes.Add("Sony only publishes the newest update. For older versions, open the community archive (OrbisPatches / ProsperoPatches) in your browser; a version XML or manifest link copied from there can be pasted here.");

        if (q.IsPs5)
        {
            if (string.IsNullOrEmpty(q.VersionFileUri))
            {
                result.Error = "A PS5 update address cannot be worked out from the title ID alone. Open a PS5 package of this title (the address is stored inside it), or paste a version XML / manifest link.";
                return result;
            }
            return await FromXmlAsync(q.VersionFileUri, result, ct).ConfigureAwait(false);
        }
        return await FromXmlAsync(Ps4UpdateXmlUrl(q.TitleId), result, ct).ConfigureAwait(false);
    }

    /// <summary>Reads update information from a pasted link: a version XML, a manifest JSON or a .pkg address.</summary>
    public async Task<UpdateLookup> GetUpdatesFromLinkAsync(string url, CancellationToken ct = default)
    {
        var result = new UpdateLookup();
        Uri uri;
        try { uri = RequireAllowed(url.Trim()); }
        catch (Exception e) { result.Error = e.Message; return result; }
        string path = uri.AbsolutePath;
        var idMatch = Regex.Match(path, @"([A-Z]{4}\d{5})");
        if (idMatch.Success)
        {
            result.TitleId = idMatch.Groups[1].Value;
            result.HistoryUrl = HistoryPageUrl(result.TitleId, OnlineQuery.IsPs5TitleId(result.TitleId));
        }
        try
        {
            if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                return await FromXmlAsync(uri.ToString(), result, ct).ConfigureAwait(false);
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var update = new UpdatePackage { TitleId = result.TitleId, ManifestUrl = uri.ToString(), Platform = OnlineQuery.IsPs5TitleId(result.TitleId) ? "PS5" : "PS4" };
                NameFromFile(update, path);
                await LoadManifestAsync(update, result, ct).ConfigureAwait(false);
                result.Updates.Add(update);
                return result;
            }
            if (path.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase))
            {
                var update = new UpdatePackage { TitleId = result.TitleId, Platform = OnlineQuery.IsPs5TitleId(result.TitleId) ? "PS5" : "PS4" };
                NameFromFile(update, path);
                long size = await HeadSizeAsync(uri, ct).ConfigureAwait(false);
                update.Size = size;
                update.Pieces.Add(new UpdatePiece { Url = uri.ToString(), Size = size });
                result.Updates.Add(update);
                result.Sources.Add(new OnlineSource("Direct package link", uri.ToString()));
                result.Notes.Add("A direct link has no published hash, so the download is checked with the package's own digests instead.");
                return result;
            }
            result.Error = "The link must end in .xml (version file), .json (manifest) or .pkg.";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { result.Error = e.Message; }
        return result;
    }

    private static void NameFromFile(UpdatePackage update, string path)
    {
        string file = Path.GetFileNameWithoutExtension(path);
        var m = Regex.Match(file, @"^([A-Z]{2}\d{4}-[A-Z]{4}\d{5}_00-[A-Z0-9]{16})(?:-A(\d{2})(\d{2})-V\d{4})?");
        if (!m.Success) return;
        update.ContentId = m.Groups[1].Value;
        if (m.Groups[2].Success) update.Version = $"{m.Groups[2].Value}.{m.Groups[3].Value}";
    }

    private async Task<UpdateLookup> FromXmlAsync(string url, UpdateLookup result, CancellationToken ct)
    {
        try
        {
            var (status, body) = await GetAsync(url, ct).ConfigureAwait(false);
            if (status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                result.Notes.Insert(0, status == HttpStatusCode.NotFound
                    ? "Sony's update server lists no update for this title (it has none, or the title ID is unknown)."
                    : "Sony's update server refused this address (it may have expired or be mistyped).");
                result.Sources.Add(new OnlineSource("Sony update server", url));
                return result;
            }
            if (status != HttpStatusCode.OK) { result.Error = $"Sony's update server answered {(int)status}."; return result; }

            var doc = XDocument.Parse(Encoding.UTF8.GetString(body).TrimStart('﻿'));
            var root = doc.Root ?? throw new InvalidDataException("Empty answer.");
            result.Sources.Add(new OnlineSource("Sony update server (version file)", url));
            if (root.Name.LocalName == "titlepatch") ParsePs4Xml(root, result);
            else if (root.Name.LocalName == "title_patch") ParsePs5Xml(root, result);
            else throw new InvalidDataException($"Unexpected answer (<{root.Name.LocalName}>).");

            foreach (var update in result.Updates.Where(u => u.ManifestUrl.Length > 0))
            {
                try { await LoadManifestAsync(update, result, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { result.Notes.Add($"The file list for version {update.Version} could not be read: {e.Message}"); }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            result.Error = "Could not reach Sony's update server: " + e.Message;
        }
        return result;
    }

    private static void ParsePs4Xml(XElement root, UpdateLookup result)
    {
        string titleId = (string?)root.Attribute("titleid") ?? result.TitleId;
        if (result.TitleId.Length == 0) result.TitleId = titleId;
        foreach (var tag in root.Elements("tag"))
        {
            bool mandatory = string.Equals((string?)tag.Attribute("mandatory"), "true", StringComparison.OrdinalIgnoreCase);
            foreach (var p in tag.Elements("package"))
            {
                var update = new UpdatePackage
                {
                    Platform = "PS4",
                    TitleId = titleId,
                    Version = (string?)p.Attribute("version") ?? "",
                    Size = long.TryParse((string?)p.Attribute("size"), out long size) ? size : 0,
                    Digest = (string?)p.Attribute("digest") ?? "",
                    ManifestUrl = (string?)p.Attribute("manifest_url") ?? "",
                    ContentId = (string?)p.Attribute("content_id") ?? "",
                    Kind = (string?)p.Attribute("type") ?? "",
                    Mandatory = mandatory,
                    Title = (string?)p.Element("paramsfo")?.Element("title") ?? "",
                    DeltaUrl = (string?)p.Element("delta_info_set")?.Attribute("url") ?? "",
                };
                if (uint.TryParse((string?)p.Attribute("system_ver"), out uint fw)) update.RequiredFirmware = Format.SystemVersion(fw);
                result.Updates.Add(update);
            }
        }
    }

    private static void ParsePs5Xml(XElement root, UpdateLookup result)
    {
        string np = (string?)root.Attribute("nptitleid") ?? "";
        string titleId = np.Replace("_00", "");
        if (result.TitleId.Length == 0) result.TitleId = titleId;
        if (result.HistoryUrl.Length == 0 && titleId.Length > 0) result.HistoryUrl = HistoryPageUrl(titleId, true);
        foreach (var tag in root.Elements("app_tag"))
        {
            string contentId = (string?)tag.Attribute("content_id") ?? "";
            foreach (var p in tag.Elements("package"))
            {
                bool selective = string.Equals((string?)p.Attribute("selective"), "true", StringComparison.OrdinalIgnoreCase);
                var update = new UpdatePackage
                {
                    Platform = "PS5",
                    TitleId = titleId,
                    ContentId = contentId,
                    Version = (string?)p.Attribute("content_ver") ?? "",
                    Digest = (string?)p.Attribute("digest") ?? "",
                    ManifestUrl = (string?)p.Attribute("manifest_url") ?? "",
                    DeltaUrl = (string?)p.Attribute("delta_url") ?? "",
                    Mandatory = string.Equals((string?)p.Attribute("mandatory"), "true", StringComparison.OrdinalIgnoreCase),
                    Kind = selective ? "optional (pre-download or entitlement)" : "full package",
                };
                if (uint.TryParse((string?)p.Attribute("system_ver"), out uint fw))
                    update.RequiredFirmware = $"{(fw >> 24) & 0xFF:X}.{(fw >> 16) & 0xFF:X2}";
                result.Updates.Add(update);
            }
        }
        if (result.Updates.Count > 0)
            result.Notes.Add("On PS5 an \"update\" is the complete, current game package, and it is retail-encrypted: it can be installed by a console that owns the game, not extracted on a PC.");
    }

    private async Task LoadManifestAsync(UpdatePackage update, UpdateLookup result, CancellationToken ct)
    {
        var (status, body) = await GetAsync(update.ManifestUrl, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK) throw new InvalidDataException($"the server answered {(int)status}");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("originalFileSize", out var total) && total.TryGetInt64(out long t) && update.Size == 0) update.Size = t;
        if (update.Digest.Length == 0) update.Digest = Str(root, "packageDigest");
        update.Pieces.Clear();
        if (root.TryGetProperty("pieces", out var pieces) && pieces.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in pieces.EnumerateArray())
            {
                string url = Str(p, "url");
                if (url.Length == 0) continue;
                RequireAllowed(url);
                update.Pieces.Add(new UpdatePiece
                {
                    Url = url,
                    Offset = p.TryGetProperty("fileOffset", out var off) && off.TryGetInt64(out long o) ? o : 0,
                    Size = p.TryGetProperty("fileSize", out var sz) && sz.TryGetInt64(out long s) ? s : 0,
                    Hash = Str(p, "hashValue"),
                });
            }
            update.Pieces.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        }
        result.Sources.Add(new OnlineSource($"Sony update manifest (v{update.Version})", update.ManifestUrl));
    }

    private async Task<long> HeadSizeAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength ?? 0 : 0;
    }

    // ------------------------------------------------------------------ download

    private sealed class ResumeState
    {
        public string FirstUrl { get; set; } = "";
        public long Total { get; set; }
        public long[] Done { get; set; } = Array.Empty<long>();
        public bool[] Verified { get; set; } = Array.Empty<bool>();
    }

    /// <summary>
    /// Downloads every piece of an update into one package file. The download can be interrupted and
    /// resumed; pieces are checked against the published hashes when <paramref name="verify"/> is set.
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(UpdatePackage update, string target, bool verify,
        IProgress<JobProgress>? progress = null, CancellationToken ct = default)
    {
        if (update.Pieces.Count == 0) return new DownloadResult(false, "This update has no download links.", null);
        target = Path.GetFullPath(target);
        string temp = target + ".partial", statePath = target + ".partial.json";
        try
        {
            foreach (var p in update.Pieces) RequireAllowed(p.Url);
            var pieces = update.Pieces.OrderBy(p => p.Offset).ToList();
            // Fill in sizes the manifest did not give, and lay pieces end to end if offsets are missing
            long running = 0;
            foreach (var p in pieces)
            {
                if (p.Size <= 0) p.Size = await HeadSizeAsync(new Uri(p.Url), ct).ConfigureAwait(false);
                if (p.Size <= 0) return new DownloadResult(false, "The server did not say how large the file is.", null);
                if (p.Offset < running) p.Offset = running;
                running = p.Offset + p.Size;
            }
            long total = running;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var state = LoadState(statePath);
            if (state == null || state.FirstUrl != pieces[0].Url || state.Total != total || state.Done.Length != pieces.Count || !File.Exists(temp))
                state = new ResumeState { FirstUrl = pieces[0].Url, Total = total, Done = new long[pieces.Count], Verified = new bool[pieces.Count] };

            long already = state.Done.Sum();
            if (Extractor.FreeSpace(target) is long free && free < total - (File.Exists(temp) ? new FileInfo(temp).Length : 0))
                return new DownloadResult(false, $"Not enough free space in {Path.GetPathRoot(target)}: {Format.Size(total)} needed, {Format.Size(free)} available.", null);

            var notes = new List<string>();
            var throttle = new ThrottledProgress(progress);
            await using (var file = new FileStream(temp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.Asynchronous))
            {
                if (file.Length != total) file.SetLength(total);
                long done = already;
                var lastSave = DateTime.UtcNow;
                for (int i = 0; i < pieces.Count; i++)
                {
                    var piece = pieces[i];
                    if (state.Done[i] > piece.Size) state.Done[i] = 0;
                    int attempts = 0;
                    while (state.Done[i] < piece.Size)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Get, piece.Url);
                            if (state.Done[i] > 0) request.Headers.Range = new RangeHeaderValue(state.Done[i], null);
                            using var response = await _download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                            if (response.StatusCode == HttpStatusCode.OK && state.Done[i] > 0)
                            {
                                // The server ignored the range; start this piece again
                                done -= state.Done[i];
                                state.Done[i] = 0;
                            }
                            else if (!response.IsSuccessStatusCode)
                            {
                                throw new HttpRequestException($"the server answered {(int)response.StatusCode} for part {i + 1}");
                            }
                            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            var buffer = new byte[1 << 20];
                            while (state.Done[i] < piece.Size)
                            {
                                int want = (int)Math.Min(buffer.Length, piece.Size - state.Done[i]);
                                int n = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                                if (n == 0) break;
                                file.Position = piece.Offset + state.Done[i];
                                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                                state.Done[i] += n;
                                done += n;
                                attempts = 0;
                                long d = done;
                                int index = i;
                                throttle.Report(() => new JobProgress("Downloading", $"part {index + 1} of {pieces.Count}", d, total, index, pieces.Count));
                                // Record progress often, so even a killed process resumes close to where it was
                                if ((DateTime.UtcNow - lastSave).TotalSeconds > 1)
                                {
                                    await file.FlushAsync(ct).ConfigureAwait(false);
                                    SaveState(statePath, state);
                                    lastSave = DateTime.UtcNow;
                                }
                            }
                        }
                        catch (Exception e) when (e is HttpRequestException or IOException && !ct.IsCancellationRequested)
                        {
                            if (++attempts > 5) throw new IOException($"The download keeps failing ({e.Message}). Start it again to resume where it stopped.");
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << attempts)), ct).ConfigureAwait(false);
                        }
                    }
                    await file.FlushAsync(ct).ConfigureAwait(false);
                    SaveState(statePath, state);

                    if (verify && !state.Verified[i] && piece.Hash.Length is 40 or 64)
                    {
                        int index = i;
                        progress?.Report(new JobProgress($"Checking part {i + 1} of {pieces.Count}", null, 0, 0, i, pieces.Count));
                        string actual = await HashRegionAsync(file, piece.Offset, piece.Size, piece.Hash.Length == 40, ct).ConfigureAwait(false);
                        if (string.Equals(actual, piece.Hash, StringComparison.OrdinalIgnoreCase))
                        {
                            state.Verified[i] = true;
                            SaveState(statePath, state);
                        }
                        else if (piece.Hash.Length == 64)
                        {
                            state.Done[i] = 0;
                            SaveState(statePath, state);
                            return new DownloadResult(false, $"Part {index + 1} does not match the hash published by Sony and was discarded. Start the download again to fetch that part once more.", null);
                        }
                        else
                        {
                            notes.Add($"part {index + 1} could not be confirmed against the published hash");
                        }
                    }
                }
            }
            progress?.Report(new JobProgress("Finishing", null, total, total, pieces.Count, pieces.Count));
            File.Move(temp, target, overwrite: true);
            try { File.Delete(statePath); } catch { /* cosmetic */ }

            var info = PackageInspector.Inspect(target);
            string check;
            if (info.Error != null) check = "Warning: the file does not read as a package (" + info.Error + ").";
            else if (info.IsTruncated) check = "Warning: the file is smaller than its header declares.";
            else if (verify && pieces.All(p => p.Hash.Length is 40 or 64) && notes.Count == 0)
            {
                check = pieces.Count == 1 ? "It matches the hash published by Sony." : $"All {pieces.Count} parts matched the hashes published by Sony.";
                // On PS4 the update server's digest is the package's own header digest: one more independent check
                if (info.Format == Model.PackageFormat.Ps4 && update.Digest.Length == 64)
                    check += string.Equals(info.HeaderDigest, update.Digest, StringComparison.OrdinalIgnoreCase)
                        ? " The package digest matches too."
                        : " Warning: the package digest differs from the one the update server lists.";
            }
            else if (verify && info.Format == Model.PackageFormat.Ps4)
            {
                var report = PackageValidator.Validate(target, null, ct);
                check = report.FailedCount == 0 ? "Verified with the package's own digests (" + report.Summary + ")." : "Warning: " + report.Summary + ".";
            }
            else check = "Not verified.";
            return new DownloadResult(true, $"Downloaded {Path.GetFileName(target)} ({Format.Size(total)}). {check}", target);
        }
        catch (OperationCanceledException)
        {
            return new DownloadResult(false, "Download paused. Start it again to resume where it stopped.", null);
        }
        catch (Exception e)
        {
            return new DownloadResult(false, e.Message, null);
        }
    }

    private static async Task<string> HashRegionAsync(FileStream file, long offset, long length, bool sha1, CancellationToken ct)
    {
        using var hash = sha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4 << 20];
        long pos = 0;
        while (pos < length)
        {
            ct.ThrowIfCancellationRequested();
            file.Position = offset + pos;
            int n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - pos)), ct).ConfigureAwait(false);
            if (n == 0) break;
            hash.AppendData(buffer, 0, n);
            pos += n;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ResumeState? LoadState(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ResumeState>(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void SaveState(string path, ResumeState state)
    {
        try
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* resume information is a convenience */ }
    }
}
