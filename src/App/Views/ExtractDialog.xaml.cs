using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PkgForge.Core;
using PkgForge.Core.Extract;
using PkgForge.Core.Model;
using PkgForge.Core.Util;

namespace PkgForge.App.Views;

public partial class ExtractDialog : DialogWindow
{
    private readonly IReadOnlyList<PackageInfo> _packages;
    private bool _ready;

    public OutputPlan Plan { get; private set; } = new();
    public ExtractOptions Options { get; private set; } = new();

    private sealed record PreviewRow(string Name, string Target, string? Note, Brush NoteBrush)
    {
        public bool HasNote => !string.IsNullOrEmpty(Note);
    }

    public ExtractDialog(IReadOnlyList<PackageInfo> packages)
    {
        _packages = packages;
        InitializeComponent();
        Title = packages.Count == 1 ? "Extract " + (packages[0].Title.Length > 0 ? packages[0].Title : packages[0].FileName) : $"Extract {packages.Count} packages";

        var s = App.Settings;
        (s.Destination == DestinationMode.ChosenFolder ? DestChosen : DestNext).IsChecked = true;
        (s.Layout == FolderLayout.Shared ? LayoutShared : LayoutSub).IsChecked = true;
        FolderBox.Text = s.ChosenFolder;
        TemplateBox.Text = string.IsNullOrWhiteSpace(s.FolderTemplate) ? NameTemplate.DefaultFolder : s.FolderTemplate;
        NewFolderBox.IsChecked = s.NewFolderIfExists;
        FilesBox.IsChecked = s.ExtractFiles;
        SysBox.IsChecked = s.ExtractSystem;
        Gp4Box.IsChecked = s.WriteGp4;
        PresetBox.ItemsSource = new[] { "Patterns…" }.Concat(NameTemplate.Presets).ToList();
        PresetBox.SelectedIndex = 0;
        ExistingBox.ItemsSource = new[] { "Replace it", "Keep it and skip the new one", "Keep both (number the new one)" };
        ExistingBox.SelectedIndex = s.Existing switch { ExistingPolicy.Skip => 1, ExistingPolicy.KeepBoth => 2, _ => 0 };
        _ready = true;
        Refresh();
    }

