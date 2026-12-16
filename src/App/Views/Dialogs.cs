using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace PkgForge.App.Views;

/// <summary>Base class for the app's own themed dialogs.</summary>
public class DialogWindow : Window
{
    public DialogWindow()
    {
        Style = (Style)Application.Current.FindResource("DialogWindowStyle");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => Close()));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
    }
}

/// <summary>Message boxes and file pickers in the app's style.</summary>
public static class Dialogs
{
    private static Window? Owner(Window? owner) => owner is { IsLoaded: true } ? owner : null;

    private static DialogWindow Build(Window? owner, string title, string message, bool isError, out StackPanel buttons, UIElement? extra = null)
    {
        var text = new TextBox
        {
            Text = message,
            Style = (Style)Application.Current.FindResource("Selectable"),
            Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("MutedBrush"),
            FontSize = 13.5,
        };
        var scroll = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 380 };
        buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(22, 6, 22, 20) };
        if (isError)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "",
                Style = (Style)Application.Current.FindResource("Icon"),
                FontSize = 24,
                Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("DangerBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 10),
            });
        }
        panel.Children.Add(scroll);
        if (extra != null) panel.Children.Add(extra);
        panel.Children.Add(buttons);
        var w = new DialogWindow
        {
            Title = title,
            Content = panel,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Owner = Owner(owner),
        };
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w;
    }

    public static void Message(Window? owner, string title, string message, bool isError = false)
    {
        var w = Build(owner, title, message, isError, out var buttons);
        var ok = new Button { Content = "OK", MinWidth = 96, IsDefault = true, Style = (Style)Application.Current.FindResource("Primary") };
        ok.Click += (_, _) => w.Close();
        buttons.Children.Add(ok);
        w.ShowDialog();
    }

    public static bool Confirm(Window? owner, string title, string message, string yes = "Continue", string no = "Cancel")
    {
        var w = Build(owner, title, message, false, out var buttons);
        bool result = false;
        var cancel = new Button { Content = no, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.Click += (_, _) => w.Close();
        var ok = new Button { Content = yes, MinWidth = 96, IsDefault = true, Style = (Style)Application.Current.FindResource("Primary") };
        ok.Click += (_, _) => { result = true; w.Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        w.ShowDialog();
        return result;
    }

    /// <summary>Asks for one line of text. Returns null when cancelled.</summary>
    public static string? Prompt(Window? owner, string title, string message, string initial = "", string hint = "", string ok = "OK")
    {
        var box = new TextBox { Text = initial, Tag = hint, Margin = new Thickness(0, 14, 0, 0) };
        var w = Build(owner, title, message, false, out var buttons, box);
        string? result = null;
        var cancel = new Button { Content = "Cancel", MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.Click += (_, _) => w.Close();
        var accept = new Button { Content = ok, MinWidth = 96, IsDefault = true, Style = (Style)Application.Current.FindResource("Primary") };
        accept.Click += (_, _) => { result = box.Text; w.Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        w.ShowDialog();
        return result;
    }

    public static string? PickFolder(Window? owner, string title, string? initial = null)
    {
        var d = new OpenFolderDialog { Title = title };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) d.InitialDirectory = initial;
        return d.ShowDialog(Owner(owner)) == true ? d.FolderName : null;
    }

    public static string[] PickFolders(Window? owner, string title)
    {
        var d = new OpenFolderDialog { Title = title, Multiselect = true };
        return d.ShowDialog(Owner(owner)) == true ? d.FolderNames : Array.Empty<string>();
    }

    public static string[] PickFiles(Window? owner, string title, string filter, bool multi = true)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter, Multiselect = multi, CheckFileExists = true };
        return d.ShowDialog(Owner(owner)) == true ? d.FileNames : Array.Empty<string>();
    }

    public static string? PickSave(Window? owner, string title, string filter, string suggestedName, string? initialDirectory = null)
    {
        var d = new SaveFileDialog { Title = title, Filter = filter, FileName = suggestedName, OverwritePrompt = true };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)) d.InitialDirectory = initialDirectory;
        return d.ShowDialog(Owner(owner)) == true ? d.FileName : null;
    }

    public const string PkgFilter =
        "PlayStation packages (*.pkg;*.exfat;*.ffpkg;*.ffpfsc)|*.pkg;*.exfat;*.ffpkg;*.ffpfsc|All files (*.*)|*.*";
}
