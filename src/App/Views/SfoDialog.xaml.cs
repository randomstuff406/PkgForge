using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LibOrbisPkg.SFO;
using PkgForge.App.Infrastructure;
using PkgForge.Core;

namespace PkgForge.App.Views;

/// <summary>A small editor for param.sfo files.</summary>
public partial class SfoDialog : DialogWindow
{
    private sealed class Row : ObservableObject
    {
        private string _value = "";
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "";
        public string? Meaning { get; init; }
        public string Value { get => _value; set => Set(ref _value, value); }
    }

    private readonly string _path;
    private ParamSfo _sfo;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

    public SfoDialog(string path)
    {
        _path = path;
        _sfo = SfoEditor.Load(path);
        InitializeComponent();
        PathText.Text = path;
        Rows.ItemsSource = _rows;
        Reload();
    }

    private void Reload()
    {
        _rows.Clear();
        foreach (var f in SfoEditor.Describe(_sfo))
        {
            _rows.Add(new Row
            {
                Name = f.Name,
                Kind = f.Type == "int" ? "number" : $"text · up to {Math.Max(0, f.MaxLength - 1)} bytes",
                Meaning = f.Meaning,
                Value = f.Type == "int" && uint.TryParse(f.Value, out _) == false && int.TryParse(f.Value, out int n) ? $"0x{unchecked((uint)n):X8}" : f.Value,
            });
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Row row })
        {
            _rows.Remove(row);
            _deleted.Add(row.Name);
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        string name = NewName.Text.Trim(), value = NewValue.Text;
        if (name.Length == 0) { ProblemText.Text = "Enter a key name."; return; }
        if (_rows.Any(r => r.Name == name)) { ProblemText.Text = $"{name} is already in the list."; return; }
        try
        {
            // Apply to a scratch copy first so a bad value is reported without changing anything
            var copy = ParamSfo.Deserialize(_sfo.Serialize());
            SfoEditor.Set(copy, name, value);
            var f = SfoEditor.Describe(copy).First(x => x.Name == name);
            _rows.Add(new Row { Name = name, Kind = f.Type == "int" ? "number" : $"text · up to {Math.Max(0, f.MaxLength - 1)} bytes", Value = value });
            _deleted.Remove(name);
            NewName.Text = "";
            NewValue.Text = "";
            ProblemText.Text = "";
        }
        catch (Exception ex)
        {
            ProblemText.Text = ex.Message;
        }
    }

    /// <summary>Builds the edited file in memory. Returns null (with a message shown) when a value is invalid.</summary>
    private ParamSfo? Build()
    {
        try
        {
            var copy = ParamSfo.Deserialize(_sfo.Serialize());
            foreach (string name in _deleted) SfoEditor.Remove(copy, name);
            foreach (var row in _rows) SfoEditor.Set(copy, row.Name, row.Value);
            ProblemText.Text = "";
            return copy;
        }
        catch (Exception ex)
        {
            ProblemText.Text = ex.Message;
            return null;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var built = Build();
        if (built == null) return;
        try
        {
            // Keep one backup of the file as it was before the first save
            string backup = _path + ".bak";
            if (!File.Exists(backup)) File.Copy(_path, backup);
            SfoEditor.Save(built, _path);
            _sfo = built;
            _deleted.Clear();
            Reload();
            ProblemText.Text = "";
            (Owner as MainWindow)?.ShowToast("param.sfo saved (the original is kept as param.sfo.bak).");
        }
        catch (Exception ex)
        {
            ProblemText.Text = ex.Message;
        }
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        var built = Build();
        if (built == null) return;
        string? file = Dialogs.PickSave(this, "Save param.sfo as", "param.sfo (*.sfo)|*.sfo", "param.sfo", Path.GetDirectoryName(_path));
        if (file == null) return;
        try
        {
            SfoEditor.Save(built, file);
            (Owner as MainWindow)?.ShowToast("Saved " + file);
        }
        catch (Exception ex)
        {
            ProblemText.Text = ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
