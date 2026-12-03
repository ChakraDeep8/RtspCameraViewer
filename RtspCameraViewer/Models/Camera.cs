using System;
using System.Text;
using RtspCameraViewer.Services;

namespace RtspCameraViewer.Models
{
    /// <summary>
    /// Represents a single RTSP camera entry saved by the user.
    /// </summary>
    public class Camera
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name { get; set; } = "Camera";

        /// <summary>
        /// RTSP URL without embedded credentials, or a public YouTube video URL.
        /// If the user pastes a URL that already contains user:pass@, it is kept as-is
        /// and Username/Password are left empty.
        /// </summary>
        public string Url { get; set; } = string.Empty;

        public string? Username { get; set; }

        public string? Password { get; set; }

        /// <summary>
        /// Store/site code this camera belongs to, used to group cameras in the storewise view
        /// (e.g. imported from an Excel sheet, or derived from the device name). Null/empty
        /// means unassigned.
        /// </summary>
        public string? Store { get; set; }

        /// <summary>
        /// Which of the DVR's parallel encodings to request. Held as a preference and applied at
        /// playback rather than written into Url, so switching back to full resolution restores
        /// exactly the URL the user supplied instead of a reconstruction of it.
        /// </summary>
        public StreamQuality Quality { get; set; } = StreamQuality.AsConfigured;

        /// <summary>
        /// Shape to display this camera at, as "W:H" (e.g. "1080:720"), or null to show the
        /// stream exactly as it arrives. This is a DISPLAY setting: the decoder still receives
        /// whatever the camera sends, and the rendered pixel size is the tile's, so this changes
        /// the picture's shape rather than its resolution.
        /// </summary>
        public string? DisplayAspect { get; set; }

        /// <summary>How to reach <see cref="DisplayAspect"/> — by stretching, or by cropping.</summary>
        public DisplayFit DisplayFit { get; set; } = DisplayFit.Stretch;

        /// <summary>
        /// Picture adjustments (brightness, contrast, saturation, hue, gamma) applied to this
        /// camera's live feed. Held per camera rather than per view because the reason to reach
        /// for them is usually the camera itself — a dark stairwell, a washed-out forecourt — so
        /// the correction should follow that camera into whichever view shows it.
        /// </summary>
        public VideoAdjustments Adjustments { get; set; } = new();

        /// <summary>
        /// Id of the <see cref="FilterPreset"/> applied to this camera ("none" when untouched).
        /// Stored beside <see cref="Adjustments"/> rather than instead of them: a preset seeds the
        /// sliders, and the sliders can then be nudged on top without losing which preset it was.
        /// </summary>
        public string PresetId { get; set; } = FilterPreset.NoneId;

        /// <summary>
        /// Position in the grid, set by the move arrows. One global sequence across every
        /// class, so an order chosen in a filtered view stays consistent in All Classes.
        /// Null until first assigned; unassigned cameras are appended after the ordered ones.
        /// </summary>
        public int? Order { get; set; }

        /// <summary>
        /// Builds the effective RTSP URL used for playback: the saved URL pointed at the
        /// preferred stream, with credentials injected if they were supplied separately.
        /// </summary>
        public string GetPlaybackUrl()
        {
            if (string.IsNullOrWhiteSpace(Url))
                return string.Empty;

            if (VideoSource.IsYouTubeUrl(Url))
                return Url;

            var url = StreamQualityRewriter.Apply(Url, Quality);

            if (string.IsNullOrWhiteSpace(Username))
                return url;

            try
            {
                var uri = new Uri(url);
                var userInfo = string.IsNullOrEmpty(Password)
                    ? Uri.EscapeDataString(Username)
                    : $"{Uri.EscapeDataString(Username)}:{Uri.EscapeDataString(Password)}";

                var sb = new StringBuilder();
                sb.Append(uri.Scheme).Append("://").Append(userInfo).Append('@').Append(uri.Host);
                if (!uri.IsDefaultPort)
                    sb.Append(':').Append(uri.Port);
                sb.Append(uri.PathAndQuery);
                return sb.ToString();
            }
            catch
            {
                // Fall back to the raw URL if it isn't a well-formed absolute URI.
                return url;
            }
        }

        public override string ToString() => Name;
    }
}
