using System;
using System.Linq;

namespace RtspCameraViewer.Services
{
    public static class VideoSource
    {
        public static bool IsRtspUrl(string? value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("rtsps", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(uri.Host);

        public static bool IsYouTubeUrl(string? value) => GetYouTubeVideoId(value) != null;

        public static string? GetYouTubeVideoId(string? value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            var host = uri.Host.ToLowerInvariant();
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string? id = null;

            if (host is "youtu.be" or "www.youtu.be")
                id = parts.FirstOrDefault();
            else if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com")
            {
                if (parts.Length == 1 && parts[0] == "watch")
                    id = uri.Query.TrimStart('?').Split('&')
                        .Where(p => p.StartsWith("v=", StringComparison.OrdinalIgnoreCase))
                        .Select(p => Uri.UnescapeDataString(p[2..]))
                        .FirstOrDefault();
                else if (parts.Length == 2 && parts[0] is ("shorts" or "live" or "embed"))
                    id = parts[1];
            }

            return id is { Length: 11 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? id : null;
        }

        public static bool IsSupportedUrl(string? value) => IsRtspUrl(value) || IsYouTubeUrl(value);
    }
}
