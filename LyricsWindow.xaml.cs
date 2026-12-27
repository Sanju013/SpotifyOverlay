using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace SpotifyOverlay;

/// <summary>Only the player's lyrics, floating over other windows.</summary>
public partial class LyricsWindow : Window
{
    record Saved(double Left, double Top, double Width, double Height);

    static readonly string SettingsFile = Path.Combine(SpotifyApi.Folder, "floating-lyrics.json");
    readonly ScaleTransform _scale = new();
    readonly BitmapCache _cache = new();
    public LyricsWindow(Action back, Action<object> click)
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        // Same limit as the player: at most 25% of the screen.
        MaxWidth = area.Width / 2;
        MaxHeight = area.Height / 2;
        Width = Math.Min(420, MaxWidth);
        Height = Math.Min(260, MaxHeight);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Bottom - Height - 24;
        Restore();

        Back.Click += (_, _) => back();
        MouseLeftButtonDown += (_, e) => MainWindow.DragOrClick(this, e, click);
        // A wider window makes the text bigger, a taller one shows more lines. 332 is the lyrics' width in the player.
        Area.SizeChanged += (_, _) => _cache.RenderAtScale = _scale.ScaleX = _scale.ScaleY = Area.ActualWidth / 332;
        IsVisibleChanged += (_, _) => { if (!IsVisible) Save(); };
    }

    public void Hold(ScrollViewer lyrics)
    {
        lyrics.LayoutTransform = _scale;
        // The shadow keeps the text readable on any background. Without the cache it is redrawn
        // on every scrolling frame, which took 15% of a CPU core instead of 2%.
        var text = (UIElement)lyrics.Content;
        text.Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 6, Color = Colors.Black };
        text.CacheMode = _cache;
        Area.Child = lyrics;
    }

    public void Release()
    {
        if (Area.Child is ScrollViewer lyrics)
        {
            lyrics.LayoutTransform = Transform.Identity;
            var text = (UIElement)lyrics.Content;
            text.Effect = null;
            text.CacheMode = null;
        }
        Area.Child = null;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true; // ignored when the app or Windows shuts down
        Hide();
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(SpotifyApi.Folder);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new Saved(Left, Top, Width, Height)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // only the remembered place is lost
    }

    void Restore()
    {
        try
        {
            if (!File.Exists(SettingsFile) || JsonSerializer.Deserialize<Saved>(File.ReadAllText(SettingsFile)) is not { } s) return;
            Width = Math.Clamp(s.Width, MinWidth, MaxWidth);
            Height = Math.Clamp(s.Height, MinHeight, MaxHeight);
            // The screen it was on may be gone, so keep it where it can be reached.
            Left = Math.Clamp(s.Left, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width);
            Top = Math.Clamp(s.Top, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // start with the defaults
    }
}
