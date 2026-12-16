using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PkgForge.App.Infrastructure;
using PkgForge.App.Views;
using PkgForge.Core;
using PkgForge.Core.Model;
using PkgForge.Core.Online;
using PkgForge.Core.Util;

namespace PkgForge.App;

/// <summary>A label/value pair shown in the overview; the value can be copied.</summary>
public sealed record InfoRow(string Label, string Value, bool Mono = false);

/// <summary>A package in the library list.</summary>
public sealed class PackageItem : ObservableObject
{
    private PackageInfo _info;
    private ImageSource? _icon;
    private OnlineViewModel? _online;

    public PackageItem(PackageInfo info)
    {
        _info = info;
        _icon = Images.FromBytes(info.Icon, 256);
    }

    public PackageInfo Info => _info;
    public string Path => _info.Path;

    public void Update(PackageInfo info)
    {
        _info = info;
        _icon = Images.FromBytes(info.Icon, 256);
        Raise(string.Empty);
    }

    public ImageSource? Icon => _online?.Cover ?? _icon;
    public ImageSource? PackageIcon => _icon;
    public bool HasIcon => Icon != null;
    public bool NoIcon => Icon == null;

    public string DisplayTitle =>
        _info.Title.Length > 0 ? _info.Title
        : _online?.Meta is { Found: true } m && m.Name.Length > 0 ? m.Name
        : System.IO.Path.GetFileNameWithoutExtension(_info.Path);

    public string Subtitle
    {
        get
        {
            if (_info.Error != null) return _info.Error;
            var parts = new List<string>();
            if (_info.TitleId.Length > 0) parts.Add(_info.TitleId);
            parts.Add(_info.KindName);
            string v = _info.AppVersion.Length > 0 ? _info.AppVersion : _info.Version;
            if (v.Length > 0) parts.Add("v" + v);
            if (_info.Region.Length > 0) parts.Add(_info.Region);
            if (_info.SystemVersion.Length > 0) parts.Add("FW " + _info.SystemVersion);
            return string.Join("  ·  ", parts);
        }
    }

    public string FileName => _info.FileName;
    public string SizeText => Format.Size(_info.FileSize);
    public string Platform => _info.Format switch { PackageFormat.Ps5 => "PS5", PackageFormat.Ps4 => _info.TitleId.StartsWith("PPSA", StringComparison.OrdinalIgnoreCase) ? "PS5" : "PS4", _ => "?" };
    public string Kind => _info.KindName;
    public string Signing => _info.Signing;

    public bool IsError => _info.Error != null;
    public bool IsExtractable => _info.Error == null && _info.CanExtractFiles;
    public bool IsLocked => _info.Error == null && !_info.CanExtractFiles;
    public bool HasWarnings => _info.Warnings.Count > 0 || _info.Error != null;

    public string StateText =>
        _info.Error != null ? "Unreadable"
        : _info.IsTruncated ? "Incomplete"
        : _info.CanExtractFiles ? "Extractable"
        : _info.KeyState == KeyState.NoImage ? "Licence only"
        : _info.KeyState == KeyState.Unsupported ? "View only"
        : "Locked";

    public string StateGlyph =>
        _info.Error != null ? ""
        : _info.IsTruncated ? ""
        : _info.CanExtractFiles ? ""
        : _info.KeyState == KeyState.NoImage ? ""
        : "";

    public string StateTip => _info.Error ?? _info.LockReason ?? (_info.CanExtractFiles ? "The contents of this package can be extracted and rebuilt." : "");

    /// <summary>Text matched by the search box.</summary>
    public string SearchText => string.Join(' ', _info.Title, _info.TitleId, _info.ContentId, _info.FileName, _info.KindName, _info.Region, Platform).ToLowerInvariant();

