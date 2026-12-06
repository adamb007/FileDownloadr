using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace FileDownloadr.App.Views;

/// <summary>
/// The app's icon, drawn in code until there's proper branding (Phase 5): a white download arrow on a blue
/// rounded square. Used for the window, the notification-area icon and notifications.
/// </summary>
public static class AppIcon
{
    private const double DesignSize = 64;

    private static readonly Geometry Arrow = Geometry.Parse("M 27,11 H 37 V 31 H 46 L 32,45 L 18,31 H 27 Z");
    private static readonly Geometry Tray = Geometry.Parse("M 16,49 H 48 V 55 H 16 Z");

    public static Bitmap Render(int size)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        using (context.PushTransform(Matrix.CreateScale(size / DesignSize, size / DesignSize)))
        {
            var background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#2B88D8"), 0), new GradientStop(Color.Parse("#0F5BA8"), 1) },
            };
            context.DrawRectangle(background, null, new RoundedRect(new Rect(2, 2, 60, 60), 14));
            context.DrawGeometry(Brushes.White, null, Arrow);
            context.DrawGeometry(Brushes.White, null, Tray);
        }

        return bitmap;
    }

    /// <summary>Saves the icon as a PNG, for things outside the app (notifications) that need a file.</summary>
    public static void SavePng(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = Render(size);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }
}
