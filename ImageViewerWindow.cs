using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>Expanded view of a chat image: sized to the image (capped to the work area), Esc closes.</summary>
public sealed class ImageViewerWindow : Window
{
    public ImageViewerWindow(ImageSource source, string? title)
    {
        Title = string.IsNullOrWhiteSpace(title) ? "Image" : title;
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0A, 0x0A));
        SetResourceReference(BackgroundProperty, "BgBrush");
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        MinWidth = 240;
        MinHeight = 180;

        var image = new Image
        {
            Source = source,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(8)
        };
        Content = image;

        // Fit the window to the image's display size, capped at 90% of the work area.
        double width = 800, height = 600;
        if (source is BitmapSource bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            width = bitmap.PixelWidth * 96.0 / Math.Max(1, bitmap.DpiX);
            height = bitmap.PixelHeight * 96.0 / Math.Max(1, bitmap.DpiY);
        }

        var workArea = SystemParameters.WorkArea;
        var scale = Math.Min(1, Math.Min(workArea.Width * 0.9 / width, workArea.Height * 0.9 / height));
        Width = Math.Max(MinWidth, width * scale + 16);
        Height = Math.Max(MinHeight, height * scale + 48); // title bar + margins

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
        WindowSettings.ApplyAlwaysOnTop(this);
        SourceInitialized += (_, _) => WindowTheme.ApplyTitleBar(this);
    }
}
