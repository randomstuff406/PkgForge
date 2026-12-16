using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PkgForge.App.Infrastructure;

/// <summary>
/// Options for the self-capture mode used to produce documentation screenshots and to check the UI
/// without a person at the screen:
/// PkgForge.exe [paths] --snapshot out.png [--theme id] [--page name] [--tab name] [--select n|all]
///              [--view list|tiles] [--dialog extract|rebuild|merge|rename] [--size WxH] [--lookup]
/// </summary>
public sealed class SnapshotOptions
{
    public string File { get; set; } = "";
    public string? Page { get; set; }
    public string? Tab { get; set; }
    public string? Select { get; set; }
    public string? View { get; set; }
    public string? Dialog { get; set; }
    public bool Lookup { get; set; }
    public string? Query { get; set; }
    /// <summary>Runs an action on the selection and waits for the queue before capturing: extract, validate.</summary>
    public string? Run { get; set; }
    public string? Out { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public static SnapshotOptions? Parse(string[] args, out string? theme, out List<string> rest)
    {
        theme = null;
        rest = new List<string>();
        SnapshotOptions? o = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--snapshot": (o ??= new SnapshotOptions()).File = Next() ?? ""; break;
                case "--theme": theme = Next(); break;
                case "--page": (o ??= new SnapshotOptions()).Page = Next(); break;
                case "--tab": (o ??= new SnapshotOptions()).Tab = Next(); break;
                case "--select": (o ??= new SnapshotOptions()).Select = Next(); break;
                case "--view": (o ??= new SnapshotOptions()).View = Next(); break;
                case "--dialog": (o ??= new SnapshotOptions()).Dialog = Next(); break;
                case "--lookup": (o ??= new SnapshotOptions()).Lookup = true; break;
                case "--query": (o ??= new SnapshotOptions()).Query = Next(); break;
                case "--run": (o ??= new SnapshotOptions()).Run = Next(); break;
                case "--out": (o ??= new SnapshotOptions()).Out = Next(); break;
                case "--size":
                    var parts = (Next() ?? "").Split('x', 'X');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
                    {
                        (o ??= new SnapshotOptions()).Width = w;
                        o.Height = h;
                    }
                    break;
                default: rest.Add(a); break;
            }
        }
        return o is { File.Length: > 0 } ? o : null;
    }

    /// <summary>Renders a window's content, with its background, to a PNG file.</summary>
    public static void Capture(Window window, string file)
    {
        if (VisualTreeHelper.GetChildrenCount(window) == 0) return;
        var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        root.UpdateLayout();
        double w = root.ActualWidth, h = root.ActualHeight;
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(w * dpi.DpiScaleX), (int)Math.Ceiling(h * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(window.Background ?? Brushes.Black, null, new Rect(0, 0, w, h));
            // Pin the brush to the window rectangle: decorations that overhang it must not shift the picture
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h) }, null, new Rect(0, 0, w, h));
        }
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var stream = System.IO.File.Create(file);
        encoder.Save(stream);
    }
}