    public OnlineViewModel Online
    {
        get
        {
            if (_online == null)
            {
                _online = new OnlineViewModel { Package = this };
                _online.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(OnlineViewModel.Cover) or nameof(OnlineViewModel.Meta))
                    {
                        Raise(nameof(Icon)); Raise(nameof(HasIcon)); Raise(nameof(NoIcon)); Raise(nameof(DisplayTitle));
                    }
                };
            }
            return _online;
        }
    }

    public IReadOnlyList<InfoRow> OverviewRows
    {
        get
        {
            var i = _info;
            var rows = new List<InfoRow>();
            void Add(string label, string value, bool mono = false) { if (!string.IsNullOrEmpty(value)) rows.Add(new InfoRow(label, value, mono)); }
            Add("Title", i.Title);
            Add("Title ID", i.TitleId, true);
            Add("Content ID", i.ContentId, true);
            Add("Platform", i.PlatformName);
            Add("Type", i.KindName + (i.CategoryName.Length == 0 ? "" : i.Category.Length > 0 ? $"  ({i.Category} · {i.CategoryName})" : $"  ({i.CategoryName})"));
            Add("Region", i.Region);
            Add("Version", i.AppVersion.Length > 0 ? (i.Version.Length > 0 ? $"{i.AppVersion}  (master {i.Version})" : i.AppVersion) : i.Version);
            Add("Required firmware", i.SystemVersion);
            Add("SDK", i.SdkVersion);
            Add("Created", i.CreationDate);
            Add("Signing", i.Signing);
            Add("Contents", i.CanExtractFiles
                ? i.KeyState switch { KeyState.FakeKey => "Extractable (fake-signed)", KeyState.Passcode => "Extractable (passcode accepted)", KeyState.SuppliedKey => "Extractable (key accepted)", _ => "Extractable" }
                : StateText);
            Add("Passcode", i.Passcode ?? "", true);
            Add("File size", $"{Format.Size(i.FileSize)}  ({i.FileSize:N0} bytes)");
            Add("Entries", i.Entries.Count > 0 ? i.Entries.Count.ToString() : "");
            Add("Content type", i.ContentType);
            Add("Content flags", i.ContentFlags);
            Add("DRM type", i.DrmType);
            Add("Package flags", i.PkgFlags);
            Add("Image", i.ImageSize > 0 ? $"{Format.Size(i.ImageSize)} at 0x{i.ImageOffset:X}" : "");
            Add("Header digest", i.HeaderDigest, true);
            Add("Image digest", i.ImageDigest, true);
            Add("Metadata from", i.MetadataSource ?? "");
            Add("File", i.Path);
            return rows;
        }
    }

    public IReadOnlyList<string> Problems
    {
        get
        {
            var list = new List<string>();
            if (_info.Error != null) list.Add(_info.Error);
            list.AddRange(_info.Warnings);
            return list;
        }
    }

    public string? LockReason => _info.Error == null && !_info.CanExtractFiles ? _info.LockReason : null;
    public bool HasLockReason => LockReason != null;
}

/// <summary>A file or folder in the package content tree.</summary>
public sealed class TreeNode
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    public string SizeText { get; init; } = "";
    public string Glyph => IsDirectory ? "" : "";
    public List<TreeNode> Children { get; } = new();

    public static TreeNode From(PackageNode n)
    {
        var t = new TreeNode
        {
            Name = n.Name, Path = n.Path, IsDirectory = n.IsDirectory,
            SizeText = n.IsDirectory ? $"{n.FileCount:N0} file{(n.FileCount == 1 ? "" : "s")} · {Format.Size(n.Size)}" : Format.Size(n.Size),
        };
        foreach (var c in n.Children) t.Children.Add(From(c));
        return t;
    }
}

/// <summary>One downloadable part of an update, with its address visible and copyable.</summary>
public sealed class PieceItem
{
    public required string Label { get; init; }
    public required string Url { get; init; }
    public required string Detail { get; init; }
    public ICommand CopyCommand => new RelayCommand(() => Shell.Copy(Url));
}

/// <summary>One official update shown in the Online panel.</summary>
public sealed class UpdateItem
{
    public UpdatePackage Package { get; }
    public UpdateItem(UpdatePackage p)
    {
        Package = p;
        for (int i = 0; i < p.Pieces.Count; i++)
        {
            var piece = p.Pieces[i];
            Pieces.Add(new PieceItem
            {
                Label = p.Pieces.Count == 1 ? "Package" : $"Part {i + 1} of {p.Pieces.Count}",
                Url = piece.Url,
                Detail = Format.Size(piece.Size) + (piece.Hash.Length > 0 ? $"  ·  {(piece.Hash.Length == 40 ? "SHA-1" : "SHA-256")} {piece.Hash}" : ""),
            });
        }
    }

