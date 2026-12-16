using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PkgForge.Core;
using PkgForge.Core.Build;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.App.Views;

/// <summary>Collects the choices for "rebuild with changes" and for "merge game with updates".</summary>
public partial class RebuildDialog : DialogWindow
{
    private readonly bool _merge;
    private PackageInfo? _base;
    private readonly ObservableCollection<PackageInfo> _updates = new();
    private bool _ready;
    private bool _outputEdited;

    public RebuildOptions Options { get; private set; } = new();
    public string OutputPath { get; private set; } = "";
    public string BasePath => _base?.Path ?? "";
    public List<string> UpdatePaths => _updates.Select(u => u.Path).ToList();

    public RebuildDialog(PackageInfo? source, string? mode, IReadOnlyList<PackageInfo> updates)
    {
        _merge = mode == "merge";
        _base = source;
        InitializeComponent();
        foreach (var u in updates) _updates.Add(u);
        UpdateList.ItemsSource = _updates;
        UpdateList.DisplayMemberPath = nameof(PackageInfo.FileName);
        _updates.CollectionChanged += (_, _) => Validate();

        if (_merge)
        {
            Title = "Merge game with updates";
            Intro.Text = "Builds ONE game package that already contains the updates, so it installs at the newest version. The base game and every update must be extractable (fake-signed, or opened with their passcode).";
            MergePanel.Visibility = Visibility.Visible;
            IconRow.Visibility = Visibility.Collapsed;
            GoButton.Content = "Merge";
            BaseBox.Text = source?.Path ?? "";
        }
        else
        {
            Title = "Rebuild " + (source!.Title.Length > 0 ? source.Title : source.FileName);
            Intro.Text = "Extracts the package, applies your changes and builds a new fake-signed package. The original file is not modified.";
        }
        ShowCurrent();
        _ready = true;
        SuggestOutput();
        Validate();
    }

    /// <summary>Shows the current values as hints so it is clear what "blank" keeps.</summary>
    private void ShowCurrent()
    {
        var p = _base;
        TitleBox.Tag = p == null || p.Title.Length == 0 ? "Keep" : p.Title;
        ContentIdBox.Tag = p == null || p.ContentId.Length == 0 ? "Keep" : p.ContentId;
        AppVerBox.Tag = _merge ? "From newest update" : (p?.AppVersion.Length > 0 ? p.AppVersion : "Keep");
    }

    private void SuggestOutput()
    {
        if (_outputEdited || _base == null) return;
        string dir = Path.GetDirectoryName(_base.Path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(_base.Path);
        string candidate = Path.Combine(dir, stem + (_merge ? " (merged).pkg" : " (rebuilt).pkg"));
        _ready = false;
        OutputBox.Text = PathSafety.MakeUnique(candidate, File.Exists);
        _ready = true;
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        if (ReferenceEquals(sender, OutputBox)) _outputEdited = true;
        if (ReferenceEquals(sender, BaseBox))
        {
            string path = BaseBox.Text.Trim().Trim('"');
            _base = File.Exists(path) ? PackageInspector.Inspect(path) : null;
            ShowCurrent();
            SuggestOutput();
        }
        Validate();
    }

    private void BrowseBase_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFiles(this, "Choose the base game package", Dialogs.PkgFilter, multi: false);
        if (f.Length == 1) BaseBox.Text = f[0];
    }

    private void AddUpdate_Click(object sender, RoutedEventArgs e)
    {
        foreach (string f in Dialogs.PickFiles(this, "Choose update packages", Dialogs.PkgFilter))
        {
            if (_updates.Any(u => string.Equals(u.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
            _updates.Add(PackageInspector.Inspect(f));
        }
    }

    private void RemoveUpdate_Click(object sender, RoutedEventArgs e)
    {
        foreach (var u in UpdateList.SelectedItems.Cast<PackageInfo>().ToList()) _updates.Remove(u);
    }

    private void BrowseOverlay_Click(object sender, RoutedEventArgs e)
    {
        string? folder = Dialogs.PickFolder(this, "Folder with files to add or replace", OverlayBox.Text);
        if (folder != null) OverlayBox.Text = folder;
    }

    private void BrowseIcon_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFiles(this, "Choose the new icon", "PNG images (*.png)|*.png", multi: false);
        if (f.Length == 1) IconBox.Text = f[0];
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        string current = OutputBox.Text.Trim();
        string? file = Dialogs.PickSave(this, "Save the new package as", Dialogs.PkgFilter,
            current.Length > 0 ? Path.GetFileName(current) : "package.pkg", current.Length > 0 ? Path.GetDirectoryName(current) : null);
        if (file != null) { OutputBox.Text = file; _outputEdited = true; }
    }

    private Dictionary<string, string?>? ParseParams(out string? error)
    {
        error = null;
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string raw in ParamsBox.Text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('-') && line.Length > 1 && !line.Contains('=')) { result[line[1..].Trim()] = null; continue; }
            int eq = line.IndexOf('=');
            if (eq <= 0) { error = $"\"{line}\" is not KEY=VALUE."; return null; }
            result[line[..eq].Trim()] = line[(eq + 1)..];
        }
        return result;
    }

