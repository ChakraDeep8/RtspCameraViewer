using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RtspCameraViewer.Services
{
    /// <summary>Resolves a public YouTube video to a URL LibVLC can play.</summary>
    public static class YouTubeResolver
    {
        public static async Task<string> ResolveAsync(string videoUrl, CancellationToken cancellationToken)
        {
            if (!VideoSource.IsYouTubeUrl(videoUrl))
                throw new ArgumentException("Invalid YouTube video link.", nameof(videoUrl));

            var toolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
            var executable = Path.Combine(toolsDir, "yt-dlp.exe");
            if (!File.Exists(executable) || !File.Exists(Path.Combine(toolsDir, "deno.exe")))
                throw new FileNotFoundException("YouTube playback tools are missing. Reinstall the app.");

            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = toolsDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
            {
                "--ignore-config", "--no-update", "--no-playlist", "--no-warnings",
                "--socket-timeout", "12", "--get-url", "--format", "best[ext=mp4]/bv*[ext=mp4]/bv*/best", "--", videoUrl
            })
                start.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = start };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var started = false;

            try
            {
                process.Start();
                started = true;
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                var text = await output;
                _ = await errors; // Drain stderr, but do not expose signed playback URLs or account details.

                if (process.ExitCode != 0)
                    throw new InvalidOperationException("YouTube video is unavailable or cannot be played.");

                var stream = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(line => Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                                            uri.Scheme is "http" or "https");
                return stream ?? throw new InvalidOperationException("No playable YouTube stream was found.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("YouTube did not respond in time.");
            }
            finally
            {
                if (started && !process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
                }
            }
        }
    }
}
