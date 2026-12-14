using System;
using System.IO;
using System.Text.Json;

namespace RtspCameraViewer.Services
{
    /// <summary>
    /// Where recordings go and how long the next one runs, remembered between sessions in
    /// %AppData%\RtspCameraViewer\recording.json.
    ///
    /// Kept apart from cameras.json on purpose: this is a preference about the machine (which
    /// drive has room), not about any camera, and a seed camera list copied to another machine
    /// should not drag a path that does not exist there along with it.
    /// </summary>
    public class RecordingSettings
    {
        /// <summary>Folder recordings are written under, one sub-folder per day.</summary>
        public string Folder { get; set; } = DefaultFolder;

        /// <summary>
        /// Length of the next recording in minutes; 0 means "until I stop it". The record button
        /// on a tile uses this too, so one choice in the Record panel sets both.
        /// </summary>
        public int LengthMinutes { get; set; }

        /// <summary>The last custom length typed in, so picking Custom again starts from it.</summary>
        public int CustomMinutes { get; set; } = 10;

        public const int MaxMinutes = 24 * 60;

        public static string DefaultFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "RtspCameraViewer");

        public TimeSpan? Length => LengthMinutes > 0 ? TimeSpan.FromMinutes(LengthMinutes) : null;

        /// <summary>"until stopped", "2 min", "1 h 30 min" — for tooltips and the panel header.</summary>
        public static string Describe(int minutes) => minutes switch
        {
            <= 0 => "until stopped",
            < 60 => $"{minutes} min",
            _ when minutes % 60 == 0 => $"{minutes / 60} h",
            _ => $"{minutes / 60} h {minutes % 60} min"
        };

        private static readonly string StoreFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RtspCameraViewer", "recording.json");

        public static RecordingSettings Load()
        {
            try
            {
                if (File.Exists(StoreFile) &&
                    JsonSerializer.Deserialize<RecordingSettings>(File.ReadAllText(StoreFile)) is { } s)
                {
                    if (string.IsNullOrWhiteSpace(s.Folder)) s.Folder = DefaultFolder;
                    s.LengthMinutes = Math.Clamp(s.LengthMinutes, 0, MaxMinutes);
                    s.CustomMinutes = Math.Clamp(s.CustomMinutes, 1, MaxMinutes);
                    return s;
                }
            }
            catch
            {
                // A damaged preferences file is not worth refusing to start over.
            }
            return new RecordingSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StoreFile)!);
                File.WriteAllText(StoreFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
                // Losing a remembered folder is an inconvenience, not a failure to report.
            }
        }
    }
}
