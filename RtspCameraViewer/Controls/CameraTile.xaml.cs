using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspCameraViewer.Models;
using RtspCameraViewer.Services;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RtspCameraViewer.Controls
{
    public enum CameraStatus { Connecting, Live, Error, Stopped }

    public enum MoveDirection { Up, Down, Left, Right }

    /// <summary>
    /// A single live-preview tile for one RTSP camera, with auto-reconnect.
    /// </summary>
    public partial class CameraTile : UserControl
    {
        public static readonly RoutedEvent FullscreenRequestedEvent = EventManager.RegisterRoutedEvent(
            nameof(FullscreenRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(CameraTile));

        public event RoutedEventHandler FullscreenRequested
        {
            add => AddHandler(FullscreenRequestedEvent, value);
            remove => RemoveHandler(FullscreenRequestedEvent, value);
        }

        public static readonly RoutedEvent RemoveRequestedEvent = EventManager.RegisterRoutedEvent(
            nameof(RemoveRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(CameraTile));

        public event RoutedEventHandler RemoveRequested
        {
            add => AddHandler(RemoveRequestedEvent, value);
            remove => RemoveHandler(RemoveRequestedEvent, value);
        }

        public Camera Camera { get; }

        /// <summary>Raised when one of the edge arrows is clicked.</summary>
        public event Action<CameraTile, MoveDirection>? MoveRequested;

        /// <summary>Raised when the tile's record button (or its REC badge) is clicked.</summary>
        public event Action<CameraTile>? RecordToggleRequested;

        /// <summary>Raised when the user picks a different camera to show in this window.</summary>
        public event Action<CameraTile, Camera>? SourceChangeRequested;

        /// <summary>Cameras offered by this window's source picker — the current view's cameras.</summary>
        private IReadOnlyList<Camera> _sourceOptions = Array.Empty<Camera>();

        // Which moves make sense from this tile's current cell, set by the host after each layout.
        // An edge with nowhere to go never shows its arrow, so a dead arrow is never offered.
        private bool _canUp, _canDown, _canLeft, _canRight;

        private static readonly Duration ArrowFade = new(TimeSpan.FromMilliseconds(150));
        private const double ArrowInset = 8;

        /// <summary>Arrows that should currently be showing; a fade-out only closes a popup still unwanted.</summary>
        private readonly HashSet<MoveDirection> _arrowsWanted = new();
        private DispatcherTimer? _arrowCheck;

        private readonly LibVlcPool _vlcPool;
        private MediaPlayer? _mediaPlayer;
        private readonly DispatcherTimer _reconnectTimer;
        private bool _disposed;
        private CancellationTokenSource? _youtubeResolution;
        private int _playbackGeneration;

        /// <summary>True while this tile is meant to be streaming. False once StopPlayback is
        /// called, until StartPlayback brings it back.</summary>
        public bool IsRunning { get; private set; }

        /// <summary>
        /// Width/height of the decoded stream, once known. Null until the first frame arrives —
        /// the real aspect cannot be assumed, and guessing 16:9 for a camera that is closer to
        /// 4:3 leaves every tile pillarboxed.
        /// </summary>
        public double? VideoAspect { get; private set; }

        /// <summary>Raised on the UI thread the first time VideoAspect becomes known.</summary>
        public event Action? VideoAspectKnown;

        private DispatcherTimer? _aspectProbe;

        /// <summary>
        /// Whether the current playback has produced a decoded frame. The Playing event fires
        /// before that, and a video surface with nothing to show renders solid white - so the
        /// placeholder stays up until a frame actually exists.
        /// </summary>
        private bool _frameSeen;
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

        public CameraTile(Camera camera, LibVlcPool vlcPool)
        {
            InitializeComponent();
            Camera = camera;
            _vlcPool = vlcPool;
            NameText.Text = camera.Name;

            _reconnectTimer = new DispatcherTimer { Interval = ReconnectDelay };
            _reconnectTimer.Tick += (_, _) =>
            {
                _reconnectTimer.Stop();
                StartPlayback();
            };

            MouseEnter += (_, _) => HoverToolbar.Visibility = Visibility.Visible;
            MouseLeave += (_, _) => HoverToolbar.Visibility = Visibility.Collapsed;

            // Popups are separate windows: they must not outlive the tile, and must not float over
            // other applications once this one is no longer in front.
            Loaded += (_, _) =>
            {
                if (Window.GetWindow(this) is { } host) host.Deactivated += Host_Deactivated;
            };
            Unloaded += (_, _) =>
            {
                if (Window.GetWindow(this) is { } host) host.Deactivated -= Host_Deactivated;
                HideAllArrows(immediate: true);
                SourcePopup.IsOpen = false;
            };
            // Double-click the name bar to expand. A single click is deliberately inert: it was
            // previously enough to expand, which fired on any stray click while scanning the grid.
            // Only the name bar responds, not the video - the video surface is a native window
            // that consumes mouse input before WPF ever sees it, so a double-click there cannot
            // reach this handler. The toolbar button is the discoverable route either way.
            MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                    RaiseEvent(new RoutedEventArgs(FullscreenRequestedEvent, this));
            };

            // Deliberately NOT started here. The host decides which tiles may stream (see
            // MainWindow.RefreshLayout) so that creating tiles for a large import does not
            // briefly open every stream at once before the hidden ones are stopped again.
            SetStatus(CameraStatus.Stopped, "");
        }

        public void StartPlayback(string connectingLabel = "connecting…")
        {
            if (_disposed) return;
            var generation = ++_playbackGeneration;
            CancelYouTubeResolution();
            _reconnectTimer.Interval = VideoSource.IsYouTubeUrl(Camera.Url)
                ? TimeSpan.FromSeconds(30) : ReconnectDelay;
            StartPlaybackCore(Camera.GetPlaybackUrl(), generation, resolveYouTube: true, connectingLabel);
        }

        private void StartPlaybackCore(string url, int generation, bool resolveYouTube, string connectingLabel)
        {
            if (_disposed || (!IsRunning && !resolveYouTube) || generation != _playbackGeneration) return;
            IsRunning = true;
            _frameSeen = false;
            SetStatus(CameraStatus.Connecting, connectingLabel);

            try
            {
                DisposeMediaPlayer();

                if (string.IsNullOrWhiteSpace(url))
                {
                    SetStatus(CameraStatus.Error, "no URL");
                    return;
                }

                if (resolveYouTube && VideoSource.IsYouTubeUrl(url))
                {
                    var resolution = new CancellationTokenSource();
                    _youtubeResolution = resolution;
                    _ = ResolveYouTubeAndPlayAsync(url, generation, resolution);
                    return;
                }

                // The instance carries the preset's video-filter chain, so which instance this
                // player comes from is what decides whether the picture is sepia, blurred, and so
                // on. Media has to come from the same instance as the player.
                var vlc = _vlcPool.For(FilterPreset.ById(Camera.PresetId));

                _mediaPlayer = new MediaPlayer(vlc)
                {
                    EnableHardwareDecoding = true
                };

                // Display shape, if the user asked for one. Set on the player rather than as a
                // media option: video filters are not reliably honoured per-media, whereas these
                // two properties are, and they are what the shape actually needs.
                if (!string.IsNullOrWhiteSpace(Camera.DisplayAspect))
                {
                    if (Camera.DisplayFit == DisplayFit.Crop)
                        _mediaPlayer.CropGeometry = Camera.DisplayAspect;
                    else
                        _mediaPlayer.AspectRatio = Camera.DisplayAspect;
                }
                Video.MediaPlayer = _mediaPlayer;

                using var media = new Media(vlc, url, FromType.FromLocation);
                // Reduce latency and force TCP for more reliable RTSP behind NAT/firewalls.
                media.AddOption(":rtsp-tcp");
                media.AddOption(":network-caching=800");

                // Surveillance streams carry no audio worth playing, and every enabled track
                // costs a decoder, an output chain and buffers per tile.
                media.AddOption(":no-audio");
                media.AddOption(":no-spu");
                media.AddOption(":no-osd");
                media.AddOption(":no-video-title-show");

                _mediaPlayer.Media = media;

                // Named handlers so teardown can detach them, and BeginInvoke rather than
                // Invoke: these fire on LibVLC worker threads, and a BLOCKING Invoke there
                // deadlocks against a UI thread that is itself inside MediaPlayer.Stop().
                _mediaPlayer.Playing += OnPlayerPlaying;
                _mediaPlayer.EncounteredError += OnPlayerFailed;
                _mediaPlayer.EndReached += OnPlayerFailed;

                _mediaPlayer.Play();

                // Saved picture adjustments go on as the stream comes up, so a camera that needs
                // brightening is never briefly shown unbrightened. Re-applied once the first
                // frame exists too: the adjust filter attaches to the video output, which does
                // not exist yet at this point.
                ApplyAdjustments();
            }
            catch (Exception ex)
            {
                SetStatus(CameraStatus.Error, "error");
                System.Diagnostics.Debug.WriteLine($"Camera '{Camera.Name}' failed to start: {ex.Message}");
                ScheduleReconnect();
            }
        }

        private async Task ResolveYouTubeAndPlayAsync(string videoUrl, int generation, CancellationTokenSource resolution)
        {
            try
            {
                var streamUrl = await YouTubeResolver.ResolveAsync(videoUrl, resolution.Token);
                if (_disposed || !IsRunning || generation != _playbackGeneration) return;
                StartPlaybackCore(streamUrl, generation, resolveYouTube: false, "connecting…");
            }
            catch (OperationCanceledException) { /* playback was stopped or replaced */ }
            catch (Exception ex)
            {
                if (_disposed || !IsRunning || generation != _playbackGeneration) return;
                System.Diagnostics.Debug.WriteLine($"YouTube playback failed: {ex.Message}");
                SetStatus(CameraStatus.Error, "reconnecting…");
                ScheduleReconnect();
            }
            finally
            {
                if (ReferenceEquals(_youtubeResolution, resolution)) _youtubeResolution = null;
                resolution.Dispose();
            }
        }

        private void CancelYouTubeResolution()
        {
            var resolution = _youtubeResolution;
            _youtubeResolution = null;
            resolution?.Cancel();
        }

        private void OnPlayerPlaying(object? sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // BeginInvoke is queued, so this can land after the tile was stopped or disposed.
                if (_disposed || !IsRunning) return;
                SetStatus(CameraStatus.Live, "live");
                ApplyAdjustments();
                StartAspectProbe();
            }));

        /// <summary>
        /// Polls for the decoded frame size after playback starts. MediaPlayer.Size is not
        /// populated at the instant the Playing event fires — the video output has not been set
        /// up yet — so asking once there always came back empty and the host was left assuming
        /// an aspect instead of knowing one.
        /// </summary>
        private void StartAspectProbe()
        {
            // Runs on every playback, not just the first: it is also what reveals the video once
            // a frame has been decoded, and a restarted stream is white again until then.
            if (_aspectProbe != null) return;

            int attempts = 0;
            _aspectProbe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _aspectProbe.Tick += (_, _) =>
            {
                attempts++;
                if (_disposed || !IsRunning || _frameSeen || attempts > 80)
                {
                    StopAspectProbe();
                    return;
                }

                var player = _mediaPlayer;
                if (player == null) return;

                try
                {
                    uint width = 0, height = 0;
                    if (player.Size(0, ref width, ref height) && width > 0 && height > 0)
                    {
                        _frameSeen = true;
                        StopAspectProbe();
                        PlaceholderPanel.Visibility = Visibility.Collapsed;

                        // The video output now exists, so this is the first moment the adjust
                        // filter can actually attach.
                        ApplyAdjustments();

                        if (VideoAspect == null)
                        {
                            VideoAspect = width / (double)height;
                            VideoAspectKnown?.Invoke();
                        }
                    }
                }
                catch { /* keep trying until the attempt budget runs out */ }
            };
            _aspectProbe.Start();
        }

        private void StopAspectProbe()
        {
            _aspectProbe?.Stop();
            _aspectProbe = null;
        }

        private void OnPlayerFailed(object? sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(HandlePlaybackFailure));

        private void HandlePlaybackFailure()
        {
            if (_disposed) return;
            SetStatus(CameraStatus.Error, "reconnecting…");
            ScheduleReconnect();
        }

        /// <summary>
        /// Stops this tile’s stream and releases its decoder without tearing the tile down —
        /// StartPlayback brings it back. A hidden tile that keeps streaming still consumes
        /// bandwidth and a hardware decoder slot, which is what corrupted the visible feeds when
        /// every store’s cameras ran at once.
        /// </summary>
        public void StopPlayback(string label = "stopped")
        {
            if (!IsRunning) return;
            ++_playbackGeneration;
            CancelYouTubeResolution();
            IsRunning = false;
            _reconnectTimer.Stop();
            StopAspectProbe();
            DisposeMediaPlayer();
            SetStatus(CameraStatus.Stopped, label);
        }

        private void ScheduleReconnect()
        {
            // A stopped tile must not resurrect itself through the reconnect timer.
            if (_disposed || !IsRunning) return;
            _reconnectTimer.Stop();
            _reconnectTimer.Start();
        }

        private void SetStatus(CameraStatus status, string label)
        {
            StatusText.Text = label;

            bool live = status == CameraStatus.Live;
            PlaceholderPanel.Visibility = live && _frameSeen ? Visibility.Collapsed : Visibility.Visible;

            PlaceholderText.Text = status switch
            {
                CameraStatus.Connecting => "Connecting…",
                CameraStatus.Error => "Reconnecting…",
                CameraStatus.Stopped => "Stopped",
                _ => "Starting video…"
            };
            StatusDot.Fill = status switch
            {
                CameraStatus.Live => (Brush)FindResource("OkBrush"),
                CameraStatus.Error => (Brush)FindResource("ErrorBrush"),
                // Stopped is not a warning - a grid of paused cameras should read as calm, not as
                // a wall of yellow alerts.
                CameraStatus.Stopped => (Brush)FindResource("TextSecondary"),
                _ => (Brush)FindResource("WarnBrush")
            };
        }

        /// <summary>Tells the tile which arrows can move it from where it now sits.</summary>
        public void SetMoveAvailability(bool up, bool down, bool left, bool right)
        {
            _canUp = up; _canDown = down; _canLeft = left; _canRight = right;
            HideAllArrows(immediate: true);
        }

        private bool CanMove(MoveDirection d) => d switch
        {
            MoveDirection.Up => _canUp,
            MoveDirection.Down => _canDown,
            MoveDirection.Left => _canLeft,
            _ => _canRight
        };

        private static MoveDirection DirectionOf(object sender) =>
            Enum.Parse<MoveDirection>((string)((FrameworkElement)sender).Tag);

        private Popup PopupFor(MoveDirection d) => d switch
        {
            MoveDirection.Up => UpArrowPopup,
            MoveDirection.Down => DownArrowPopup,
            MoveDirection.Left => LeftArrowPopup,
            _ => RightArrowPopup
        };

        private Button ArrowFor(MoveDirection d) => d switch
        {
            MoveDirection.Up => MoveUpButton,
            MoveDirection.Down => MoveDownButton,
            MoveDirection.Left => MoveLeftButton,
            _ => MoveRightButton
        };

        private Border EdgeFor(MoveDirection d) => d switch
        {
            MoveDirection.Up => EdgeUp,
            MoveDirection.Down => EdgeDown,
            MoveDirection.Left => EdgeLeft,
            _ => EdgeRight
        };

        private void Edge_MouseEnter(object sender, MouseEventArgs e)
        {
            var direction = DirectionOf(sender);
            if (CanMove(direction)) ShowArrow(direction);
        }

        private void Edge_MouseLeave(object sender, MouseEventArgs e) => ScheduleArrowCheck();

        private void Arrow_MouseLeave(object sender, MouseEventArgs e) => ScheduleArrowCheck();

        private void Host_Deactivated(object? sender, EventArgs e)
        {
            HideAllArrows(immediate: true);
            SourcePopup.IsOpen = false;
        }

        private void ShowArrow(MoveDirection direction)
        {
            _arrowsWanted.Add(direction);
            var popup = PopupFor(direction);
            var arrow = ArrowFor(direction);

            PositionArrow(direction, popup, arrow);
            if (!popup.IsOpen)
            {
                arrow.BeginAnimation(OpacityProperty, null);
                arrow.Opacity = 0;
                popup.IsOpen = true;
            }
            arrow.BeginAnimation(OpacityProperty, new DoubleAnimation(1, ArrowFade));
        }

        /// <summary>Places the arrow just inside its edge of the video area, centred along it.</summary>
        private void PositionArrow(MoveDirection direction, Popup popup, Button arrow)
        {
            double width = ContentGrid.ActualWidth;
            double height = ContentGrid.ActualHeight;
            double top = HeaderBar.ActualHeight; // below the name bar, over the video itself
            double size = arrow.Width;

            (popup.HorizontalOffset, popup.VerticalOffset) = direction switch
            {
                MoveDirection.Up => ((width - size) / 2, top + ArrowInset),
                MoveDirection.Down => ((width - size) / 2, height - size - ArrowInset),
                MoveDirection.Left => (ArrowInset, top + (height - top - size) / 2),
                _ => (width - size - ArrowInset, top + (height - top - size) / 2)
            };
        }

        /// <summary>
        /// Hides arrows the mouse is no longer on, after a short grace period. Moving from an edge
        /// strip onto its arrow crosses into the arrow's own popup window, which WPF reports as
        /// leaving the strip - hiding straight away would snatch the arrow from under the cursor.
        /// </summary>
        private void ScheduleArrowCheck()
        {
            if (_arrowCheck == null)
            {
                _arrowCheck = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                _arrowCheck.Tick += (_, _) =>
                {
                    _arrowCheck.Stop();
                    foreach (var direction in _arrowsWanted.ToList())
                    {
                        if (!EdgeFor(direction).IsMouseOver && !ArrowFor(direction).IsMouseOver)
                            HideArrow(direction, immediate: false);
                    }
                };
            }
            _arrowCheck.Stop();
            _arrowCheck.Start();
        }

        private void HideArrow(MoveDirection direction, bool immediate)
        {
            _arrowsWanted.Remove(direction);
            var popup = PopupFor(direction);
            var arrow = ArrowFor(direction);
            if (!popup.IsOpen) return;

            if (immediate)
            {
                arrow.BeginAnimation(OpacityProperty, null);
                arrow.Opacity = 0;
                popup.IsOpen = false;
                return;
            }

            var fade = new DoubleAnimation(0, ArrowFade);
            // The mouse may have come back during the fade; only close if it is still unwanted.
            fade.Completed += (_, _) =>
            {
                if (!_arrowsWanted.Contains(direction)) popup.IsOpen = false;
            };
            arrow.BeginAnimation(OpacityProperty, fade);
        }

        private void HideAllArrows(bool immediate)
        {
            _arrowCheck?.Stop();
            foreach (var direction in Enum.GetValues<MoveDirection>())
                HideArrow(direction, immediate);
        }

        /// <summary>
        /// Gives this window the list of cameras it may be switched to. Passing an empty list
        /// (or only this camera) leaves the picker visible but inert, so the chevron never
        /// promises a choice that is not there.
        /// </summary>
        public void SetSourceOptions(IReadOnlyList<Camera> options)
        {
            _sourceOptions = options;
            bool any = options.Any(c => c.Id != Camera.Id);
            SourceChevron.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            SourceButton.IsEnabled = any;
        }

        private void SourceButton_Click(object sender, RoutedEventArgs e)
        {
            SourceSearch.Text = "";
            PopulateSourceList("");
            SourcePopup.IsOpen = true;
        }

        private void SourcePopup_Opened(object sender, EventArgs e)
        {
            SourceSearch.Focus();
            // Arrows anchored to this tile would otherwise hang over the open list.
            HideAllArrows(immediate: true);
        }

        private void SourceSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            SourceSearchHint.Visibility = string.IsNullOrEmpty(SourceSearch.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
            PopulateSourceList(SourceSearch.Text);
        }

        /// <summary>
        /// Fills the picker, matching on name, class and URL so a camera can be found by whichever
        /// of those the user actually remembers.
        /// </summary>
        private void PopulateSourceList(string search)
        {
            var matches = _sourceOptions.Where(c => Matches(c, search)).ToList();

            SourceList.SelectionChanged -= SourceList_SelectionChanged;
            SourceList.Items.Clear();

            foreach (var camera in matches)
            {
                bool current = camera.Id == Camera.Id;
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new TextBlock
                {
                    // A tick marks the camera already in this window, so the list says where you
                    // are as well as where you can go.
                    Text = current ? "" : "",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 11,
                    Opacity = current ? 1 : 0.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
                var label = new StackPanel();
                label.Children.Add(new TextBlock
                {
                    Text = camera.Name,
                    FontSize = 13,
                    FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (!string.IsNullOrWhiteSpace(camera.Store))
                {
                    label.Children.Add(new TextBlock
                    {
                        Text = camera.Store,
                        FontSize = 11,
                        Foreground = (Brush)FindResource("TextSecondary"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                row.Children.Add(label);

                SourceList.Items.Add(new ListBoxItem
                {
                    Content = row,
                    Tag = camera,
                    Style = (Style)FindResource("SourceListItem"),
                    IsSelected = current,
                    ToolTip = camera.Url
                });
            }

            SourceEmptyText.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SourceEmptyText.Text = string.IsNullOrWhiteSpace(search)
                ? "No other cameras in this view."
                : $"No camera matches “{search}”.";
            SourceList.SelectionChanged += SourceList_SelectionChanged;
        }

        private static bool Matches(Camera camera, string search)
        {
            if (string.IsNullOrWhiteSpace(search)) return true;
            search = search.Trim();
            return Contains(camera.Name, search) || Contains(camera.Store, search) || Contains(camera.Url, search);

            static bool Contains(string? value, string term) =>
                value != null && value.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        private void SourceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SourceList.SelectedItem is not ListBoxItem { Tag: Camera chosen }) return;
            SourcePopup.IsOpen = false;
            if (chosen.Id == Camera.Id) return;
            SourceChangeRequested?.Invoke(this, chosen);
        }

        /// <summary>
        /// Pushes this camera's saved picture adjustments into the running player. Called on every
        /// slider tick as well as at playback start — LibVLC applies them to the next frame, so
        /// there is no restart and no visible interruption to the feed.
        /// </summary>
        /// <summary>
        /// Re-reads whatever the Camera object now says. Tiles are kept and reused across layout
        /// passes, keyed by camera id, so a camera renamed in Settings would otherwise keep the
        /// name it was built with until the tile happened to be rebuilt.
        /// </summary>
        public void RefreshFromCamera() => NameText.Text = Camera.Name;

        public void ApplyAdjustments() => Camera.Adjustments.ApplyTo(_mediaPlayer);

        /// <summary>
        /// Completes when the last player's native teardown has actually finished.
        ///
        /// This matters because the teardown is deliberately OFF the UI thread (Stop() blocks
        /// until LibVLC winds its workers down), so StopPlayback returns while the video output
        /// is still being destroyed. Attaching a new player to this same VideoView in that window
        /// crashed the process inside a half-unloaded D3D11 — which is exactly what restarting a
        /// grid of tiles for a filter change does, unless it waits for this.
        /// </summary>
        public Task Teardown { get; private set; } = Task.CompletedTask;

        private void Move_Click(object sender, RoutedEventArgs e)
        {
            var direction = DirectionOf(sender);
            // Gone before the tile moves: the popups are anchored to this tile's old position.
            HideAllArrows(immediate: true);
            if (CanMove(direction)) MoveRequested?.Invoke(this, direction);
        }

        private void FullscreenButton_Click(object sender, RoutedEventArgs e) =>
            RaiseEvent(new RoutedEventArgs(FullscreenRequestedEvent, this));

        private void ReconnectButton_Click(object sender, RoutedEventArgs e) => StartPlayback();

        private void RecordButton_Click(object sender, RoutedEventArgs e) => RecordToggleRequested?.Invoke(this);

        private void RecBadge_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // not the start of a double-click-to-expand
            RecordToggleRequested?.Invoke(this);
        }

        /// <summary>
        /// Shows whether this camera is being recorded. The recording itself lives in
        /// RecordingManager, not here, so it carries on when this tile is torn down; the host
        /// calls this whenever a recording changes and once a second for the clock.
        /// </summary>
        public void ShowRecording(Recording? recording, string startHint)
        {
            if (recording == null)
            {
                RecBadge.Visibility = Visibility.Collapsed;
                RecordButton.Content = "\uE7C8";
                RecordButton.Foreground = (Brush)FindResource("TextPrimary");
                RecordButton.ToolTip = $"Start recording — {startHint}";
                return;
            }

            RecBadge.Visibility = Visibility.Visible;
            RecDot.Opacity = recording.State == RecordingState.Recording ? 1 : 0.4;
            RecText.Text = recording.State switch
            {
                RecordingState.Recording => $"REC {recording.Clock}",
                RecordingState.Starting => "REC starting…",
                _ => $"REC reconnecting… {recording.Clock}"
            };
            RecordButton.Content = "\uE71A"; // Stop
            RecordButton.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4));
            RecordButton.ToolTip = "Stop recording";
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e) =>
            RaiseEvent(new RoutedEventArgs(RemoveRequestedEvent, this));

        private void DisposeMediaPlayer()
        {
            var player = _mediaPlayer;
            if (player == null) return;
            _mediaPlayer = null;

            // Detach first so a callback arriving mid-teardown cannot touch a player that is
            // being disposed, and cannot queue more work against this tile.
            player.Playing -= OnPlayerPlaying;
            player.EncounteredError -= OnPlayerFailed;
            player.EndReached -= OnPlayerFailed;

            Video.MediaPlayer = null; // a WPF control property: must be set on the UI thread

            // Stop() blocks until LibVLC has wound its worker threads down. Doing that on the UI
            // thread is what hung the app when switching stores stopped ~26 players in one go,
            // so the blocking part runs on the thread pool instead.
            var finished = new TaskCompletionSource();
            Teardown = finished.Task;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { player.Stop(); player.Dispose(); }
                catch { /* ignore teardown races */ }
                finally { finished.TrySetResult(); }
            });
        }

        public void Dispose()
        {
            _disposed = true;
            ++_playbackGeneration;
            CancelYouTubeResolution();
            HideAllArrows(immediate: true);
            SourcePopup.IsOpen = false;
            IsRunning = false;
            _reconnectTimer.Stop();
            StopAspectProbe();
            DisposeMediaPlayer();

            // Disposing the VideoView is what actually destroys its native video window and the
            // overlay window that hosts the placeholder. Dropping the tile without this leaves
            // both on screen, unowned, painting over whatever replaced it.
            try { Video.Dispose(); } catch { /* already torn down */ }
        }
    }
}