    private string? Problem()
    {
        if (_merge)
        {
            if (_base == null) return "Choose the base game package.";
            if (_base.Error != null) return "Base game: " + _base.Error;
            if (_base.Kind is not (PackageKind.Game or PackageKind.App)) return $"The base is a {_base.KindName.ToLowerInvariant()}, not a game.";
            if (!_base.CanExtractFiles) return "Base game: " + (_base.LockReason ?? "its contents cannot be read.");
            if (_updates.Count == 0) return "Add at least one update package.";
            foreach (var u in _updates)
            {
                if (u.Error != null) return $"{u.FileName}: {u.Error}";
                if (!u.CanExtractFiles) return $"{u.FileName}: {u.LockReason ?? "its contents cannot be read."}";
                if (!string.Equals(u.TitleId, _base.TitleId, StringComparison.OrdinalIgnoreCase))
                    return $"{u.FileName} belongs to {u.TitleId}, but the base game is {_base.TitleId}.";
            }
        }
        string cid = ContentIdBox.Text.Trim();
        if (cid.Length > 0 && !SfoEditor.IsValidContentId(cid)) return "A content ID looks like UP0000-CUSA00000_00-ABCDEFGHIJKLMNOP (36 characters).";
        string ver = AppVerBox.Text.Trim();
        if (ver.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(ver, @"^\d\d\.\d\d$")) return "The app version is written like 01.05.";
        if (System.Text.Encoding.UTF8.GetByteCount(TitleBox.Text.Trim()) > 127) return "The title is too long (127 bytes at most).";
        string pass = NewPassBox.Text.Trim();
        if (pass.Length is > 0 and not 32) return "A passcode has exactly 32 characters.";
        ParseParams(out string? paramError);
        if (paramError != null) return paramError;
        string overlay = OverlayBox.Text.Trim();
        if (overlay.Length > 0 && !Directory.Exists(overlay)) return "The folder of replacement files does not exist.";
        string icon = IconBox.Text.Trim();
        if (icon.Length > 0 && !File.Exists(icon)) return "The icon file does not exist.";
        string output = OutputBox.Text.Trim();
        if (output.Length == 0) return "Choose where to save the new package.";
        if (!output.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase)) return "The output file name must end in .pkg.";
        if (_base != null && string.Equals(Path.GetFullPath(output), Path.GetFullPath(_base.Path), StringComparison.OrdinalIgnoreCase))
            return "Save under a different name: the original is never overwritten.";
        return null;
    }

    private void Validate()
    {
        if (!_ready) return;
        NoUpdates.Visibility = _updates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string? problem;
        try { problem = Problem(); }
        catch (Exception e) { problem = e.Message; }
        ProblemText.Text = problem ?? "";
        GoButton.IsEnabled = problem == null;

        long payload = (_base?.FileSize ?? 0) + _updates.Sum(u => u.FileSize);
        SpaceNote.Text = payload > 0
            ? $"Needs about {Format.Size(payload * 2)} free while working (extracted files plus the new package); the working files are removed afterwards unless kept."
            : "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        var o = new RebuildOptions
        {
            SourcePasscode = _base?.Passcode,
            KeepWorkDirectory = KeepBox.IsChecked == true,
            Threads = App.Settings.Threads,
        };
        string cid = ContentIdBox.Text.Trim();
        if (cid.Length > 0) o.NewContentId = cid;
        string pass = NewPassBox.Text.Trim();
        if (pass.Length == 32) o.NewPasscode = pass;
        if (OverlayBox.Text.Trim().Length > 0) o.OverlayFolder = OverlayBox.Text.Trim();
        if (IconBox.Text.Trim().Length > 0 && !_merge) o.IconFile = IconBox.Text.Trim();
        foreach (var (k, v) in ParseParams(out _) ?? new Dictionary<string, string?>()) o.SfoChanges[k] = v;
        if (TitleBox.Text.Trim().Length > 0) o.SfoChanges["TITLE"] = TitleBox.Text.Trim();
        if (AppVerBox.Text.Trim().Length > 0) o.SfoChanges["APP_VER"] = AppVerBox.Text.Trim();
        string output = OutputBox.Text.Trim();
        if (o.KeepWorkDirectory)
        {
            string work = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetFileNameWithoutExtension(output) + " (working files)");
            o.WorkDirectory = PathSafety.MakeUnique(work, Directory.Exists);
        }
        Options = o;
        OutputPath = output;
        DialogResult = true;
    }
}
