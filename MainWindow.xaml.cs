using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Windows.Media.Control;
using Windows.Networking.Connectivity;

namespace SpotifyOverlay;

public partial class MainWindow : Window
{
    static readonly Brush Lit = Frozen("#FFFFFF"), PlayerDim = Frozen("#7F8A83"),
        FloatDim = Frozen("#A6FFFFFF"), Accent = Frozen("#1ED760");

    // ScrollViewer cannot animate its offset, so this property forwards to it.
    static readonly DependencyProperty ScrollProperty = DependencyProperty.Register("Scroll", typeof(double), typeof(MainWindow),
        new PropertyMetadata(0.0, (d, e) => ((MainWindow)d).LyricScroll.ScrollToVerticalOffset((double)e.NewValue)));

    // Lines light up slightly early, to make up for the time between ticks and the scrolling.
    static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(200);
    static readonly string TimingFile = Path.Combine(SpotifyApi.Folder, "lyrics-timing.json");
    readonly Dictionary<string, double> _timing = LoadTiming(); // seconds sooner, for songs the user corrected

    GlobalSystemMediaTransportControlsSessionManager? _manager;
    GlobalSystemMediaTransportControlsSession? _session;
    HashSet<int> _pids = [];
    bool _spotifyWasOpen, _syncingVolume;
    (string Artist, string Title)? _track;
    CancellationTokenSource _load = new(), _search = new();
    List<LyricLine> _lines = [];
    int _current = -1;
    bool _online = true;
    DateTime? _retryLyricsAt; // set while the current song's lyrics could not be fetched
    Action? _retrySearch;     // the search or video that failed because of the connection
    TimeSpan _position;
    long _positionAt;
    bool _playing, _syncingSeek, _dragging;
    DateTimeOffset _soughtAt;
    readonly LyricsWindow _float;
    Brush _dim = PlayerDim;
    WebView2? _video;
    bool _videoOn, _pausedForVideo, _pauseSeen;

