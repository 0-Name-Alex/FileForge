using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileForge.App;

public partial class SignaturePadDialog : Window
{
    public string OutputPngPath { get; }
    public double AspectRatio { get; private set; } = 2.6;

    public SignaturePadDialog(string outputPngPath)
    {
        OutputPngPath = outputPngPath;
        InitializeComponent();
        UpdateInkAttributes();
    }

    private Color SelectedInkColor()
    {
        if (ColorNavy?.IsChecked == true) return Color.FromRgb(0x1E, 0x3A, 0x8A);
        if (ColorCrimson?.IsChecked == true) return Color.FromRgb(0xB9, 0x1C, 0x1C);
        return Color.FromRgb(0x11, 0x18, 0x27);
    }

    private void UpdateInkAttributes()
    {
        if (PadInkCanvas is null) return;
        var color = SelectedInkColor();
        PadInkCanvas.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = color,
            Width = 3.2,
            Height = 3.2,
            FitToCurve = true,
            IgnorePressure = false,
            StylusTip = StylusTip.Ellipse
        };
        if (TypedPreviewText is not null)
        {
            TypedPreviewText.Foreground = new SolidColorBrush(color);
        }
    }

    private void OnInkOptionChanged(object sender, RoutedEventArgs e)
    {
        UpdateInkAttributes();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (PadInkCanvas is null || TypePreviewSurface is null || TypeInputBar is null) return;
        bool isType = ModeTypeRadio.IsChecked == true;
        PadInkCanvas.Visibility = isType ? Visibility.Collapsed : Visibility.Visible;
        TypePreviewSurface.Visibility = isType ? Visibility.Visible : Visibility.Collapsed;
        TypeInputBar.Visibility = isType ? Visibility.Visible : Visibility.Collapsed;
        if (isType)
        {
            TypedNameBox.Focus();
            TypedNameBox.SelectAll();
        }
    }

    private void OnTypedNameChanged(object sender, TextChangedEventArgs e)
    {
        if (TypedPreviewText is not null)
        {
            TypedPreviewText.Text = TypedNameBox.Text;
        }
    }

    private void OnTypeFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypedPreviewText is null || FontStyleCombo.SelectedItem is not ComboBoxItem item) return;
        var fontName = item.Content?.ToString() ?? "Segoe Script";
        TypedPreviewText.FontFamily = new FontFamily(fontName);
        TypedPreviewText.FontStyle = string.Equals(fontName, "Georgia", StringComparison.OrdinalIgnoreCase)
            ? FontStyles.Italic
            : FontStyles.Normal;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (ModeTypeRadio.IsChecked == true)
        {
            TypedNameBox.Text = string.Empty;
        }
        else
        {
            PadInkCanvas.Strokes.Clear();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ModeTypeRadio.IsChecked == true)
        {
            OnApplyClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        bool isType = ModeTypeRadio.IsChecked == true;
        if (!isType && PadInkCanvas.Strokes.Count == 0)
        {
            MessageBox.Show(this, "Please draw a signature before clicking Use Signature.", "Empty Signature",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (isType && string.IsNullOrWhiteSpace(TypedNameBox.Text))
        {
            MessageBox.Show(this, "Please enter a name for the typed signature.", "Empty Signature",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FrameworkElement target = isType ? TypePreviewSurface : PadInkCanvas;
        target.UpdateLayout();

        int scale = 2;
        int w = Math.Max(1, (int)Math.Ceiling(target.ActualWidth * scale));
        int h = Math.Max(1, (int)Math.Ceiling(target.ActualHeight * scale));

        var rtb = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(target);

        var cropped = CropTransparentPadding(rtb, paddingPx: 10);
        AspectRatio = cropped.PixelHeight > 0
            ? (double)cropped.PixelWidth / cropped.PixelHeight
            : 2.6;

        Directory.CreateDirectory(Path.GetDirectoryName(OutputPngPath)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(cropped));
        using var fs = new FileStream(OutputPngPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);

        DialogResult = true;
    }

    private static BitmapSource CropTransparentPadding(BitmapSource source, int paddingPx)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        source.CopyPixels(pixels, stride, 0);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int rowOffset = y * stride;
            for (int x = 0; x < w; x++)
            {
                byte alpha = pixels[rowOffset + x * 4 + 3];
                if (alpha > 8)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
            return source;

        int x0 = Math.Max(0, minX - paddingPx);
        int y0 = Math.Max(0, minY - paddingPx);
        int x1 = Math.Min(w - 1, maxX + paddingPx);
        int y1 = Math.Min(h - 1, maxY + paddingPx);
        var rect = new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        return new CroppedBitmap(source, rect);
    }
}
