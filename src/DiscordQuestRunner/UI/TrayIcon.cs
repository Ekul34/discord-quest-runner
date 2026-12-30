using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DiscordQuestRunner.UI;

internal sealed partial class TrayIcon : IDisposable
{
    private static readonly Color Blurple = Color.FromArgb(88, 101, 242);
    private static readonly Color Grey = Color.FromArgb(128, 132, 142);

    private readonly NotifyIcon _icon;
    private bool _running;

    public TrayIcon(Action open, Action showMenu)
    {
        _icon = new() { Icon = CreateIcon(Grey), Text = "Discord Quest Runner", Visible = true };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                open();
            }
            else if (e.Button == MouseButtons.Right)
            {
                showMenu();
            }
        };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    /// <summary>Coloured while running, grey when stopped.</summary>
    public void SetRunning(bool running)
    {
        if (_running == running)
        {
            return;
        }

        _running = running;
        var previous = _icon.Icon;
        _icon.Icon = CreateIcon(running ? Blurple : Grey);
        if (previous is not null)
        {
            DestroyIcon(previous.Handle);
        }
    }

    public void SetText(string text) => _icon.Text = text.Length > 120 ? text[..120] : text;

    public void Notify(string title, string text) => _icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    // Drawn large and scaled down to the exact tray size, which keeps the star sharp. app.ico uses the same design.
    private static Icon CreateIcon(Color colour)
    {
        const int oversample = 8;
        var size = SystemInformation.SmallIconSize.Width;
        using var large = new Bitmap(size * oversample, size * oversample);
        using (var graphics = Graphics.FromImage(large))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform(size * oversample / 32f, size * oversample / 32f);
            using var background = new SolidBrush(colour);
            using var square = new GraphicsPath();
            square.AddRoundedRectangle(new Rectangle(0, 0, 32, 32), new Size(14, 14));
            graphics.FillPath(background, square);
            graphics.FillPolygon(Brushes.White, (Point[])[new(16, 2), new(20, 12), new(30, 16), new(20, 20), new(16, 30), new(12, 20), new(2, 16), new(12, 12)]);
        }

        using var bitmap = new Bitmap(size, size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(large, 0, 0, size, size);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);
}