    public MainWindow()
    {
        InitializeComponent();
        _float = new LyricsWindow(ShowPlayer, JumpToLyric) { ContextMenu = ContextMenu };
        var area = SystemParameters.WorkArea;
        // Half the width by half the height keeps the window within 25% of the screen.
        MaxWidth = area.Width / 2;
        MaxHeight = area.Height / 2;
        Left = area.Right - Width - 16;
        Top = area.Bottom - Height - 16;
        MouseLeftButtonDown += (_, e) => DragOrClick(this, e, JumpToLyric);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) CenterCurrent(false);
            else CloseVideo(); // or it would play on unseen
        };
        LyricScroll.SizeChanged += (_, _) => CenterCurrent(false);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true; // ignored when the app or Windows shuts down
        Hide();
    }

    bool OnScreen => IsVisible || _float.IsVisible;

    public void ShowPlayer()
    {
        _float.Hide();
        if (LyricScroll.Parent != Body)
        {
            _float.Release();
            Body.Children.Add(LyricScroll);
            PaintLyrics();
        }
        Show();
    }

    void Float_Click(object sender, RoutedEventArgs e)
    {
        if (_videoOn) Video_Click(sender, e); // back to the song
        Search.Clear();
        ShowResults(false);
        Body.Children.Remove(LyricScroll);
        _float.Hold(LyricScroll);
        PaintLyrics();
        _float.Show();
        Hide();
    }

    void PaintLyrics()
    {
        _dim = LyricScroll.Parent == Body ? PlayerDim : FloatDim; // grey is hard to read over other windows
        for (int i = 0; i < _lines.Count; i++)
            ((TextBlock)LyricPanel.Children[i]).Foreground = _lines[i].Time == null || i == _current ? Lit : _dim;
    }

    static bool HasInternet() => NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel()
        is NetworkConnectivityLevel.InternetAccess or NetworkConnectivityLevel.ConstrainedInternetAccess;

    void CheckConnection()
    {
        bool online = HasInternet();
        if (online == _online) return;
        _online = online;
        OfflineNote.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
        if (!online) return;
        if (_retryLyricsAt != null) _retryLyricsAt = DateTime.UtcNow;
        var again = _retrySearch;
        _retrySearch = null;
        again?.Invoke();
    }

    public async void Run()
    {
        for (int tick = 0; ; tick++)
        {
            if (!OnScreen) tick = 0;
            // Listing processes is the dearest check, so every 2 seconds. The song is checked every second,
            // and the ticks between only move the lyrics.
            if (tick % 8 == 0) WatchSpotify();
            if (OnScreen && tick % 8 == 0) CheckConnection();
            if (OnScreen && tick % 4 == 0)
            {
                try { await Refresh(); }
                catch (COMException) { _session = null; } // Spotify closed mid-call
            }
            if (OnScreen)
            {
                if (IsVisible) ShowPosition();
                HighlightLyric();
            }
            await Task.Delay(OnScreen ? 250 : 2000);
        }
    }

    void WatchSpotify()
    {
        var pids = new HashSet<int>();
        bool open = false;
        foreach (var p in Process.GetProcessesByName("Spotify"))
            using (p)
            {
                pids.Add(p.Id);
                open |= p.MainWindowHandle != 0;
            }
        if (open && !_spotifyWasOpen && !_float.IsVisible) ShowPlayer();
        else if (!open && (_spotifyWasOpen || pids.Count == 0 && _pids.Count > 0)) // its X button can leave Spotify running unseen
        {
            Hide();
            _float.Hide();
        }
        _pids = pids;
        _spotifyWasOpen = open;
    }

    async Task Refresh()
    {
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _session = _manager.GetSessions().FirstOrDefault(s => s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));

        Prev.IsEnabled = Play.IsEnabled = Next.IsEnabled = _session != null;
        _playing = IsPlaying;
        if (_session?.GetTimelineProperties() is { } time)
        {
            // Just after a jump Spotify still reports the old place, so keep ours until it catches up.
            if (time.LastUpdatedTime >= _soughtAt || DateTimeOffset.Now - _soughtAt > TimeSpan.FromSeconds(2))
            {
                // Spotify reports its position only now and then, so add the time since.
                _position = time.Position + (_playing ? DateTimeOffset.Now - time.LastUpdatedTime : TimeSpan.Zero);
                _positionAt = Stopwatch.GetTimestamp();
            }
            if (Seek.Maximum != time.EndTime.TotalSeconds)
            {
                _syncingSeek = true; // a shorter song can push the value down
                Seek.Maximum = time.EndTime.TotalSeconds;
                _syncingSeek = false;
                Length.Text = Clock(time.EndTime);
            }
        }
        Seek.IsEnabled = Seek.Maximum > 0 && _session?.GetPlaybackInfo().Controls.IsPlaybackPositionEnabled == true;
        ShowPlaying(_playing);
        // Spotify playing again (play, next, another device) ends the video, so the two never sound together.
        if (_pausedForVideo && !_playing) _pauseSeen = true;
        else if (_pauseSeen && _playing) CloseVideo();
        Video.IsEnabled = _track != null || _videoOn;

        var level = IsVisible ? SpotifyVolume.Get(_pids) : null;
        Volume.IsEnabled = _pids.Count > 0; // not "level != null": Spotify drops its audio for a moment after a jump
        if (level != null && !Volume.IsMouseCaptureWithin)
        {
            _syncingVolume = true;
            Volume.Value = Math.Round(level.Value * 100);
            _syncingVolume = false;
        }

        var info = _session == null ? null : await _session.TryGetMediaPropertiesAsync();
        (string, string)? track = string.IsNullOrEmpty(info?.Title) ? null : (info.Artist, info.Title);
        if (track == _track && SongTitle.Text != "")
        {
            if (_online && track != null && DateTime.UtcNow >= _retryLyricsAt) StartLoad(info!);
            return;
        }
        _track = track;
        _soughtAt = default;
        CloseVideo();
        _load.Cancel();
        _retryLyricsAt = null;
        SongTitle.Text = info?.Title is { Length: > 0 } t ? t : "Nothing playing";
        SongArtist.Text = info?.Artist is { Length: > 0 } a ? a : "Press play in Spotify";
        Art.ImageSource = null;
        ShowLines([]);
        if (track != null) StartLoad(info!);
    }

    void StartLoad(GlobalSystemMediaTransportControlsSessionMediaProperties info)
    {
        _load.Cancel();
        _load = new();
        _retryLyricsAt = null;
        LoadTrack(_session!, info.Artist, info.Title, _load.Token);
    }

    async void LoadTrack(GlobalSystemMediaTransportControlsSession session, string artist, string title, CancellationToken ct)
    {
        try
        {
            ShowMessage("Looking for lyrics…");
            await Task.Delay(700, ct); // Spotify sends the cover and length slightly after the title
            var length = session.GetTimelineProperties().EndTime;
            _ = LoadArt(session, ct);
            var lines = await Lyrics.Fetch(artist, title, length, ct);
            ct.ThrowIfCancellationRequested();
            if (lines.Count > 0) ShowLines(lines);
            else ShowMessage("No lyrics found for this song");
        }
        catch (Exception) when (ct.IsCancellationRequested) { } // a newer song took over
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            CheckConnection();
            _retryLyricsAt = DateTime.UtcNow.AddSeconds(10);
            ShowMessage(_online ? "Couldn't reach the lyrics service. Trying again soon…" : "You're offline. Lyrics will load when you're back online.");
        }
        catch (COMException) { ShowMessage("Spotify stopped responding"); }
    }

    async Task LoadArt(GlobalSystemMediaTransportControlsSession session, CancellationToken ct)
    {
        try
        {
            var info = await session.TryGetMediaPropertiesAsync();
            if (info.Thumbnail == null) return;
            using var stream = (await info.Thumbnail.OpenReadAsync()).AsStreamForRead();
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, ct);
            copy.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 144;
            image.StreamSource = copy;
            image.EndInit();
            image.Freeze();
            if (!ct.IsCancellationRequested) Art.ImageSource = image;
        }
        catch (Exception ex) when (ex is COMException or IOException or NotSupportedException or OperationCanceledException) { } // keep the blank cover
    }

    bool IsPlaying => _session?.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

    void ShowPlaying(bool playing)
    {
        Play.Content = playing ? "\uE769" : "\uE768";
        AutomationProperties.SetName(Play, playing ? "Pause" : "Play");
    }

    void ShowMessage(string text) => ShowLines([new(null, text)]);

    void ShowLines(List<LyricLine> lines)
    {
        _lines = lines;
        _current = -1;
        LyricPanel.Children.Clear();
        foreach (var line in lines)
            LyricPanel.Children.Add(new TextBlock
            {
                Text = line.Text.Length > 0 ? line.Text : "♪",
                Foreground = line.Time == null ? Lit : _dim,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Cursor = line.Time == null ? null : Cursors.Hand,
                Margin = new Thickness(0, 4, 0, 4),
            });
        ScrollTo(0, false);
    }

    TimeSpan Position => _position + (_playing ? Stopwatch.GetElapsedTime(_positionAt) : TimeSpan.Zero);

    static string Clock(TimeSpan t) => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");

    void ShowPosition()
    {
        if (_dragging && Mouse.LeftButton == MouseButtonState.Pressed) return;
        _dragging = false;
        double seconds = Math.Clamp(Math.Floor(Position.TotalSeconds), 0, Seek.Maximum);
        if (seconds == Seek.Value) return; // redraw once a second, not on every tick
        _syncingSeek = true;
        Seek.Value = seconds;
        _syncingSeek = false;
    }

    // While dragging only the time label moves; the song jumps on release. Keys jump at once.
    void Seek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        Elapsed.Text = Clock(TimeSpan.FromSeconds(e.NewValue));
        if (_syncingSeek) return;
        if (Mouse.LeftButton == MouseButtonState.Pressed) _dragging = true;
        else SeekTo(e.NewValue);
    }

    // WPF only drags a slider by its small knob, so follow the mouse from anywhere on the bar.
    void Slider_Down(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        slider.Focus();
        slider.CaptureMouse();
        FollowMouse(slider, e);
        e.Handled = true;
    }

    void Slider_Move(object sender, MouseEventArgs e)
    {
        if (((Slider)sender).IsMouseCaptured) FollowMouse((Slider)sender, e);
    }

    void Slider_Up(object sender, MouseButtonEventArgs e) => ((Slider)sender).ReleaseMouseCapture();

    static void FollowMouse(Slider slider, MouseEventArgs e)
    {
        var track = (System.Windows.Controls.Primitives.Track)slider.Template.FindName("PART_Track", slider);
        // Not Track.ValueFromPoint: it counts from where the knob was last drawn, so two quick moves overshoot.
        double knob = track.Thumb.ActualWidth;
        slider.Value = (e.GetPosition(track).X - knob / 2) / (track.ActualWidth - knob) * slider.Maximum;
    }

    void Seek_Released(object sender, MouseButtonEventArgs e)
    {
        Slider_Up(sender, e);
        if (!_dragging) return;
        _dragging = false;
        SeekTo(Seek.Value);
    }

    // DragMove returns when the button is released. Hands wobble, so a move of a few pixels is still a click.
    public static void DragOrClick(Window window, MouseButtonEventArgs e, Action<object> click)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        var (left, top) = (window.Left, window.Top);
        window.DragMove();
        if (Math.Abs(window.Left - left) > 4 || Math.Abs(window.Top - top) > 4) return;
        window.Left = left;
        window.Top = top;
        click(e.OriginalSource);
    }

    void JumpToLyric(object clicked)
    {
        int i = clicked is TextBlock line ? LyricPanel.Children.IndexOf(line) : -1;
        if (i >= 0 && Seek.IsEnabled && _lines[i].Time is { } time) SeekTo(Math.Max(0, (time - Shift).TotalSeconds));
    }

    string TimingKey => $"{_track?.Artist}\n{_track?.Title}";
    TimeSpan Shift => TimeSpan.FromSeconds(_timing.GetValueOrDefault(TimingKey));

    void Timing_Click(object sender, RoutedEventArgs e)
    {
        if (_track == null) return;
        double seconds = Shift.TotalSeconds + (sender == Sooner ? 0.5 : -0.5);
        if (seconds == 0) _timing.Remove(TimingKey);
        else _timing[TimingKey] = seconds;
        HighlightLyric();
        try
        {
            Directory.CreateDirectory(SpotifyApi.Folder);
            File.WriteAllText(TimingFile, JsonSerializer.Serialize(_timing));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still applies until the overlay quits
    }

    static Dictionary<string, double> LoadTiming()
    {
        try { return File.Exists(TimingFile) ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(TimingFile)) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    void SeekTo(double seconds)
    {
        _position = TimeSpan.FromSeconds(seconds);
        _positionAt = Stopwatch.GetTimestamp();
        _soughtAt = DateTimeOffset.Now;
        Control(s => s.TryChangePlaybackPositionAsync(_position.Ticks));
        HighlightLyric();
    }

    void HighlightLyric()
    {
        if (_session == null || _lines.Count == 0 || _lines[0].Time == null) return;
        var position = Position + Shift + Lead;
        int now = _lines.FindLastIndex(l => l.Time <= position);
        if (now == _current) return;
        if (_current >= 0) ((TextBlock)LyricPanel.Children[_current]).Foreground = _dim;
        _current = now;
        if (now >= 0) ((TextBlock)LyricPanel.Children[now]).Foreground = Lit;
        CenterCurrent(true);
    }

    void CenterCurrent(bool smooth)
    {
        if (_lines.Count == 0 || _lines[0].Time == null) return;
        if (_current < 0) { ScrollTo(0, smooth); return; }
        var line = (TextBlock)LyricPanel.Children[_current];
        LyricPanel.UpdateLayout();
        double y = line.TranslatePoint(new Point(0, line.ActualHeight / 2), LyricPanel).Y;
        ScrollTo(Math.Clamp(y - LyricScroll.ViewportHeight / 2, 0, LyricScroll.ScrollableHeight), smooth);
    }

    void ScrollTo(double offset, bool smooth)
    {
        bool animate = smooth && SystemParameters.ClientAreaAnimation;
        var move = new DoubleAnimation(LyricScroll.VerticalOffset, offset, TimeSpan.FromMilliseconds(animate ? 300 : 0))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Timeline.SetDesiredFrameRate(move, 30); // half the drawing work of 60
        BeginAnimation(ScrollProperty, move);
    }

    async void Control(Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> action)
    {
        try { if (_session != null) await action(_session); }
        catch (COMException) { } // Spotify just closed; the next refresh updates the buttons
    }

    void Prev_Click(object sender, RoutedEventArgs e) => Control(s => s.TrySkipPreviousAsync());
    void Next_Click(object sender, RoutedEventArgs e) => Control(s => s.TrySkipNextAsync());
    void Play_Click(object sender, RoutedEventArgs e) => Control(s => s.TryTogglePlayPauseAsync());
    void Close_Click(object sender, RoutedEventArgs e) => Hide();
    void Quit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Search.Clear();
        else if (e.Key == Key.Down && ResultList.HasItems)
        {
            ResultList.SelectedIndex = 0;
            ResultList.ScrollIntoView(ResultList.SelectedItem); // rows scrolled out of view do not exist yet
            ResultList.UpdateLayout();
            ((ListBoxItem)ResultList.ItemContainerGenerator.ContainerFromIndex(0)).Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Search.Text.Trim() is { Length: > 0 } query)
        {
            FindSongs(query, typing: false);
        }
    }

    void FindSongs(string query, bool typing)
    {
        CloseVideo();
        RunSearch("Searching…", keepList: typing, work: async ct =>
        {
            if (typing) await Task.Delay(300, ct); // one search per pause, not one per key
            var songs = await SpotifyApi.Search(query, ct);
            ct.ThrowIfCancellationRequested();
            ResultNote.Text = songs.Count > 0 ? "" : "No songs found";
            ResultList.ItemsSource = songs;
        });
    }

    // Suggests songs while typing. Clearing the box brings the lyrics back.
    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        string query = Search.Text.Trim();
        if (query != "" && SpotifyApi.SignedIn)
        {
            FindSongs(query, typing: true);
            return;
        }
        _search.Cancel();
        _retrySearch = null;
        ResultList.ItemsSource = null;
        ResultNote.Text = "Press Enter to search"; // typing alone never opens the sign-in page
        ShowResults(query != "");
    }

    void Result_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(ResultList, (DependencyObject)e.OriginalSource) is ListBoxItem { Content: Song song }) PlaySong(song);
    }

    void Result_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ResultList.SelectedItem is Song song) PlaySong(song);
        else if (e.Key == Key.Escape) { Search.Clear(); Search.Focus(); }
    }

    async void Queue_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var song = (Song)button.DataContext;
        var list = ResultList.ItemsSource;
        button.IsEnabled = false;
        string? problem = null;
        try { await SpotifyApi.Queue(song, default); }
        catch (UserMessageException ex) { problem = ex.Message; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            CheckConnection();
            problem = _online ? "Couldn't connect. Try again." : "You're offline. Try again when you're back online.";
        }
        button.IsEnabled = true;
        if (problem != null)
        {
            if (ResultList.ItemsSource != list) return; // the user has moved on
            ResultList.ItemsSource = null;
            ResultNote.Text = problem;
            return;
        }
        object icon = button.Content;
        button.Content = "\uE73E"; // tick
        AutomationProperties.SetName(button, "Added to queue");
        await Task.Delay(1500);
        button.Content = icon;
        AutomationProperties.SetName(button, "Add to queue");
    }

    // Not retried: music starting by itself minutes later would be a surprise.
    void PlaySong(Song song) => RunSearch($"Playing {song.Title}…", retry: false, work: async ct =>
    {
        await SpotifyApi.Play(song, ct);
        ct.ThrowIfCancellationRequested();
        Search.Clear();
    });

    async void RunSearch(string note, Func<CancellationToken, Task> work, bool retry = true, bool keepList = false)
    {
        _search.Cancel();
        _retrySearch = null;
        _search = new();
        var ct = _search.Token;
        if (!keepList || !ResultList.HasItems)
        {
            ResultList.ItemsSource = null;
            ResultNote.Text = note;
        }
        ShowResults(true);
        try { await work(ct); }
        catch (Exception) when (ct.IsCancellationRequested) { } // a newer search took over
        catch (Exception ex)
        {
            RemoveVideoView(); // it would cover the message
            ResultList.ItemsSource = null;
            if (ex is not (HttpRequestException or OperationCanceledException))
            {
                ResultNote.Text = ex.Message;
                return;
            }
            CheckConnection();
            ResultNote.Text = _online ? "Couldn't connect. Try again."
                : retry ? "You're offline. This will continue when you're back online." : "You're offline. Try again when you're back online.";
            if (retry) _retrySearch = () => RunSearch(note, work, keepList: keepList);
        }
    }

    void Video_Click(object sender, RoutedEventArgs e)
    {
        if (_videoOn)
        {
            bool resume = _pausedForVideo;
            CloseVideo();
            if (resume) Control(s => s.TryPlayAsync());
            return;
        }
        if (_track is not { } song) return;
        Search.Clear();
        SetVideoOn(true);
        RunSearch("Looking for the video…", async ct =>
        {
            string? id = await YouTube.FindId(song.Artist, song.Title, ct);
            ct.ThrowIfCancellationRequested();
            SearchBar.Visibility = SeekBar.Visibility = Visibility.Collapsed; // YouTube needs a player at least 200 pixels high
            var view = _video = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black };
            Results.Children.Add(view);
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(SpotifyApi.Folder, "web"),
                    new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
                ct.ThrowIfCancellationRequested();
                await view.EnsureCoreWebView2Async(env);
            }
            catch (WebView2RuntimeNotFoundException) { throw new UserMessageException("Video needs the Microsoft Edge WebView2 Runtime."); }
            ct.ThrowIfCancellationRequested();
            view.CoreWebView2.NewWindowRequested += (_, a) =>
            {
                a.Handled = true;
                if (a.Uri.StartsWith("https://")) Process.Start(new ProcessStartInfo(a.Uri) { UseShellExecute = true })?.Dispose();
            };
            // The page itself, or the YouTube player inside it, could not load.
            void Loaded(object? _, CoreWebView2NavigationCompletedEventArgs a)
            {
                if (a.IsSuccess || a.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                CheckConnection();
                _retrySearch = () => view.CoreWebView2.Reload();
            }
            view.CoreWebView2.NavigationCompleted += Loaded;
            view.CoreWebView2.FrameNavigationCompleted += Loaded;
            view.CoreWebView2.AddWebResourceRequestedFilter(YouTube.PlayerUrl + "*", CoreWebView2WebResourceContext.All);
            view.CoreWebView2.WebResourceRequested += (_, a) => a.Response = view.CoreWebView2.Environment.CreateWebResourceResponse(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(YouTube.PlayerHtml(id!))), 200, "OK", "Content-Type: text/html; charset=utf-8");
            // A video picked from the results opens in the plain player instead of YouTube's full page.
            view.CoreWebView2.SourceChanged += (_, _) =>
            {
                if (YouTube.IdFromPage(view.CoreWebView2.Source) is not { } picked) return;
                id = picked;
                view.ZoomFactor = 1;
                view.CoreWebView2.Navigate(YouTube.PlayerUrl);
            };
            if (id == null) view.ZoomFactor = 0.6; // YouTube's page is made for wider windows
            view.CoreWebView2.Navigate(id == null ? YouTube.ResultsUrl(song.Artist, song.Title) : YouTube.PlayerUrl);
            if (IsPlaying)
            {
                _pausedForVideo = true;
                Control(s => s.TryPauseAsync());
            }
        });
    }

    void CloseVideo()
    {
        if (!_videoOn) return;
        _search.Cancel();
        _retrySearch = null;
        RemoveVideoView();
        _pausedForVideo = _pauseSeen = false;
        SetVideoOn(false);
        ShowResults(false);
    }

    void RemoveVideoView()
    {
        SearchBar.Visibility = SeekBar.Visibility = Visibility.Visible;
        if (_video == null) return;
        Results.Children.Remove(_video);
        _video.Dispose(); // also ends its browser processes
        _video = null;
    }

    void SetVideoOn(bool on)
    {
        _videoOn = on;
        Video.Foreground = on ? Accent : Foreground;
        AutomationProperties.SetName(Video, on ? "Switch to lyrics" : "Switch to video");
    }

    void ShowResults(bool show)
    {
        Results.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LyricScroll.Visibility = show ? Visibility.Hidden : Visibility.Visible; // Hidden keeps its size for centring
    }

    void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncingVolume) SpotifyVolume.Set(_pids, (float)(e.NewValue / 100));
    }

    static Brush Frozen(string color)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        b.Freeze();
        return b;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
