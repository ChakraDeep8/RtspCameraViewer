using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspCameraViewer.Models;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RtspCameraViewer.Services
{
    public enum RecordingState { Starting, Recording, Reconnecting }

    /// <summary>One camera being recorded: when it started, when it stops, and how it is doing.</summary>
    public sealed class Recording
    {
        internal Recording(Camera camera, DateTime startedAt, TimeSpan? length, string folder)
        {
            Camera = camera;
            StartedAt = startedAt;
            EndsAt = length is { } l ? startedAt + l : null;
            Folder = folder;
        }

        public Camera Camera { get; }
        public DateTime StartedAt { get; }

        /// <summary>When the timer stops it; null for "until I stop it".</summary>
        public DateTime? EndsAt { get; }

        /// <summary>The day folder this recording's files are written into.</summary>
        public string Folder { get; }

        public RecordingState State { get; internal set; } = RecordingState.Starting;

        /// <summary>Files written so far. More than one when the stream dropped and came back.</summary>
        public int FileCount { get; internal set; }

        public TimeSpan Elapsed => DateTime.Now - StartedAt;

        public TimeSpan? Remaining => EndsAt is { } end
            ? (end > DateTime.Now ? end - DateTime.Now : TimeSpan.Zero)
            : null;

        /// <summary>Short clock for a tile header: "02:13", or "3:47 left" on a timer.</summary>
        public string Clock => Remaining is { } left ? $"{Format(left)} left" : Format(Elapsed);

        public static string Format(TimeSpan t) => t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";

        // ---- owned by RecordingManager, UI thread only ----
        internal MediaPlayer? Player;
        internal string? CurrentFile;
        internal int Segment;
        internal int Generation;
        internal DateTime? RetryAt;
        internal CancellationTokenSource? Resolution;
        internal Action? DetachEvents;
    }

    /// <summary>
    /// Records any number of cameras at the same time, each to its own MP4, independently of what
    /// the grid is showing.
    ///
    /// Each recording opens its OWN connection to the camera rather than tapping the tile's player.
    /// That costs one more RTSP session per recorded camera, but it is what lets a recording carry
    /// on when its camera is swapped out of a window, its class is no longer on screen, or a filter
    /// change restarts the tile — and stopping a recording never interrupts the live picture.
    ///
    /// The stream is COPIED into the file, not re-encoded: no decoder, no encoder, so recording a
    /// dozen cameras costs network and disk rather than CPU, and the file is exactly the quality the
    /// camera sent. (Picture filters are display-only and are not burnt in for the same reason.)
    ///
    /// Audio is left out. MP4 cannot hold the G.711 audio most DVRs send, and asking VLC to put it
    /// there fails the whole recording; surveillance audio is rarely there or wanted anyway.
    ///
    /// If the stream drops, the file written so far is closed properly — so it plays — and a new
    /// "part 2" file starts when the camera comes back, until the timer runs out or Stop is pressed.
    /// </summary>
    public sealed class RecordingManager : IDisposable
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

        private readonly Dispatcher _ui;
        private readonly Dictionary<string, Recording> _active = new();
        private readonly DispatcherTimer _clock;
        private readonly object _finishingLock = new();
        private readonly List<Task> _finishing = new();
        private LibVLC? _vlc;
        private bool _disposed;

        public RecordingSettings Settings { get; } = RecordingSettings.Load();

        /// <summary>A recording started, stopped, or changed state. Raised on the UI thread.</summary>
        public event Action? Changed;

        /// <summary>Once a second while anything is recording, for clocks. Raised on the UI thread.</summary>
        public event Action? Tick;

        /// <summary>A recording ended — by Stop or by its timer. Raised on the UI thread.</summary>
        public event Action<Recording>? Finished;

        public RecordingManager(Dispatcher ui)
        {
            _ui = ui;
            _clock = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromSeconds(1) };
            _clock.Tick += (_, _) => OnClock();
        }

        public IReadOnlyCollection<Recording> Active => _active.Values;

        public Recording? Get(string cameraId) => _active.TryGetValue(cameraId, out var r) ? r : null;

        public bool IsRecording(string cameraId) => _active.ContainsKey(cameraId);

        /// <summary>
        /// Starts recording a camera, for <paramref name="length"/> or until stopped. Returns an
        /// error to show the user, or null on success (including "already recording").
        /// </summary>
        public string? Start(Camera camera, TimeSpan? length)
        {
            if (_disposed) return "The app is closing.";
            if (_active.ContainsKey(camera.Id)) return null;
            if (string.IsNullOrWhiteSpace(camera.Url)) return $"\"{camera.Name}\" has no URL.";

            var startedAt = DateTime.Now;
            string folder;
            try
            {
                folder = Path.Combine(Settings.Folder, startedAt.ToString("yyyy-MM-dd"));
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                return $"Cannot write to the recordings folder:\n{Settings.Folder}\n\n{ex.Message}";
            }

            var recording = new Recording(camera, startedAt, length, folder);
            _active[camera.Id] = recording;
            StartSegment(recording);

            if (!_clock.IsEnabled) _clock.Start();
            Changed?.Invoke();
            return null;
        }

        public void Stop(string cameraId)
        {
            if (!_active.Remove(cameraId, out var recording)) return;
            Halt(recording);
            if (_active.Count == 0) _clock.Stop();
            Changed?.Invoke();
            Finished?.Invoke(recording);
        }

        public void StopAll()
        {
            foreach (var id in _active.Keys.ToList()) Stop(id);
        }

        /// <summary>
        /// Completes once every stopped recording has finished writing its file. An MP4 is only
        /// playable once its index has been written at the end, so the app must not exit before.
        /// </summary>
        public Task WhenFilesClosedAsync()
        {
            lock (_finishingLock) return Task.WhenAll(_finishing.ToArray());
        }

        // ------------------------------------------------------------------------------------

        private void OnClock()
        {
            var now = DateTime.Now;
            foreach (var recording in _active.Values.ToList())
            {
                if (recording.EndsAt is { } end && now >= end)
                    Stop(recording.Camera.Id);
                else if (recording.RetryAt is { } retry && now >= retry)
                    StartSegment(recording);
            }
            Tick?.Invoke();
        }

        private void StartSegment(Recording recording)
        {
            recording.Segment++;
            var generation = ++recording.Generation;
            recording.RetryAt = null;

            var url = recording.Camera.GetPlaybackUrl();
            if (VideoSource.IsYouTubeUrl(url))
            {
                var resolution = new CancellationTokenSource();
                recording.Resolution = resolution;
                _ = ResolveThenRecordAsync(recording, generation, url, resolution);
            }
            else
            {
                StartPlayer(recording, generation, url);
            }
        }

        private async Task ResolveThenRecordAsync(Recording recording, int generation, string videoUrl,
                                                  CancellationTokenSource resolution)
        {
            try
            {
                var streamUrl = await YouTubeResolver.ResolveAsync(videoUrl, resolution.Token);
                if (IsCurrent(recording, generation)) StartPlayer(recording, generation, streamUrl);
            }
            catch (OperationCanceledException) { /* stopped while resolving */ }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Recording '{recording.Camera.Name}': {ex.Message}");
                if (IsCurrent(recording, generation)) ScheduleRetry(recording);
            }
            finally
            {
                if (ReferenceEquals(recording.Resolution, resolution)) recording.Resolution = null;
                resolution.Dispose();
            }
        }

        private void StartPlayer(Recording recording, int generation, string url)
        {
            try
            {
                _vlc ??= new LibVLC(enableDebugLogs: false);

                var file = NextFileName(recording);
                using var media = new Media(_vlc, url, FromType.FromLocation);
                media.AddOption(":rtsp-tcp");
                media.AddOption(":network-caching=1000");
                media.AddOption(":no-audio");
                media.AddOption(":no-spu");
                // Copy the stream into an MP4, untouched. The path goes in single quotes with
                // forward slashes: VLC's option parser treats backslashes as escapes, and Windows
                // accepts either separator.
                media.AddOption($":sout=#std{{access=file,mux=mp4,dst='{EscapeForChain(file)}'}}");

                var player = new MediaPlayer(media);

                EventHandler<EventArgs> playing = (_, _) => _ui.InvokeAsync(() =>
                {
                    if (!IsCurrent(recording, generation)) return;
                    recording.State = RecordingState.Recording;
                    Changed?.Invoke();
                });
                EventHandler<EventArgs> failed = (_, _) => _ui.InvokeAsync(() => OnSegmentEnded(recording, generation, endOfVideo: false));
                EventHandler<EventArgs> ended = (_, _) => _ui.InvokeAsync(() => OnSegmentEnded(recording, generation, endOfVideo: true));

                player.Playing += playing;
                player.EncounteredError += failed;
                player.EndReached += ended;
                recording.DetachEvents = () =>
                {
                    player.Playing -= playing;
                    player.EncounteredError -= failed;
                    player.EndReached -= ended;
                };

                recording.Player = player;
                recording.CurrentFile = file;
                recording.FileCount++;
                recording.State = recording.Segment == 1 ? RecordingState.Starting : RecordingState.Reconnecting;
                player.Play();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Recording '{recording.Camera.Name}' failed to start: {ex.Message}");
                ReleasePlayer(recording);
                ScheduleRetry(recording);
            }
        }

        private void OnSegmentEnded(Recording recording, int generation, bool endOfVideo)
        {
            if (!IsCurrent(recording, generation)) return;

            // A YouTube video that has played to its end is finished, not dropped: reconnecting
            // would only record it again from the start. A camera never "ends" — for RTSP this is
            // the connection going away.
            if (endOfVideo && VideoSource.IsYouTubeUrl(recording.Camera.Url))
            {
                Stop(recording.Camera.Id);
                return;
            }

            ReleasePlayer(recording);
            ScheduleRetry(recording);
        }

        private void ScheduleRetry(Recording recording)
        {
            recording.State = RecordingState.Reconnecting;
            recording.RetryAt = DateTime.Now + RetryDelay;
            Changed?.Invoke();
        }

        private bool IsCurrent(Recording recording, int generation) =>
            !_disposed && generation == recording.Generation &&
            _active.TryGetValue(recording.Camera.Id, out var r) && ReferenceEquals(r, recording);

        private void Halt(Recording recording)
        {
            recording.Generation++;
            recording.RetryAt = null;
            recording.Resolution?.Cancel();
            ReleasePlayer(recording);
        }

        /// <summary>
        /// Stops the player on the thread pool: Stop() blocks while VLC flushes and closes the MP4,
        /// and doing that on the UI thread for several cameras at once would freeze the window.
        /// </summary>
        private void ReleasePlayer(Recording recording)
        {
            var player = recording.Player;
            var file = recording.CurrentFile;
            recording.DetachEvents?.Invoke();
            recording.DetachEvents = null;
            recording.Player = null;
            recording.CurrentFile = null;
            if (player == null) return;

            var task = Task.Run(() =>
            {
                try { player.Stop(); } catch { /* already stopped */ }
                try { player.Dispose(); } catch { /* teardown race */ }
                DeleteIfEmpty(file);
            });

            lock (_finishingLock) _finishing.Add(task);
            task.ContinueWith(t => { lock (_finishingLock) _finishing.Remove(t); }, TaskScheduler.Default);
        }

        /// <summary>A connection that never delivered a frame leaves a header-only file behind.</summary>
        private static void DeleteIfEmpty(string? file)
        {
            try
            {
                if (file != null && File.Exists(file) && new FileInfo(file).Length < 4096)
                    File.Delete(file);
            }
            catch { /* leave it; it is harmless */ }
        }

        private static string NextFileName(Recording recording)
        {
            var name = SafeFileName(recording.Camera.Name);
            var stamp = recording.StartedAt.ToString("yyyy-MM-dd HH-mm-ss");
            var part = recording.Segment > 1 ? $" part {recording.Segment}" : "";
            var path = Path.Combine(recording.Folder, $"{name} {stamp}{part}.mp4");

            for (int n = 2; File.Exists(path); n++)
                path = Path.Combine(recording.Folder, $"{name} {stamp}{part} ({n}).mp4");
            return path;
        }

        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '\'', '"', '{', '}', ',' }).ToHashSet();
            var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
            if (cleaned.Length == 0) cleaned = "Camera";
            return cleaned.Length > 60 ? cleaned[..60].TrimEnd() : cleaned;
        }

        private static string EscapeForChain(string path) =>
            path.Replace('\\', '/').Replace("'", "\\'");

        public void Dispose()
        {
            if (_disposed) return;
            StopAll();
            _disposed = true;
            _clock.Stop();

            // The instance must outlive the players still closing their files.
            var vlc = _vlc;
            _vlc = null;
            if (vlc != null)
                WhenFilesClosedAsync().ContinueWith(_ => { try { vlc.Dispose(); } catch { } }, TaskScheduler.Default);
        }
    }
}
