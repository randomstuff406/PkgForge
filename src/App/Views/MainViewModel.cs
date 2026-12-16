using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using PkgForge.App.Infrastructure;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.App.Views;

/// <summary>State behind the main window: the library, the selection, and which page and tab are showing.</summary>
public sealed class MainViewModel : ObservableObject
{
    private string _page = "library";
    private string _tab = "overview";
    private string _search = "";
    private string _filter = "All";
    private bool _loading;
    private PackageItem? _selected;
    private IReadOnlyList<PackageItem> _selection = Array.Empty<PackageItem>();
    private List<TreeNode>? _tree;
    private string _treeStatus = "";
    private Job? _selectedJob;
    private bool _tileView;

    public MainViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Packages);
        View.Filter = o => o is PackageItem p && Matches(p);
        Packages.CollectionChanged += (_, _) => RaiseLibrary();
        Jobs.Jobs.CollectionChanged += (_, _) => RaiseJobs();
        Jobs.PropertyChanged += (_, _) => RaiseJobs();
        _tileView = App.Settings.LibraryView == "tiles";
    }

    public Settings Settings => App.Settings;
    public JobQueue Jobs => App.Jobs;
    public ObservableCollection<PackageItem> Packages { get; } = new();
    public ICollectionView View { get; }
    public OnlineViewModel OnlinePage { get; } = new();

    // ------------------------------------------------------------------ pages

    public string Page
    {
        get => _page;
        set
        {
            if (!Set(ref _page, value)) return;
            Raise(nameof(IsLibrary)); Raise(nameof(IsQueue)); Raise(nameof(IsOnline)); Raise(nameof(IsTools)); Raise(nameof(IsSettings));
        }
    }

    public bool IsLibrary { get => _page == "library"; set { if (value) Page = "library"; } }
    public bool IsQueue { get => _page == "queue"; set { if (value) Page = "queue"; } }
    public bool IsOnline { get => _page == "online"; set { if (value) Page = "online"; } }
    public bool IsTools { get => _page == "tools"; set { if (value) Page = "tools"; } }
    public bool IsSettings { get => _page == "settings"; set { if (value) Page = "settings"; } }

    public string Tab
    {
        get => _tab;
        set
        {
            if (!Set(ref _tab, value)) return;
            Raise(nameof(TabOverview)); Raise(nameof(TabParams)); Raise(nameof(TabEntries)); Raise(nameof(TabFiles)); Raise(nameof(TabOnline));
            TabChanged?.Invoke();
        }
    }

    public event Action? TabChanged;
    public bool TabOverview { get => _tab == "overview"; set { if (value) Tab = "overview"; } }
    public bool TabParams { get => _tab == "params"; set { if (value) Tab = "params"; } }
    public bool TabEntries { get => _tab == "entries"; set { if (value) Tab = "entries"; } }
    public bool TabFiles { get => _tab == "files"; set { if (value) Tab = "files"; } }
    public bool TabOnline { get => _tab == "online"; set { if (value) Tab = "online"; } }

    // ------------------------------------------------------------------ library

    public IReadOnlyList<string> Filters { get; } = new[] { "All", "Games", "Updates", "DLC", "PS4", "PS5", "Extractable", "Locked", "Problems" };

    public string SearchText
    {
        get => _search;
        set { if (Set(ref _search, value)) { View.Refresh(); RaiseLibrary(); } }
    }

    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value ?? "All")) { View.Refresh(); RaiseLibrary(); } }
    }

    private bool Matches(PackageItem p)
    {
        bool kind = _filter switch
        {
            "Games" => p.Info.Kind is PackageKind.Game or PackageKind.App,
            "Updates" => p.Info.Kind == PackageKind.Patch,
            "DLC" => p.Info.Kind is PackageKind.Dlc or PackageKind.DlcKey or PackageKind.Theme,
            "PS4" => p.Platform == "PS4",
            "PS5" => p.Platform == "PS5",
            "Extractable" => p.IsExtractable,
            "Locked" => p.IsLocked,
            "Problems" => p.HasWarnings,
            _ => true,
        };
        if (!kind) return false;
        string s = _search.Trim().ToLowerInvariant();
        return s.Length == 0 || s.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => p.SearchText.Contains(word, StringComparison.Ordinal));
    }

    public bool IsLoading { get => _loading; set => Set(ref _loading, value); }
    public bool IsEmpty => Packages.Count == 0 && !_loading;
    public bool IsFilteredEmpty => Packages.Count > 0 && View.IsEmpty;

    public string LibrarySummary
    {
        get
        {
            if (Packages.Count == 0) return "No packages yet";
            long total = Packages.Sum(p => p.Info.FileSize);
            int shown = View.Cast<object>().Count();
            string count = shown == Packages.Count ? $"{Packages.Count} package{(Packages.Count == 1 ? "" : "s")}" : $"{shown} of {Packages.Count} packages";
            return $"{count}  ·  {Format.Size(total)}";
        }
    }

    public void RaiseLibrary()
    {
        Raise(nameof(IsEmpty)); Raise(nameof(IsFilteredEmpty)); Raise(nameof(LibrarySummary));
    }

    public bool IsTileView
    {
        get => _tileView;
        set
        {
            if (!Set(ref _tileView, value)) return;
            Raise(nameof(IsListView));
            App.Settings.LibraryView = value ? "tiles" : "list";
            ViewModeChanged?.Invoke();
        }
    }

    public bool IsListView { get => !_tileView; set { if (value) IsTileView = false; } }
    public event Action? ViewModeChanged;

    // ------------------------------------------------------------------ selection

    public PackageItem? Selected { get => _selected; private set => Set(ref _selected, value); }
    public IReadOnlyList<PackageItem> Selection => _selection;

    public void SetSelection(IReadOnlyList<PackageItem> items)
    {
        _selection = items;
        var single = items.Count == 1 ? items[0] : null;
        if (!ReferenceEquals(single, _selected))
        {
            Selected = single;
            TreeRoots = null;
            TreeStatus = "";
        }
        Raise(nameof(NoSelection)); Raise(nameof(IsSingle)); Raise(nameof(IsMulti)); Raise(nameof(SelectionTitle)); Raise(nameof(SelectionSummary));
    }

    public bool NoSelection => _selection.Count == 0;
    public bool IsSingle => _selection.Count == 1;
    public bool IsMulti => _selection.Count > 1;
    public string SelectionTitle => $"{_selection.Count} packages selected";

    public string SelectionSummary
    {
        get
        {
            if (_selection.Count < 2) return "";
            long total = _selection.Sum(p => p.Info.FileSize);
            int ok = _selection.Count(p => p.IsExtractable);
            var kinds = _selection.GroupBy(p => p.Kind).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}");
            return $"{Format.Size(total)} in total  ·  {string.Join(", ", kinds)}\n{ok} of {_selection.Count} can be extracted.";
        }
    }

    // ------------------------------------------------------------------ file tree

    public List<TreeNode>? TreeRoots { get => _tree; set { if (Set(ref _tree, value)) Raise(nameof(HasTree)); } }
    public bool HasTree => _tree is { Count: > 0 };
    public string TreeStatus { get => _treeStatus; set => Set(ref _treeStatus, value); }

    // ------------------------------------------------------------------ queue

    public Job? SelectedJob { get => _selectedJob; set => Set(ref _selectedJob, value); }
    public bool NoJobs => Jobs.Jobs.Count == 0;
    public int ActiveJobCount => Jobs.Jobs.Count(j => j.IsActive);
    public bool HasActiveJobs => ActiveJobCount > 0;

    private void RaiseJobs()
    {
        Raise(nameof(NoJobs)); Raise(nameof(ActiveJobCount)); Raise(nameof(HasActiveJobs));
    }
}

/// <summary>A theme choice shown in Settings.</summary>
public sealed class ThemeChoice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required System.Windows.Media.Brush Swatch1 { get; init; }
    public required System.Windows.Media.Brush Swatch2 { get; init; }
    public bool IsCurrent { get; init; }
}