    public string Heading => $"Version {Package.Version}";
    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (Package.Size > 0) parts.Add(Format.Size(Package.Size));
            if (Package.RequiredFirmware.Length > 0) parts.Add("needs firmware " + Package.RequiredFirmware);
            if (Package.Kind.Length > 0) parts.Add(Package.Kind);
            if (Package.Mandatory) parts.Add("mandatory");
            if (Package.Pieces.Count > 1) parts.Add($"{Package.Pieces.Count} parts");
            return string.Join("  ·  ", parts);
        }
    }

    public string Title => Package.Title;
    public string ContentId => Package.ContentId;
    public string Digest => Package.Digest;
    public string ManifestUrl => Package.ManifestUrl;
    public string DeltaUrl => Package.DeltaUrl;
    public bool HasManifest => Package.ManifestUrl.Length > 0;
    public bool HasDelta => Package.DeltaUrl.Length > 0;
    public bool HasDigest => Package.Digest.Length > 0;
    public bool CanDownload => Package.Pieces.Count > 0;
    public ObservableCollection<PieceItem> Pieces { get; } = new();

    public ICommand DownloadCommand => new RelayCommand(Download, () => CanDownload);
    public ICommand CopyLinksCommand => new RelayCommand(() => Shell.Copy(string.Join(Environment.NewLine, Package.Pieces.Select(p => p.Url))));
    public ICommand CopyManifestCommand => new RelayCommand(() => Shell.Copy(Package.ManifestUrl));
    public ICommand CopyDeltaCommand => new RelayCommand(() => Shell.Copy(Package.DeltaUrl));

    private void Download()
    {
        var owner = Application.Current.MainWindow;
        string? folder = Dialogs.PickFolder(owner, "Choose where to save the update", App.Settings.DownloadFolder);
        if (folder == null) return;
        App.Settings.DownloadFolder = folder;
        string target = System.IO.Path.Combine(folder, Package.SuggestedFileName);
        var package = Package;
        App.Jobs.Enqueue(new Job($"Download {package.SuggestedFileName}", $"{Format.Size(package.Size)} from Sony's update server → {folder}", "", (job, ct) =>
        {
            foreach (var p in package.Pieces) job.Log("Source: " + p.Url);
            var r = App.Online.DownloadAsync(package, target, verify: true, job.Reporter, ct).GetAwaiter().GetResult();
            if (r.Ok) return new JobResult(r.Message.Contains("Warning", StringComparison.Ordinal) ? JobState.Warning : JobState.Done, r.Message, r.Path);
            return new JobResult(ct.IsCancellationRequested ? JobState.Cancelled : JobState.Failed, r.Message);
        }));
        (owner as MainWindow)?.ShowQueueHint();
    }
}

/// <summary>Online metadata and updates for one title: used by the detail tab and the Online page.</summary>
public sealed class OnlineViewModel : ObservableObject
{
    private string _query = "";
    private bool _busy;
    private string _status = "";
    private TitleMetadata? _meta;
    private ImageSource? _cover;
    private ImageSource? _background;
    private string _historyUrl = "";
    private CancellationTokenSource? _cts;

    public PackageItem? Package { get; init; }

    public string QueryText { get => _query; set => Set(ref _query, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) { Raise(nameof(IsIdle)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsIdle => !_busy;
    public string Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(HasStatus)); } }
    public bool HasStatus => _status.Length > 0;
    public TitleMetadata? Meta { get => _meta; private set { if (Set(ref _meta, value)) { Raise(nameof(HasMeta)); Raise(nameof(MetaRows)); Raise(nameof(MetaName)); Raise(nameof(HasStore)); } } }
    public bool HasMeta => _meta is { Found: true };
    public string MetaName => _meta?.Name ?? "";
    public bool HasStore => !string.IsNullOrEmpty(_meta?.StoreUrl);
    public ImageSource? Cover { get => _cover; private set { if (Set(ref _cover, value)) Raise(nameof(HasCover)); } }
    public bool HasCover => _cover != null;
    public ImageSource? Background { get => _background; private set => Set(ref _background, value); }
    public string HistoryUrl { get => _historyUrl; private set { if (Set(ref _historyUrl, value)) { Raise(nameof(HasHistory)); Raise(nameof(HistoryLabel)); } } }
    public bool HasHistory => _historyUrl.Length > 0;
    public string HistoryLabel => _historyUrl.Contains("prospero", StringComparison.OrdinalIgnoreCase) ? "Open on ProsperoPatches (all versions)" : "Open on OrbisPatches (all versions)";
    public bool Loaded { get; private set; }

    public ObservableCollection<UpdateItem> Updates { get; } = new();
    public ObservableCollection<OnlineSource> Sources { get; } = new();
    public ObservableCollection<string> Notes { get; } = new();
    public bool HasUpdates => Updates.Count > 0;
    public bool HasSources => Sources.Count > 0;

