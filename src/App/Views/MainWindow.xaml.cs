using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PkgForge.App.Infrastructure;
using PkgForge.App.Themes;
using PkgForge.Core;
using PkgForge.Core.Build;
using PkgForge.Core.Cli;
using PkgForge.Core.Extract;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _extractHereOnLoad;
    private int _treeRequest;

    private readonly SnapshotOptions? _snapshot;

    public MainWindow(IReadOnlyList<string> startupPaths, bool extractHere, SnapshotOptions? snapshot = null)
    {
        InitializeComponent();
        DataContext = _vm;
        _extractHereOnLoad = extractHere;
        _snapshot = snapshot;

        var s = App.Settings;
        if (s.WindowWidth >= MinWidth && s.WindowHeight >= MinHeight) { Width = s.WindowWidth; Height = s.WindowHeight; }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
        if (snapshot is { Width: > 0, Height: > 0 }) { Width = snapshot.Width; Height = snapshot.Height; }

        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _vm.ViewModeChanged += ApplyViewMode;
        _vm.TabChanged += OnTabChanged;
        App.Jobs.Finished += OnJobFinished;
        ThemeManager.Changed += RefreshThemeList;
        StateChanged += (_, _) => UpdateMaxButton();
        Closing += OnClosing;
        Loaded += (_, _) => OnLoaded(startupPaths);

        InputBindings.Add(new KeyBinding(new RelayCommand(() => AddFiles_Click(this, new RoutedEventArgs())), Key.O, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => Extract_Click(this, new RoutedEventArgs())), Key.E, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => { _vm.Page = "library"; SearchBox.Focus(); }), Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(RefreshSelected), Key.F5, ModifierKeys.None));

        DragEnter += OnDragEnter;
        DragOver += OnDragEnter;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnDrop;

        ApplyViewMode();
        RefreshThemeList();
        RefreshSettingsPage();
        UpdateMaxButton();
    }

    private void OnLoaded(IReadOnlyList<string> startupPaths)
    {
        var paths = new List<string>();
        if (App.Settings.RememberLibrary) paths.AddRange(App.Settings.Library.Where(File.Exists));
        paths.AddRange(startupPaths);
        if (_snapshot != null) { _ = RunSnapshotAsync(paths); return; }
        if (paths.Count > 0) _ = AddPathsAsync(paths, selectThese: startupPaths);
    }

    /// <summary>Sets the window up as asked, renders it to a PNG and exits.</summary>
    private async Task RunSnapshotAsync(List<string> paths)
    {
        var o = _snapshot!;
        try
        {
            if (paths.Count > 0) await AddPathsAsync(paths, null);
            if (o.View == "tiles") _vm.IsTileView = true;
            if (o.Select == "all") PackageList.SelectAll();
            else if (int.TryParse(o.Select, out int index) && index >= 0 && index < PackageList.Items.Count) PackageList.SelectedIndex = index;
            if (o.Page != null) _vm.Page = o.Page;
            if (o.Tab != null) _vm.Tab = o.Tab;
            await Task.Delay(400);
            if (o.Tab == "files") await Task.Delay(900);
            if (o.Lookup)
            {
                if (o.Query != null) { _vm.OnlinePage.QueryText = o.Query; await _vm.OnlinePage.LookupAsync(); }
                else if (_vm.Selected != null) await _vm.Selected.Online.LookupAsync();
                await Task.Delay(500);
            }
            if (o.Run != null)
            {
                if (o.Run == "extract")
                {
                    var plan = o.Out != null
                        ? new OutputPlan { Destination = DestinationMode.ChosenFolder, ChosenFolder = o.Out, FolderTemplate = "{title} [{title_id}] [{type}]" }
                        : new OutputPlan();
                    var options = DefaultExtractOptions();
                    options.WriteGp4 = true;
                    QueueExtraction(SelectedItems(), plan, options);
                }
                else if (o.Run == "validate") Validate_Click(this, new RoutedEventArgs());
                await Task.Delay(300);
                while (App.Jobs.IsBusy || App.Jobs.PendingCount > 0) await Task.Delay(200);
                _vm.Page = "queue";
                _vm.SelectedJob = App.Jobs.Jobs.LastOrDefault();
                Toast.Visibility = Visibility.Collapsed;
                await Task.Delay(400);
            }
            Window target = this;
            if (o.Dialog != null)
            {
                var items = SelectedItems();
                DialogWindow? dialog = o.Dialog switch
                {
                    "extract" => new ExtractDialog(items.Select(i => i.Info).ToList()),
                    "rebuild" when items.Count > 0 => new RebuildDialog(items[0].Info, null, Array.Empty<PackageInfo>()),
                    "merge" => new RebuildDialog(items.FirstOrDefault(i => i.Info.Kind == PackageKind.Game && i.IsExtractable && items.Any(u => u.Info.Kind == PackageKind.Patch && u.Info.TitleId == i.Info.TitleId))?.Info, "merge", items.Where(i => i.Info.Kind == PackageKind.Patch).Select(i => i.Info).ToList()),
                    "rename" => new RenameDialog(SelectedOrAll().Select(i => i.Info).ToList()),
                    _ => null,
                };
                if (dialog != null)
                {
                    dialog.Owner = this;
                    dialog.Show();
                    await Task.Delay(500);
                    target = dialog;
                }
            }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            SnapshotOptions.Capture(target, o.File);
        }
        catch (Exception ex)
        {
            File.WriteAllText(o.File + ".error.txt", ex.ToString());
        }
        Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_snapshot != null) return;
        if (App.Jobs.IsBusy || App.Jobs.PendingCount > 0)
        {
            if (!Dialogs.Confirm(this, "Work is still running", "Closing now cancels the running job and everything still waiting in the queue.", "Close anyway", "Keep working"))
            {
                e.Cancel = true;
                return;
            }
            App.Jobs.CancelAll();
        }
        var s = App.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { s.WindowWidth = Width; s.WindowHeight = Height; }
        s.Library = s.RememberLibrary ? _vm.Packages.Select(p => p.Path).ToList() : new List<string>();
        SavePasscodes();
        s.Save();
    }

    // ------------------------------------------------------------------ window chrome

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaxButton()
    {
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        // A maximised chromeless window overhangs the screen by the resize border; pad it back in
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    private void NextTheme_Click(object sender, RoutedEventArgs e)
    {
        var ids = ThemeManager.Themes.Select(t => t.Id).ToList();
        int i = ids.IndexOf(ThemeManager.Current.Id);
        string next = ids[(i + 1) % ids.Count];
        App.Settings.Theme = next;
        ThemeManager.Apply(next);
        ShowToast("Theme: " + ThemeManager.Current.Name);
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string id } || id == ThemeManager.CurrentId) return;
        App.Settings.Theme = id;
        ThemeManager.Apply(id);
    }

    private void RefreshThemeList()
    {
        var list = new List<ThemeChoice>
        {
            new()
            {
                Id = ThemeManager.Auto, Name = "Follow Windows", Description = "Console Dark or Console White, matching the Windows app mode",
                Swatch1 = ThemeManager.Brush("#0E1220"), Swatch2 = ThemeManager.Brush("#F6F8FC"), IsCurrent = ThemeManager.CurrentId == ThemeManager.Auto,
            },
        };
        list.AddRange(ThemeManager.Themes.Select(t => new ThemeChoice
        {
            Id = t.Id, Name = t.Name, Description = t.Description, Swatch1 = t.Swatch1, Swatch2 = t.Swatch2, IsCurrent = ThemeManager.CurrentId == t.Id,
        }));
        ThemeList.ItemsSource = list;
    }

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void ShowQueueHint() => ShowToast("Added to the queue. Open Queue to follow it.");

    private void Status_Click(object sender, MouseButtonEventArgs e) => _vm.Page = "queue";

    // ------------------------------------------------------------------ library loading

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            _vm.Page = "library";
            _ = AddPathsAsync(paths, selectThese: paths.Length == 1 ? paths : null);
        }
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.PickFiles(this, "Add packages", Dialogs.PkgFilter);
        if (files.Length > 0) _ = AddPathsAsync(files, selectThese: files.Length == 1 ? files : null);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folders = Dialogs.PickFolders(this, "Add every package in these folders");
        if (folders.Length > 0) _ = AddPathsAsync(folders, null);
    }

    /// <summary>Inspects a file, trying the user's saved passcodes when the default does not open it.</summary>
    private static PackageInfo InspectWithKeys(string path, IReadOnlyList<string> passcodes)
    {
        var info = PackageInspector.Inspect(path);
        if (info.Error != null || info.KeyState != KeyState.Locked || info.Format != PackageFormat.Ps4) return info;
        foreach (string pass in passcodes)
        {
            var again = PackageInspector.Inspect(path, pass);
            if (again.KeyState != KeyState.Locked) return again;
        }
        return info;
    }

    private async Task AddPathsAsync(IEnumerable<string> paths, IReadOnlyList<string>? selectThese)
    {
        var input = paths.ToList();
        bool recursive = App.Settings.ScanSubfolders;
        var passcodes = App.Settings.Passcodes.Where(p => p.Length == 32).ToList();
        var known = new HashSet<string>(_vm.Packages.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
        _vm.IsLoading = true;
        _vm.RaiseLibrary();
        int added = 0, unreadable = 0;
        try
        {
            var files = await Task.Run(() => PackageScanner.Expand(input, recursive).Where(f => !known.Contains(f)).ToList());
            if (files.Count == 0 && input.Count > 0 && added == 0)
            {
                bool already = input.Any(i => known.Contains(i));
                ShowToast(already ? "Already in the library." : "No .pkg files were found there.");
            }
            // Inspect in small parallel batches and show results as they arrive
            const int batch = 8;
            for (int i = 0; i < files.Count; i += batch)
            {
                var slice = files.Skip(i).Take(batch).ToList();
                var infos = await Task.Run(() => slice.AsParallel().AsOrdered().Select(f => InspectWithKeys(f, passcodes)).ToList());
                foreach (var info in infos)
                {
                    _vm.Packages.Add(new PackageItem(info));
                    added++;
                    if (info.Error != null) unreadable++;
                }
            }
        }
        catch (Exception ex)
        {
            ShowToast("Could not read that location: " + ex.Message);
        }
        finally
        {
            _vm.IsLoading = false;
            _vm.RaiseLibrary();
        }
        if (added > 0)
        {
            if (selectThese is { Count: > 0 })
            {
                var wanted = new HashSet<string>(selectThese.Select(p => { try { return Path.GetFullPath(p); } catch { return p; } }), StringComparer.OrdinalIgnoreCase);
                var items = _vm.Packages.Where(p => wanted.Contains(p.Path)).ToList();
                if (items.Count > 0)
                {
                    PackageList.SelectedItems.Clear();
                    foreach (var it in items) PackageList.SelectedItems.Add(it);
                    PackageList.ScrollIntoView(items[0]);
                }
            }
            if (unreadable > 0) ShowToast($"Added {added} package{(added == 1 ? "" : "s")}; {unreadable} could not be read (filter: Problems).");
        }
        if (_extractHereOnLoad)
        {
            _extractHereOnLoad = false;
            var targets = SelectedItems();
            if (targets.Count > 0) QueueExtraction(targets, new OutputPlan(), DefaultExtractOptions());
        }
    }

    private void RefreshSelected()
    {
        var passcodes = App.Settings.Passcodes.Where(p => p.Length == 32).ToList();
        foreach (var item in SelectedItems())
            item.Update(InspectWithKeys(item.Path, passcodes));
        _vm.SetSelection(SelectedItems());
        _vm.RaiseLibrary();
    }

    private void ApplyViewMode()
    {
        if (_vm.IsTileView)
        {
            PackageList.ItemTemplate = (DataTemplate)FindResource("PackageTile");
            PackageList.ItemContainerStyle = (Style)FindResource("TileItem");
            var factory = new FrameworkElementFactory(typeof(WrapPanel));
            PackageList.ItemsPanel = new ItemsPanelTemplate(factory);
        }
        else
        {
            PackageList.ItemTemplate = (DataTemplate)FindResource("PackageRow");
            PackageList.ItemContainerStyle = (Style)FindResource("RowItem");
            PackageList.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        }
    }

    // ------------------------------------------------------------------ selection

    private List<PackageItem> SelectedItems() => PackageList.SelectedItems.Cast<PackageItem>().ToList();

    /// <summary>The selection, or the whole visible list when nothing is selected.</summary>
    private List<PackageItem> SelectedOrAll()
    {
        var sel = SelectedItems();
        return sel.Count > 0 ? sel : _vm.View.Cast<PackageItem>().ToList();
    }

    private void PackageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _vm.SetSelection(SelectedItems());
        OnTabChanged();
    }

    private void PackageList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.Selected != null && e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(PackageList, d) != null)
            Extract_Click(sender, e);
    }

    private void PackageList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { Remove_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Enter && _vm.Selected != null) { Extract_Click(sender, e); e.Handled = true; }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => PackageList.SelectAll();

    private void ClearLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Packages.Count == 0) return;
        if (!Dialogs.Confirm(this, "Clear the list", "This only empties the list in PkgForge. No file is deleted.", "Clear list")) return;
        _vm.Packages.Clear();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in SelectedItems()) _vm.Packages.Remove(item);
    }

    private void PackageMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            foreach (var mi in menu.Items.OfType<MenuItem>()) mi.IsEnabled = SelectedItems().Count > 0;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (PackageList.ContextMenu is not ContextMenu menu || sender is not Button b) return;
        menu.PlacementTarget = b;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void CopyTitleId_Click(object sender, RoutedEventArgs e) => CopyJoined(p => p.Info.TitleId, "Title ID");
    private void CopyContentId_Click(object sender, RoutedEventArgs e) => CopyJoined(p => p.Info.ContentId, "Content ID");
    private void CopyPath_Click(object sender, RoutedEventArgs e) => CopyJoined(p => p.Path, "Path");

    private void CopyJoined(Func<PackageItem, string> pick, string what)
    {
        var values = SelectedItems().Select(pick).Where(v => v.Length > 0).ToList();
        if (values.Count == 0) return;
        Shell.Copy(string.Join(Environment.NewLine, values));
        ShowToast(what + " copied.");
    }

    private void ShowInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItems().FirstOrDefault() is { } item) Shell.Reveal(item.Path);
    }

    // ------------------------------------------------------------------ detail tabs

    private void OnTabChanged()
    {
        var item = _vm.Selected;
        if (item == null) return;
        if (_vm.TabFiles && _vm.TreeRoots == null) _ = LoadTreeAsync(item);
        if (_vm.TabOnline && App.Settings.AutoOnlineLookup && !item.Online.Loaded && !item.Online.IsBusy && item.Info.Error == null)
            _ = item.Online.LookupAsync();
    }

    private async Task LoadTreeAsync(PackageItem item)
    {
        int request = ++_treeRequest;
        if (!item.IsExtractable)
        {
            _vm.TreeStatus = item.Info.LockReason ?? item.Info.Error ?? "The file list is not available for this package.";
            _vm.TreeRoots = new List<TreeNode>();
            return;
        }
        _vm.TreeStatus = "Reading the file list…";
        try
        {
            string? passcode = item.Info.Passcode;
            var root = await Task.Run(() => PackageBrowser.List(item.Path, passcode));
            if (request != _treeRequest || !ReferenceEquals(_vm.Selected, item)) return;
            _vm.TreeRoots = root.Children.Select(TreeNode.From).ToList();
            _vm.TreeStatus = $"{root.FileCount:N0} files  ·  {Format.Size(root.Size)}  (entries from the package body are listed under Entries)";
        }
        catch (Exception ex)
        {
            if (request != _treeRequest) return;
            _vm.TreeRoots = new List<TreeNode>();
            _vm.TreeStatus = ex.Message;
        }
    }

    private void ExtractNode_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } item || FileTree.SelectedItem is not TreeNode node)
        {
            ShowToast("Select a file or folder in the tree first.");
            return;
        }
        string? folder = Dialogs.PickFolder(this, $"Extract \"{node.Name}\" to…", App.Settings.OutputFolder);
        if (folder == null) return;
        App.Settings.OutputFolder = folder;
        var options = DefaultExtractOptions();
        options.Only = new[] { node.Path };
        options.SystemEntries = false;
        options.WriteGp4 = false;
        options.Passcode = item.Info.Passcode;
        EnqueueExtract(item, folder, options, $"Extract {node.Name}");
        ShowQueueHint();
    }

    private void TryKey_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } item) return;
        string? text = Dialogs.Prompt(this, "Open with a passcode or key",
            "Enter this package's 32-character passcode, or its EKPFS key as 64 hexadecimal characters. A passcode that works is remembered for other packages.",
            "", "Passcode (32 characters) or EKPFS (64 hex)", "Try it");
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();
        PackageInfo info;
        if (text.Length == 32) info = PackageInspector.Inspect(item.Path, text);
        else if (Format.ParseHex(text) is { Length: 32 } key) info = PackageInspector.Inspect(item.Path, null, key);
        else { Dialogs.Message(this, "Not a passcode or key", "A passcode has exactly 32 characters; an EKPFS key has 64 hexadecimal characters."); return; }

        if (info.CanExtractFiles)
        {
            item.Update(info);
            if (text.Length == 32 && !App.Settings.Passcodes.Contains(text)) { App.Settings.Passcodes.Add(text); RefreshSettingsPage(); }
            _vm.SetSelection(SelectedItems());
            ShowToast("The package opened with that " + (text.Length == 32 ? "passcode." : "key (used for this session only)."));
        }
        else
        {
            Dialogs.Message(this, "That did not open the package", "The passcode or key does not match this package.");
        }
    }

    private void LookupOnline_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } item) { ShowToast("Select one package first."); return; }
        _vm.Tab = "online";
        if (!item.Online.IsBusy) _ = item.Online.LookupAsync();
    }

    private void OnlineBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = _vm.OnlinePage.LookupAsync(); }
    }

    // ------------------------------------------------------------------ extraction

    private static ExtractOptions DefaultExtractOptions() => new()
    {
        Files = App.Settings.ExtractFiles,
        SystemEntries = App.Settings.ExtractSystem,
        WriteGp4 = App.Settings.WriteGp4,
        Existing = App.Settings.Existing,
        Threads = App.Settings.Threads,
    };

    private void Extract_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) { ShowToast("Select one or more packages first."); return; }
        var dialog = new ExtractDialog(items.Select(i => i.Info).ToList()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        QueueExtraction(items, dialog.Plan, dialog.Options);
    }

    private void ExtractHere_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count > 0) QueueExtraction(items, new OutputPlan(), DefaultExtractOptions());
    }

    private void QueueExtraction(IReadOnlyList<PackageItem> items, OutputPlan plan, ExtractOptions options)
    {
        List<PlannedOutput> steps;
        try
        {
            steps = OutputPlanner.Resolve(items.Where(i => i.Info.Error == null).Select(i => i.Info), plan);
        }
        catch (Exception ex)
        {
            Dialogs.Message(this, "Cannot extract", ex.Message, isError: true);
            return;
        }
        if (steps.Count == 0) { ShowToast("None of the selected files is a readable package."); return; }
        var byPath = items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps)
        {
            var o = new ExtractOptions
            {
                Files = options.Files, SystemEntries = options.SystemEntries, WriteGp4 = options.WriteGp4, RawEntries = options.RawEntries,
                Existing = options.Existing, Threads = options.Threads, Only = options.Only,
                Passcode = options.Passcode ?? step.Package.Passcode, Ekpfs = options.Ekpfs,
            };
            EnqueueExtract(byPath[step.Package.Path], step.OutputDirectory, o, null);
        }
        ShowToast(steps.Count == 1 ? "Extraction queued." : $"{steps.Count} extractions queued.");
    }

    private void EnqueueExtract(PackageItem item, string outputDirectory, ExtractOptions options, string? title)
    {
        string path = item.Path;
        App.Jobs.Enqueue(new Job(title ?? "Extract " + item.DisplayTitle, $"{item.FileName}  →  {outputDirectory}", "", (job, ct) =>
        {
            job.Log($"Source: {path}");
            job.Log($"Output: {outputDirectory}");
            var r = Extractor.Extract(path, outputDirectory, options, job.Reporter, ct);
            foreach (var w in r.Warnings) job.Log("Note: " + w);
            string stats = $"{r.FilesWritten:N0} files, {Format.Size(r.BytesWritten)} in {Format.Duration(r.Elapsed)}" + (r.FilesSkipped > 0 ? $", {r.FilesSkipped:N0} skipped" : "");
            return r.Status switch
            {
                ExtractStatus.Completed => new JobResult(JobState.Done, "Extracted " + stats + (r.Gp4Path != null ? " · project written" : ""), outputDirectory),
                ExtractStatus.CompletedWithWarnings => new JobResult(JobState.Warning, $"Extracted {stats} · {r.Warnings.Count} note{(r.Warnings.Count == 1 ? "" : "s")} in the log", outputDirectory),
                ExtractStatus.MetadataOnly => new JobResult(JobState.Warning, $"Only metadata was extracted ({r.FilesWritten:N0} files). {r.Warnings.FirstOrDefault()}", outputDirectory),
                ExtractStatus.Cancelled => new JobResult(JobState.Cancelled, "Cancelled."),
                _ => new JobResult(JobState.Failed, r.Error ?? "Extraction failed."),
            };
        }));
    }

    private void OnJobFinished(Job job)
    {
        if (App.Settings.OpenFolderWhenDone && job.State is JobState.Done or JobState.Warning && job.OutputPath is string p && job.Glyph == "")
            Shell.Reveal(p);
        if (!IsActive || _vm.Page != "queue")
            ShowToast($"{job.Title}: {job.StateText.ToLowerInvariant()}");
    }

    // ------------------------------------------------------------------ validate / rebuild / merge / rename / export / join

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) { ShowToast("Select one or more packages first."); return; }
        foreach (var item in items)
        {
            string path = item.Path;
            App.Jobs.Enqueue(new Job("Validate " + item.DisplayTitle, item.FileName, "", (job, ct) =>
            {
                var report = PackageValidator.Validate(path, job.Reporter, ct);
                foreach (var i in report.Items)
                    job.Log($"[{(i.Outcome == ValidationOutcome.Ok ? "ok" : i.Outcome == ValidationOutcome.Failed ? "FAIL" : "n/a")}] {i.Name} @0x{i.Location:X}{(i.Detail != null ? " - " + i.Detail : "")}");
                if (report.Cancelled) return new JobResult(JobState.Cancelled, "Cancelled.");
                if (report.Error != null) return new JobResult(JobState.Failed, report.Error);
                return new JobResult(report.Passed ? JobState.Done : JobState.Failed, report.Summary);
            }));
        }
        ShowToast(items.Count == 1 ? "Validation queued." : $"{items.Count} validations queued.");
    }

    private void Rebuild_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItems() is not { Count: 1 } one) { ShowToast("Select exactly one package to rebuild."); return; }
        var item = one[0];
        if (item.Info.Kind == PackageKind.Patch)
        {
            if (Dialogs.Confirm(this, "This is an update package",
                "An update cannot be rebuilt on its own: a standalone update must be tied to its base game in a way no open-source engine can produce yet.\n\nMerge it with the base game instead to get one package that installs already updated.",
                "Merge with base game…"))
                OpenMerge(null, new[] { item });
            return;
        }
        if (!item.IsExtractable && item.Info.KeyState != KeyState.NoImage)
        {
            Dialogs.Message(this, "This package cannot be rebuilt", item.Info.LockReason ?? item.Info.Error ?? "Its contents cannot be read.");
            return;
        }
        var dialog = new RebuildDialog(item.Info, null, Array.Empty<PackageInfo>()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var options = dialog.Options;
        string output = dialog.OutputPath;
        string path = item.Path;
        App.Jobs.Enqueue(new Job("Rebuild " + item.DisplayTitle, $"{item.FileName}  →  {output}", "", (job, ct) =>
        {
            var r = Rebuilder.Rebuild(path, output, options, job.Reporter, job.Log, ct);
            return RebuildOutcome(r, job, "Rebuilt");
        }));
        ShowQueueHint();
    }

    private JobResult RebuildOutcome(RebuildResult r, Job job, string verb)
    {
        foreach (var w in r.Warnings) job.Log("Note: " + w);
        if (!r.Succeeded)
            return new JobResult(r.Error == "Cancelled." ? JobState.Cancelled : JobState.Failed, r.Error ?? "Failed.");
        string built = r.OutputPath!;
        Dispatcher.BeginInvoke(() => _ = AddPathsAsync(new[] { built }, null));
        return new JobResult(r.Warnings.Count > 0 ? JobState.Warning : JobState.Done, $"{verb} {Path.GetFileName(built)} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}", built);
    }

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        var updates = items.Where(i => i.Info.Kind == PackageKind.Patch).ToList();
        var games = items.Where(i => i.Info.Kind is PackageKind.Game or PackageKind.App).ToList();
        // Prefer the selected game the updates actually belong to
        var baseItem = updates.Count > 0
            ? games.FirstOrDefault(g => g.Info.TitleId == updates[0].Info.TitleId && g.IsExtractable)
            : games.Count == 1 ? games[0] : null;
        if (baseItem != null) updates = updates.Where(u => u.Info.TitleId == baseItem.Info.TitleId).ToList();
        OpenMerge(baseItem, updates);
    }

    private void ToolMerge_Click(object sender, RoutedEventArgs e) => OpenMerge(null, Array.Empty<PackageItem>());

    private void OpenMerge(PackageItem? baseItem, IReadOnlyList<PackageItem> updates)
    {
        // Offer the matching game from the library when only updates were selected
        if (baseItem == null && updates.Count > 0)
            baseItem = _vm.Packages.FirstOrDefault(p => p.Info.Kind is PackageKind.Game or PackageKind.App && p.Info.TitleId == updates[0].Info.TitleId && p.IsExtractable);
        var dialog = new RebuildDialog(baseItem?.Info, "merge", updates.Select(u => u.Info).ToList()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var options = dialog.Options;
        string output = dialog.OutputPath;
        string basePath = dialog.BasePath;
        var updatePaths = dialog.UpdatePaths;
        App.Jobs.Enqueue(new Job("Merge " + Path.GetFileNameWithoutExtension(basePath), $"{updatePaths.Count} update{(updatePaths.Count == 1 ? "" : "s")}  →  {output}", "", (job, ct) =>
        {
            var r = Rebuilder.Merge(basePath, updatePaths, output, options, job.Reporter, job.Log, ct);
            return RebuildOutcome(r, job, "Merged into");
        }));
        ShowQueueHint();
    }

    private void ToolStandaloneUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (!PkgForge.Core.Build.StandaloneUpdateBuilder.IsAvailable)
        {
            Dialogs.Message(this, "Standalone update needs orbis-pub-cmd",
                "The leaked Sony publishing tool (orbis-pub-cmd) was not found, so a standalone update cannot be built here. Point the tools folder at it in Settings, or install the full app so the tools are bundled.");
            return;
        }
        var basePicked = Dialogs.PickFiles(this, "Choose the base game package the update is tied to",
            "Package (*.pkg)|*.pkg|All files (*.*)|*.*", multi: false);
        if (basePicked.Length != 1) return;
        string basePath = basePicked[0];

        var projPicked = Dialogs.PickFiles(this, "Choose the update project (.gp4) or the folder holding it",
            "Project or param.sfo (*.gp4;param.sfo)|*.gp4;param.sfo|All files (*.*)|*.*", multi: false);
        if (projPicked.Length != 1) return;
        string updateProject = projPicked[0];
        string? folderInput = null;
        if (Path.GetFileName(updateProject).Equals("param.sfo", StringComparison.OrdinalIgnoreCase))
        {
            string? sys = Path.GetDirectoryName(updateProject);
            folderInput = sys != null && Path.GetFileName(sys).Equals("sce_sys", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(sys) : null;
            if (folderInput == null)
            {
                Dialogs.Message(this, "Not a package folder", "Pick the param.sfo that sits in the sce_sys folder of the update tree, or a .gp4 project.");
                return;
            }
        }

        string? outDir = Dialogs.PickFolder(this, "Save the standalone update in…", App.Settings.OutputFolder);
        if (outDir == null) return;
        App.Settings.OutputFolder = outDir;
        string label = folderInput ?? updateProject;
        App.Jobs.Enqueue(new Job("Standalone update " + Path.GetFileNameWithoutExtension(basePath), $"{label}  →  {outDir}", "", (job, ct) =>
        {
            string project = updateProject;
            if (folderInput != null)
            {
                project = Gp4Writer.CreateFromFolder(folderInput, new Gp4FromFolderOptions { Type = LibOrbisPkg.GP4.VolumeType.pkg_ps4_patch });
                job.Log("Created project " + project);
            }
            var signing = App.Settings.DefaultSigning.Equals("retail", StringComparison.OrdinalIgnoreCase)
                ? PkgForge.Core.Keys.SigningMode.Retail : PkgForge.Core.Keys.SigningMode.Fake;
            var r = PkgForge.Core.Build.StandaloneUpdateBuilder.Build(new PkgForge.Core.Build.StandaloneUpdateOptions
            {
                BasePackage = basePath,
                UpdateProject = project,
                Output = outDir,
                Signing = signing,
            }, job.Reporter, job.Log, ct);
            foreach (var w in r.Warnings) job.Log("Note: " + w);
            if (!r.Succeeded) return new JobResult(r.Error == "Cancelled." ? JobState.Cancelled : JobState.Failed, r.Error ?? "Build failed.");
            string built = r.OutputPath!;
            Dispatcher.BeginInvoke(() => _ = AddPathsAsync(new[] { built }, null));
            return new JobResult(r.Warnings.Count > 0 ? JobState.Warning : JobState.Done, $"Built {Path.GetFileName(built)} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}", built);
        }));
        ShowQueueHint();
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedOrAll();
        if (items.Count == 0) { ShowToast("Add some packages first."); return; }
        var dialog = new RenameDialog(items.Select(i => i.Info).ToList()) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Applied == null) return;
        var passcodes = App.Settings.Passcodes.Where(p => p.Length == 32).ToList();
        foreach (var plan in dialog.Applied.Where(p => !p.Unchanged))
        {
            var item = items.FirstOrDefault(i => string.Equals(i.Path, plan.Package.Path, StringComparison.OrdinalIgnoreCase));
            if (item != null && File.Exists(plan.NewPath)) item.Update(InspectWithKeys(plan.NewPath, passcodes));
        }
        _vm.SetSelection(SelectedItems());
        ShowToast(dialog.ResultMessage);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedOrAll();
        if (items.Count == 0) { ShowToast("Add some packages first."); return; }
        string? file = Dialogs.PickSave(this, "Export the package list", "Spreadsheet (*.csv)|*.csv|JSON (*.json)|*.json", "packages.csv");
        if (file == null) return;
        try
        {
            var infos = items.Select(i => i.Info).ToList();
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) File.WriteAllText(file, PackageExport.ToJson(infos, includeDetails: true));
            else File.WriteAllText(file, PackageExport.ToCsv(infos), new UTF8Encoding(true));
            ShowToast($"Exported {infos.Count} package{(infos.Count == 1 ? "" : "s")} to {Path.GetFileName(file)}.");
        }
        catch (Exception ex)
        {
            Dialogs.Message(this, "Export failed", ex.Message, isError: true);
        }
    }

    private void Join_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItems().FirstOrDefault() is { } item) JoinParts(item.Path);
    }

    private void ToolJoin_Click(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.PickFiles(this, "Choose any part of the split set (name_0.pkg, name_1.pkg, …)", Dialogs.PkgFilter, multi: false);
        if (files.Length == 1) JoinParts(files[0]);
    }

    private void JoinParts(string anyPart)
    {
        var parts = PartJoiner.FindParts(anyPart);
        if (parts.Count == 0)
        {
            Dialogs.Message(this, "No split parts found", "Split downloads are named name_0.pkg, name_1.pkg and so on, all in one folder. This file is not part of such a set.");
            return;
        }
        string suggested = PartJoiner.DefaultOutput(parts);
        string? output = Dialogs.PickSave(this, $"Join {parts.Count} parts into…", Dialogs.PkgFilter, Path.GetFileName(suggested), Path.GetDirectoryName(suggested));
        if (output == null) return;
        App.Jobs.Enqueue(new Job("Join " + Path.GetFileName(output), $"{parts.Count} parts, {Format.Size(parts.Sum(p => new FileInfo(p).Length))}", "", (job, ct) =>
        {
            foreach (var p in parts) job.Log("Part: " + p);
            var (ok, message) = PartJoiner.Join(parts, output, job.Reporter, ct);
            if (ok) Dispatcher.BeginInvoke(() => _ = AddPathsAsync(new[] { output }, null));
            return new JobResult(ok ? (message.Contains("but", StringComparison.Ordinal) ? JobState.Warning : JobState.Done) : (ct.IsCancellationRequested ? JobState.Cancelled : JobState.Failed), message, ok ? output : null);
        }));
        ShowQueueHint();
    }

    // ------------------------------------------------------------------ tools

    private void ToolBuild_Click(object sender, RoutedEventArgs e)
    {
        var picked = Dialogs.PickFiles(this, "Choose a project (.gp4), or the param.sfo inside a prepared folder",
            "Project or param.sfo (*.gp4;param.sfo)|*.gp4;param.sfo|Projects (*.gp4)|*.gp4|param.sfo|param.sfo", multi: false);
        if (picked.Length != 1) return;
        string input = picked[0];
        string? folderInput = null;
        if (Path.GetFileName(input).Equals("param.sfo", StringComparison.OrdinalIgnoreCase))
        {
            // …\<folder>\sce_sys\param.sfo → build <folder>
            string? sys = Path.GetDirectoryName(input);
            folderInput = sys != null && Path.GetFileName(sys).Equals("sce_sys", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(sys) : null;
            if (folderInput == null)
            {
                Dialogs.Message(this, "Not a package folder", "Pick the param.sfo that sits in the sce_sys folder of the tree you want to build.");
                return;
            }
        }
        string? outDir = Dialogs.PickFolder(this, "Save the built package in…", App.Settings.OutputFolder);
        if (outDir == null) return;
        App.Settings.OutputFolder = outDir;
        string label = folderInput ?? input;
        App.Jobs.Enqueue(new Job("Build " + Path.GetFileName(label), $"{label}  →  {outDir}", "", (job, ct) =>
        {
            string gp4 = input;
            if (folderInput != null)
            {
                gp4 = Gp4Writer.CreateFromFolder(folderInput);
                job.Log("Created project " + gp4);
            }
            var r = PackageBuilder.Build(gp4, outDir, job.Log, job.Reporter, ct);
            foreach (var w in r.Warnings) job.Log("Note: " + w);
            if (!r.Succeeded) return new JobResult(r.Error == "Cancelled." ? JobState.Cancelled : JobState.Failed, r.Error ?? "Build failed.");
            string built = r.OutputPath!;
            Dispatcher.BeginInvoke(() => _ = AddPathsAsync(new[] { built }, null));
            return new JobResult(r.Warnings.Count > 0 ? JobState.Warning : JobState.Done, $"Built {Path.GetFileName(built)} ({Format.Size(r.Size)}) in {Format.Duration(r.Elapsed)}", built);
        }));
        ShowQueueHint();
    }

    private void ToolProject_Click(object sender, RoutedEventArgs e)
    {
        string? folder = Dialogs.PickFolder(this, "Choose the prepared folder (it must contain sce_sys\\param.sfo)");
        if (folder == null) return;
        try
        {
            string path = Gp4Writer.CreateFromFolder(folder);
            var project = Gp4Writer.Load(path);
            Dialogs.Message(this, "Project created", $"{path}\n\nType: {project.volume.Type}\nContent ID: {project.volume.Package.ContentId}\nFiles: {project.files.Items.Count:N0}\n\nBuild it from Tools → Build a package.");
        }
        catch (Exception ex)
        {
            Dialogs.Message(this, "Could not create a project", ex.Message, isError: true);
        }
    }

    private void ToolSfo_Click(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.PickFiles(this, "Open a param.sfo", "param.sfo (*.sfo)|*.sfo|All files (*.*)|*.*", multi: false);
        if (files.Length != 1) return;
        try
        {
            new SfoDialog(files[0]) { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            Dialogs.Message(this, "Could not open that file", ex.Message, isError: true);
        }
    }

    private void ToolCli_Click(object sender, RoutedEventArgs e)
    {
        var text = new StringWriter();
        new CliApp(text, TextWriter.Null, false, "pkgforge").Run(new[] { "help" });
        Dialogs.Message(this, "Command line", text + "\nRun the same PkgForge.exe with a command. After installing, the command is simply \"pkgforge\".");
    }

    // ------------------------------------------------------------------ queue page

    private void CancelAll_Click(object sender, RoutedEventArgs e) => App.Jobs.CancelAll();
    private void ClearFinished_Click(object sender, RoutedEventArgs e) => App.Jobs.ClearFinished();

    // ------------------------------------------------------------------ settings page

    private void RefreshSettingsPage()
    {
        PasscodeBox.Text = string.Join(Environment.NewLine, App.Settings.Passcodes);
        KeyEntriesBox.Text = string.Join(Environment.NewLine, App.Settings.KeyEntries);
        RetailKeyBox.Text = App.Settings.RetailKeyHex;
        Ps5RetailPasscodeBox.Text = App.Settings.Ps5RetailPasscode;
        Ps5PfsImageKeyBox.Text = App.Settings.Ps5PfsImageKeyHex;
        ExtraHostsBox.Text = string.Join(Environment.NewLine, App.Settings.ExtraHosts);
        SdkToolsBox.Text = App.Settings.SdkToolsFolder;
        SigningRetail.IsChecked = App.Settings.DefaultSigning.Equals("retail", StringComparison.OrdinalIgnoreCase);
        SigningFake.IsChecked = !SigningRetail.IsChecked;
        bool installed = Installer.IsInstalled, running = Installer.IsRunningInstalled;
        InstallStatus.Text = running
            ? $"PkgForge {Installer.Version} is installed and this is the installed copy ({Installer.InstallDirectory})."
            : installed
                ? $"PkgForge is installed in {Installer.InstallDirectory}. You are running a separate portable copy; \"Install for me\" replaces the installed copy with this one."
                : "You are running PkgForge portably: nothing is installed and this single file can be moved anywhere. Installing copies it to your user profile (no administrator rights needed) and adds the items ticked below.";
        InstallButton.Content = installed ? (running ? "Apply these options" : "Update the installed copy") : "Install for me";
        UninstallButton.IsEnabled = installed;
        OptShell.IsChecked = !installed || Installer.ExplorerMenuEnabled;
        AboutText.Text = $"PkgForge {Installer.Version} — one tool to view, extract, build, rebuild, merge and look up PS4 and PS5 packages.";
        SettingsPathText.Text = (App.Settings.IsPortable ? "Portable mode. Preferences: " : "Preferences: ") + App.Settings.FilePath;
    }

    private void SavePasscodes()
    {
        App.Settings.Passcodes = PasscodeBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length == 32).Distinct().ToList();
    }

    private void PasscodeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var lines = PasscodeBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int bad = lines.Count(l => l.Length != 32);
        SavePasscodes();
        if (bad > 0) ShowToast($"{bad} line{(bad == 1 ? " is" : "s are")} not 32 characters long and will be ignored.");
    }

    private void KeyEntriesBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.KeyEntries = KeyEntriesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Contains('=')).Distinct().ToList();
        App.ApplySettings();
    }

    private void RetailKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.RetailKeyHex = RetailKeyBox.Text.Trim();
        App.ApplySettings();
    }

    private void ExtraHostsBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.ExtraHosts = ExtraHostsBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        App.ApplySettings();
    }

    private void SdkToolsBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.SdkToolsFolder = SdkToolsBox.Text.Trim();
        App.ApplySettings();
    }

    private void Ps5RetailPasscodeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.Ps5RetailPasscode = Ps5RetailPasscodeBox.Text.Trim();
    }

    private void Ps5PfsImageKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        App.Settings.Ps5PfsImageKeyHex = Ps5PfsImageKeyBox.Text.Trim();
        App.ApplySettings();
    }

    private void Signing_Checked(object sender, RoutedEventArgs e)
    {
        if (SigningRetail == null || SigningFake == null) return;
        App.Settings.DefaultSigning = SigningRetail.IsChecked == true ? "retail" : "fake";
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string summary = Installer.Install(new InstallOptions
            {
                StartMenuShortcut = OptStartMenu.IsChecked == true,
                DesktopShortcut = OptDesktop.IsChecked == true,
                ExplorerMenu = OptShell.IsChecked == true,
                AddToPath = OptPath.IsChecked == true,
            });
            RefreshSettingsPage();
            Dialogs.Message(this, "Installed", summary + "\n\nYou can keep using this portable copy or start PkgForge from the Start menu.");
        }
        catch (Exception ex)
        {
            Dialogs.Message(this, "Installation failed", ex.Message, isError: true);
        }
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm(this, "Uninstall PkgForge", "This removes the installed copy, its shortcuts, the right-click menu entries and the \"pkgforge\" command. Your preferences and your package files are not touched.", "Uninstall"))
            return;
        bool wasRunningInstalled = Installer.IsRunningInstalled;
        string message = Installer.Uninstall(removeSettings: false);
        RefreshSettingsPage();
        Dialogs.Message(this, "Uninstalled", message);
        if (wasRunningInstalled) Close();
    }
}
