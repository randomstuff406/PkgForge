using System.IO;
using System.Windows;
using System.Windows.Controls;
using PkgForge.Core;
using PkgForge.Core.Model;

namespace PkgForge.App.Views;

public partial class RenameDialog : DialogWindow
{
    private readonly IReadOnlyList<PackageInfo> _packages;
    private List<RenamePlan> _plans = new();
    private bool _ready;

    /// <summary>The plan that was carried out, or null when the dialog was cancelled.</summary>
    public List<RenamePlan>? Applied { get; private set; }
    public string ResultMessage { get; private set; } = "";

    private sealed record Row(string Old, string New, string? Note)
    {
        public bool HasNote => !string.IsNullOrEmpty(Note);
    }

    private sealed record TokenRow(string Token, string Description);

    public RenameDialog(IReadOnlyList<PackageInfo> packages)
    {
        _packages = packages;
        InitializeComponent();
        Title = packages.Count == 1 ? "Rename package" : $"Rename {packages.Count} packages";
        TokenList.ItemsSource = NameTemplate.Tokens.Select(t => new TokenRow(t.Token, t.Description)).ToList();
        PresetBox.ItemsSource = new[] { "Patterns…" }.Concat(NameTemplate.Presets.Skip(1)).ToList();
        PresetBox.SelectedIndex = 0;
        TemplateBox.Text = string.IsNullOrWhiteSpace(App.Settings.RenameTemplate) ? NameTemplate.DefaultRename : App.Settings.RenameTemplate;
        _ready = true;
        Refresh();
    }

    private void Template_Changed(object sender, TextChangedEventArgs e) => Refresh();

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || PresetBox.SelectedIndex <= 0) return;
        TemplateBox.Text = (string)PresetBox.SelectedItem;
        PresetBox.SelectedIndex = 0;
    }

    private void Token_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string token }) return;
        int caret = TemplateBox.CaretIndex;
        TemplateBox.Text = TemplateBox.Text.Insert(caret, token);
        TemplateBox.CaretIndex = caret + token.Length;
        TemplateBox.Focus();
    }

    private void Refresh()
    {
        if (!_ready) return;
        _plans = PackageRenamer.Plan(_packages, TemplateBox.Text);
        PreviewList.ItemsSource = _plans.Select(p => new Row(
            p.Package.FileName,
            p.Unchanged ? (p.Problem == null ? "(already has this name)" : "(left as is)") : Path.GetFileName(p.NewPath),
            p.Problem)).ToList();
        int changes = _plans.Count(p => !p.Unchanged);
        SummaryText.Text = changes == 0 ? "Nothing would change." : $"{changes} of {_plans.Count} file{(_plans.Count == 1 ? "" : "s")} will be renamed. Files stay in their folders.";
        GoButton.IsEnabled = changes > 0;
        GoButton.Content = changes > 1 ? $"Rename {changes} files" : "Rename";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        var (renamed, errors) = PackageRenamer.Apply(_plans);
        App.Settings.RenameTemplate = TemplateBox.Text;
        Applied = _plans;
        ResultMessage = errors.Count == 0 ? $"{renamed} file{(renamed == 1 ? "" : "s")} renamed." : $"{renamed} renamed, {errors.Count} failed.";
        if (errors.Count > 0)
            Dialogs.Message(this, "Some files could not be renamed", string.Join("\n", errors), isError: true);
        DialogResult = true;
    }
}
