using System.Collections.Concurrent;
using System.Drawing.Imaging;
using System.Reflection;

namespace BackDesk.UI;

internal enum AppIcon { None, Play, Stop, Pointer, LogIn, Maximize, Restore, Config, Settings, Copy, Info, Folder, Save, Delete, Close, Monitor, ZoomIn, Refresh }

internal static class AppIcons
{
    private static readonly ConcurrentDictionary<AppIcon, Bitmap> Images = new();

    private static string Name(AppIcon icon) => icon switch
    {
        AppIcon.Play => "play", AppIcon.Stop => "square", AppIcon.Pointer => "mouse-pointer-2",
        AppIcon.LogIn => "log-in", AppIcon.Maximize => "maximize-2", AppIcon.Restore => "minimize-2",
        AppIcon.Config => "plug", AppIcon.Settings => "settings", AppIcon.Copy => "copy",
        AppIcon.Info => "info", AppIcon.Folder => "folder-open", AppIcon.Save => "save",
        AppIcon.Delete => "trash-2", AppIcon.Close => "x", AppIcon.Monitor => "monitor",
        AppIcon.ZoomIn => "zoom-in", AppIcon.Refresh => "refresh-ccw",
        AppIcon.None => "",
        _ => throw new ArgumentOutOfRangeException(nameof(icon))
    };

    internal static void Draw(Graphics graphics, AppIcon icon, Rectangle bounds, Color color)
    {
        if (icon == AppIcon.None) return;
        var bitmap = Images.GetOrAdd(icon, value =>
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BackDesk.Icons." + Name(value) + ".png")
                ?? throw new InvalidOperationException("A bundled icon is missing.");
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        });
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix(new[]
        {
            new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, 0, 0 },
            new float[] { 0, 0, 0, 0, 0 }, new float[] { 0, 0, 0, color.A / 255f, 0 },
            new float[] { color.R / 255f, color.G / 255f, color.B / 255f, 0, 1 }
        }));
        graphics.DrawImage(bitmap, bounds, 0, 0, bitmap.Width, bitmap.Height, GraphicsUnit.Pixel, attributes);
    }
}

internal sealed class IconView(AppIcon icon) : Control
{
    protected override void OnPaint(PaintEventArgs e) => AppIcons.Draw(e.Graphics, icon, ClientRectangle, ForeColor);
}