    public IReadOnlyList<InfoRow> MetaRows
    {
        get
        {
            var rows = new List<InfoRow>();
            if (_meta is not { Found: true } m) return rows;
            void Add(string l, string v, bool mono = false) { if (!string.IsNullOrEmpty(v)) rows.Add(new InfoRow(l, v, mono)); }
            Add("Name", m.Name);
            Add("Publisher", m.Publisher);
            Add("Platform", m.Platform);
            Add("Edition", m.Edition);
            Add("Released", m.ReleaseDate);
            Add("Genres", string.Join(", ", m.Genres));
            Add("Region", m.Region);
            Add("Content ID", m.ContentId, true);
            Add("Same game, other regions", string.Join("  ", m.RelatedTitleIds.Take(24)), true);
            Add("Cover image", m.CoverUrl, true);
            Add("Background image", m.BackgroundUrl, true);
            return rows;
        }
    }

    public ICommand LookupCommand => new RelayCommand(() => _ = LookupAsync(), () => !IsBusy);
    public ICommand CancelCommand => new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
    public ICommand OpenHistoryCommand => new RelayCommand(() => Shell.OpenUrl(HistoryUrl));
    public ICommand OpenStoreCommand => new RelayCommand(() => Shell.OpenUrl(_meta?.StoreUrl ?? ""));
    public ICommand CopyCommand => new RelayCommand(p => { if (p is string s) Shell.Copy(s); });
    public ICommand OpenLinkCommand => new RelayCommand(p => { if (p is string s) Shell.OpenUrl(s); });

    /// <summary>Runs a lookup for the bound package, or for whatever is typed in the query box.</summary>
    public async Task LookupAsync()
    {
        if (IsBusy) return;
        string text = QueryText.Trim();
        OnlineQuery? query = null;
        string? link = null;
        if (text.Length > 0 && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") link = text;
        else if (text.Length > 0) query = OnlineQuery.Parse(text);
        else if (Package != null && Package.Info.Error == null && Package.Info.TitleId.Length > 0) query = OnlineQuery.FromPackage(Package.Info);

        Updates.Clear(); Sources.Clear(); Notes.Clear();
        Raise(nameof(HasUpdates)); Raise(nameof(HasSources));
        if (query == null && link == null)
        {
            Status = text.Length == 0 ? "Enter a title ID (CUSA00001, PPSA01234), a content ID, or paste a link to a version XML, manifest JSON or .pkg on Sony's servers."
                : $"\"{text}\" is not a title ID, content ID or web address.";
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsBusy = true;
        Status = "Contacting Sony's servers…";
        try
        {
            UpdateLookup updates;
            if (link != null)
            {
                updates = await App.Online.GetUpdatesFromLinkAsync(link, ct);
                query = updates.TitleId.Length > 0 ? OnlineQuery.Parse(updates.TitleId) : null;
            }
            else
            {
                updates = await App.Online.GetUpdatesAsync(query!, ct);
            }

            TitleMetadata? meta = null;
            if (query != null)
            {
                meta = await App.Online.GetTitleMetadataAsync(query, ct);
                Meta = meta;
                if (meta.CoverUrl.Length > 0)
                    Cover = Images.FromBytes(await App.Online.GetImageAsync(meta.CoverUrl + (meta.CoverUrl.Contains("image.api.playstation.com") ? "?w=512&thumb=false" : ""), ct), 512);
                if (meta.BackgroundUrl.Length > 0)
                    Background = Images.FromBytes(await App.Online.GetImageAsync(meta.BackgroundUrl + (meta.BackgroundUrl.Contains("image.api.playstation.com") ? "?w=1280&thumb=false" : ""), ct), 1280);
            }

            foreach (var u in updates.Updates) Updates.Add(new UpdateItem(u));
            foreach (var n in updates.Notes) Notes.Add(n);
            if (meta != null) foreach (var n in meta.Notes) Notes.Add(n);
            if (meta != null) foreach (var s in meta.Sources) Sources.Add(s);
            foreach (var s in updates.Sources) Sources.Add(s);
            HistoryUrl = updates.HistoryUrl;
            Status = updates.Error ?? (updates.Updates.Count == 0 ? "No update is published for this title." : "");
            Loaded = true;
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled.";
        }
        catch (Exception e)
        {
            Status = "Online lookup failed: " + e.Message;
        }
        finally
        {
            IsBusy = false;
            Raise(nameof(HasUpdates)); Raise(nameof(HasSources));
        }
    }
}