    private void Changed(object sender, RoutedEventArgs e) => Refresh();
    private void Template_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void FolderBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void FolderBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (_ready) DestChosen.IsChecked = true;
    }

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || PresetBox.SelectedIndex <= 0) return;
        TemplateBox.Text = (string)PresetBox.SelectedItem;
        LayoutSub.IsChecked = true;
        PresetBox.SelectedIndex = 0;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        string? folder = Dialogs.PickFolder(this, "Extract into…", FolderBox.Text);
        if (folder == null) return;
        FolderBox.Text = folder;
        DestChosen.IsChecked = true;
    }

    private OutputPlan ReadPlan() => new()
    {
        Destination = DestChosen.IsChecked == true ? DestinationMode.ChosenFolder : DestinationMode.NextToSource,
        ChosenFolder = FolderBox.Text.Trim(),
        Layout = LayoutShared.IsChecked == true ? FolderLayout.Shared : FolderLayout.SubfolderPerPackage,
        FolderTemplate = TemplateBox.Text.Trim(),
        NewFolderIfExists = NewFolderBox.IsChecked == true,
    };

    private void Refresh()
    {
        if (!_ready) return;
        var plan = ReadPlan();
        var muted = (Brush)FindResource("FaintBrush");
        var warn = (Brush)FindResource("WarningBrush");
        var rows = new List<PreviewRow>();
        bool ok = true;
        string? problem = null;

        bool anything = FilesBox.IsChecked == true || SysBox.IsChecked == true || RawBox.IsChecked == true;
        if (!anything) { ok = false; problem = "Tick at least one thing to extract."; }
        string pass = PasscodeBox.Text.Trim();
        if (pass.Length is > 0 and not 32) { ok = false; problem = "A passcode has exactly 32 characters."; }

        var readable = _packages.Where(p => p.Error == null).ToList();
        foreach (var bad in _packages.Where(p => p.Error != null))
            rows.Add(new PreviewRow(bad.FileName, "skipped", bad.Error, warn));

        if (plan.Destination == DestinationMode.ChosenFolder && string.IsNullOrWhiteSpace(plan.ChosenFolder))
        {
            ok = false;
            problem ??= "Choose the destination folder.";
            foreach (var p in readable) rows.Add(new PreviewRow(p.FileName, "(choose a folder)", null, muted));
        }
        else
        {
            try
            {
                var steps = OutputPlanner.Resolve(readable, plan);
                bool wantsFiles = FilesBox.IsChecked == true;
                foreach (var step in steps)
                {
                    string? note = step.Note;
                    Brush brush = muted;
                    if (wantsFiles && !step.Package.CanExtractFiles && step.Package.KeyState != KeyState.NoImage)
                    {
                        note = "Only metadata can be extracted: " + (step.Package.LockReason ?? "the contents are locked.");
                        brush = warn;
                    }
                    rows.Add(new PreviewRow(step.Package.FileName, step.OutputDirectory, note, brush));
                }
                long need = wantsFiles ? readable.Where(p => p.CanExtractFiles).Sum(p => p.ImageSize) : 0;
                SpaceText.Text = DescribeSpace(steps, need);
            }
            catch (Exception e)
            {
                ok = false;
                problem ??= e.Message;
            }
        }
        if (readable.Count == 0) { ok = false; problem ??= "None of the selected files is a readable package."; }

        PreviewList.ItemsSource = rows;
        PreviewHeading.Text = problem ?? (readable.Count == 1 ? "1 package → 1 folder" : $"{readable.Count} packages → {rows.Select(r => r.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count()} folder(s)");
        PreviewHeading.Foreground = problem != null ? warn : (Brush)FindResource("TextBrush");
        if (problem != null) SpaceText.Text = "";
        GoButton.IsEnabled = ok;
        GoButton.Content = readable.Count > 1 ? $"Extract {readable.Count} packages" : "Extract";
        TemplateBox.IsEnabled = NewFolderBox.IsEnabled = PresetBox.IsEnabled = LayoutSub.IsChecked == true;
    }

    private static string DescribeSpace(List<PlannedOutput> steps, long need)
    {
        if (need <= 0) return "";
        var drives = steps.Select(s => Path.GetPathRoot(s.OutputDirectory) ?? "").Where(r => r.Length > 0 && !r.StartsWith(@"\\")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string text = $"About {Format.Size(need)} will be written.";
        if (drives.Count == 1)
        {
            try
            {
                long free = new DriveInfo(drives[0]).AvailableFreeSpace;
                text += $"  {Format.Size(free)} free on {drives[0]}";
                if (free < need) text += "  — not enough space!";
            }
            catch { /* unknown drive */ }
        }
        return text;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        Plan = ReadPlan();
        string pass = PasscodeBox.Text.Trim();
        Options = new ExtractOptions
        {
            Files = FilesBox.IsChecked == true,
            SystemEntries = SysBox.IsChecked == true,
            WriteGp4 = Gp4Box.IsChecked == true,
            RawEntries = RawBox.IsChecked == true,
            Existing = ExistingBox.SelectedIndex switch { 1 => ExistingPolicy.Skip, 2 => ExistingPolicy.KeepBoth, _ => ExistingPolicy.Overwrite },
            Passcode = pass.Length == 32 ? pass : null,
            Threads = App.Settings.Threads,
        };
        if (RememberBox.IsChecked == true)
        {
            var s = App.Settings;
            s.Destination = Plan.Destination;
            s.ChosenFolder = Plan.ChosenFolder ?? "";
            s.Layout = Plan.Layout;
            s.FolderTemplate = Plan.FolderTemplate;
            s.NewFolderIfExists = Plan.NewFolderIfExists;
            s.ExtractFiles = Options.Files;
            s.ExtractSystem = Options.SystemEntries;
            s.WriteGp4 = Options.WriteGp4;
            s.Existing = Options.Existing;
        }
        DialogResult = true;
    }
}
