using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RtspCameraViewer.Controls;
using RtspCameraViewer.Models;
using RtspCameraViewer.Services;

namespace RtspCameraViewer
{
    /// <summary>
    /// Recording: the title-bar Record panel, the per-tile record buttons, and making sure every
    /// file is closed properly before the app exits. The recordings themselves live in
    /// <see cref="RecordingManager"/>, independent of which tiles exist.
    /// </summary>
    public partial class MainWindow
    {
        private RecordingManager _recorder = null!;

        /// <summary>Cameras ticked in the Record panel. Kept across openings of the panel.</summary>
        private readonly HashSet<string> _recordSelection = new();

        /// <summary>Status line of each row in the Record panel, updated every second.</summary>
        private readonly Dictionary<string, TextBlock> _recordRowStatus = new();

        private bool _suppressLengthChanged;
        private bool _closeAfterRecordings;

        private static readonly Brush RecordRed = new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4));

        private void InitRecording()
        {
            _recorder = new RecordingManager(Dispatcher);
            _recorder.Changed += OnRecordingsChanged;
            _recorder.Tick += OnRecordingsTick;
            _recorder.Finished += OnRecordingFinished;
            Closing += MainWindow_Closing;

            LoadLengthChoice();
            RecordFolderText.Text = _recorder.Settings.Folder;
            UpdateRecordButton();
        }

        private string LengthHint => RecordingSettings.Describe(_recorder.Settings.LengthMinutes);

        // ============================== Tiles ==============================

        private void Tile_RecordToggleRequested(CameraTile tile)
        {
            if (_recorder.IsRecording(tile.Camera.Id))
            {
                _recorder.Stop(tile.Camera.Id);
                return;
            }

            if (_recorder.Start(tile.Camera, _recorder.Settings.Length) is { } error)
                MessageBox.Show(this, error, "Record", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void RefreshTileRecording()
        {
            var hint = LengthHint;
            foreach (var tile in _tiles.Values)
                tile.ShowRecording(_recorder.Get(tile.Camera.Id), hint);
        }

        // ============================== Manager events ==============================

        private void OnRecordingsChanged()
        {
            UpdateRecordButton();
            RefreshTileRecording();
            if (RecordPopup.IsOpen) BuildRecordRows();
        }

        private void OnRecordingsTick()
        {
            RefreshTileRecording();
            foreach (var (id, status) in _recordRowStatus)
                SetRowStatus(status, _recorder.Get(id));
        }

        private void OnRecordingFinished(Recording recording)
        {
            ShowRecordMessage(
                $"Saved \"{recording.Camera.Name}\" ({Recording.Format(recording.Elapsed)}) at {DateTime.Now:HH:mm} to {recording.Folder}",
                isError: false);
        }

        private void UpdateRecordButton()
        {
            int count = _recorder.Active.Count;
            RecordButtonText.Text = count == 0 ? "Record" : $"Recording · {count}";
            RecordButtonText.Foreground = count == 0 ? (Brush)FindResource("TextPrimary") : RecordRed;
            RecordButtonDot.Opacity = count == 0 ? 0.75 : 1;

            RecordStopAllButton.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            RecordStopAllText.Text = count == 1 ? "Stop recording" : $"Stop all {count}";
            UpdateStartButton();
        }

        private void UpdateStartButton()
        {
            int n = _recordSelection.Count(id => !_recorder.IsRecording(id) && _cameras.Any(c => c.Id == id));
            RecordStartButton.Content = n <= 1 ? "Start recording" : $"Start recording {n} cameras";
            RecordStartButton.IsEnabled = n > 0;
        }

        // ============================== Panel ==============================

        private void Record_Click(object sender, RoutedEventArgs e) => RecordPopup.IsOpen = !RecordPopup.IsOpen;

        private void RecordPopup_Opened(object sender, EventArgs e)
        {
            // Forget cameras that have since been removed; with nothing ticked, start from what is
            // on screen, which is what "record this" most often means.
            _recordSelection.RemoveWhere(id => _cameras.All(c => c.Id != id));
            if (_recordSelection.Count == 0)
                foreach (var tile in GridHost.Children.OfType<CameraTile>())
                    _recordSelection.Add(tile.Camera.Id);

            BuildRecordRows();
        }

        /// <summary>
        /// One row per camera in the current view, plus any camera recording from another view —
        /// a recording must stay stoppable from here even after its class is no longer on screen.
        /// </summary>
        private void BuildRecordRows()
        {
            RecordCameraList.Children.Clear();
            _recordRowStatus.Clear();

            var inView = CamerasInView();
            var elsewhere = _recorder.Active.Select(r => r.Camera).Where(c => inView.All(v => v.Id != c.Id));
            var rows = inView.Concat(elsewhere).ToList();

            if (rows.Count == 0)
            {
                RecordCameraList.Children.Add(new TextBlock
                {
                    Text = "No cameras in this view.",
                    Foreground = (Brush)FindResource("TextSecondary"),
                    FontSize = 12,
                    Margin = new Thickness(0, 6, 0, 6)
                });
            }

            foreach (var camera in rows)
            {
                var recording = _recorder.Get(camera.Id);

                var row = new Grid { MinHeight = 30 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var check = new CheckBox
                {
                    Content = new TextBlock { Text = camera.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                    IsChecked = recording != null || _recordSelection.Contains(camera.Id),
                    // Already recording: nothing to start, and Stop is the button beside it.
                    IsEnabled = recording == null,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = camera.Store is { Length: > 0 } store ? $"{camera.Name} — {store}" : camera.Name
                };
                var id = camera.Id;
                check.Checked += (_, _) => { _recordSelection.Add(id); UpdateStartButton(); };
                check.Unchecked += (_, _) => { _recordSelection.Remove(id); UpdateStartButton(); };
                row.Children.Add(check);

                var status = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                Grid.SetColumn(status, 1);
                SetRowStatus(status, recording);
                row.Children.Add(status);
                _recordRowStatus[id] = status;

                if (recording != null)
                {
                    var stop = new Button
                    {
                        Content = "",
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        FontSize = 10,
                        Width = 26,
                        Height = 24,
                        Margin = new Thickness(6, 0, 0, 0),
                        Foreground = RecordRed,
                        ToolTip = "Stop recording",
                        Style = (Style)FindResource("IconButton")
                    };
                    stop.Click += (_, _) => _recorder.Stop(id);
                    Grid.SetColumn(stop, 2);
                    row.Children.Add(stop);
                }

                RecordCameraList.Children.Add(row);
            }

            UpdateStartButton();
        }

        private void SetRowStatus(TextBlock status, Recording? recording)
        {
            if (recording == null)
            {
                status.Text = "";
                return;
            }

            status.Foreground = recording.State == RecordingState.Recording ? RecordRed : (Brush)FindResource("WarnBrush");
            status.Text = recording.State switch
            {
                RecordingState.Recording => $"● {recording.Clock}",
                RecordingState.Starting => "starting…",
                _ => $"reconnecting… {recording.Clock}"
            };
            status.ToolTip = recording.FileCount > 1
                ? $"The stream dropped and came back, so this recording is in {recording.FileCount} files."
                : null;
        }

        private void RecordSelectOnScreen_Click(object sender, RoutedEventArgs e)
        {
            _recordSelection.Clear();
            foreach (var tile in GridHost.Children.OfType<CameraTile>())
                _recordSelection.Add(tile.Camera.Id);
            BuildRecordRows();
        }

        private void RecordSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var camera in CamerasInView()) _recordSelection.Add(camera.Id);
            BuildRecordRows();
        }

        private void RecordSelectNone_Click(object sender, RoutedEventArgs e)
        {
            _recordSelection.Clear();
            BuildRecordRows();
        }

        private void RecordStart_Click(object sender, RoutedEventArgs e)
        {
            if (LengthCustom.IsChecked == true && ParseCustomMinutes() == null)
            {
                ShowRecordMessage($"Enter a custom length between 1 and {RecordingSettings.MaxMinutes} minutes.", isError: true);
                CustomMinutesBox.Focus();
                return;
            }

            var targets = _cameras.Where(c => _recordSelection.Contains(c.Id) && !_recorder.IsRecording(c.Id)).ToList();
            if (targets.Count == 0) return;

            var errors = targets
                .Select(c => _recorder.Start(c, _recorder.Settings.Length))
                .Where(error => error != null)
                .Distinct()
                .ToList();

            if (errors.Count > 0)
                ShowRecordMessage(string.Join("\n", errors), isError: true);
            else
                ShowRecordMessage(
                    $"Recording {targets.Count} camera{(targets.Count == 1 ? "" : "s")} {LengthHint}.", isError: false);
        }

        private void RecordStopAll_Click(object sender, RoutedEventArgs e) => _recorder.StopAll();

        private void ShowRecordMessage(string text, bool isError)
        {
            RecordMessageText.Text = text;
            RecordMessageText.Foreground = isError ? (Brush)FindResource("ErrorBrush") : (Brush)FindResource("TextSecondary");
            RecordMessageText.Visibility = Visibility.Visible;
        }

        // ============================== Length ==============================

        private void LoadLengthChoice()
        {
            _suppressLengthChanged = true;
            var settings = _recorder.Settings;
            CustomMinutesBox.Text = settings.CustomMinutes.ToString();
            switch (settings.LengthMinutes)
            {
                case 0: LengthManual.IsChecked = true; break;
                case 2: Length2.IsChecked = true; break;
                case 5: Length5.IsChecked = true; break;
                default:
                    CustomMinutesBox.Text = settings.LengthMinutes.ToString();
                    LengthCustom.IsChecked = true;
                    break;
            }
            CustomLengthPanel.Visibility = LengthCustom.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            _suppressLengthChanged = false;
        }

        private int? ParseCustomMinutes() =>
            int.TryParse(CustomMinutesBox.Text.Trim(), out var m) && m is >= 1 and <= RecordingSettings.MaxMinutes ? m : null;

        private void RecordLength_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppressLengthChanged || _recorder == null) return;
            CustomLengthPanel.Visibility = LengthCustom.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (LengthCustom.IsChecked == true) CustomMinutesBox.Focus();
            CommitLength();
        }

        private void CustomMinutes_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressLengthChanged || _recorder == null || LengthCustom.IsChecked != true) return;
            CommitLength();
        }

        /// <summary>
        /// Saves the chosen length. It is also what a tile's record button uses, so the choice is
        /// remembered rather than asked for every time.
        /// </summary>
        private void CommitLength()
        {
            var settings = _recorder.Settings;
            if (LengthManual.IsChecked == true) settings.LengthMinutes = 0;
            else if (Length2.IsChecked == true) settings.LengthMinutes = 2;
            else if (Length5.IsChecked == true) settings.LengthMinutes = 5;
            else if (LengthCustom.IsChecked == true)
            {
                if (ParseCustomMinutes() is not { } custom) return; // half-typed; keep the last good value
                settings.LengthMinutes = custom;
                settings.CustomMinutes = custom;
            }

            settings.Save();
            RefreshTileRecording(); // tooltips say what the tile's record button will do
        }

        // ============================== Folder ==============================

        private void RecordChangeFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Choose where recordings are saved",
                InitialDirectory = Directory.Exists(_recorder.Settings.Folder) ? _recorder.Settings.Folder : null
            };
            if (dialog.ShowDialog(this) == true)
            {
                _recorder.Settings.Folder = dialog.FolderName;
                _recorder.Settings.Save();
                RecordFolderText.Text = dialog.FolderName;
            }
            // The dialog took focus, which closed the panel; bring it back where the user was.
            RecordPopup.IsOpen = true;
        }

        private void RecordOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var folder = _recorder.Settings.Folder;
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder }, UseShellExecute = false });
            }
            catch (Exception ex)
            {
                ShowRecordMessage($"Cannot open the folder: {ex.Message}", isError: true);
            }
        }

        // ============================== Closing ==============================

        /// <summary>
        /// An MP4 is unreadable until its index is written at the end, which happens when the
        /// recording is stopped. Closing mid-recording therefore asks first, then stops every
        /// recording and waits for the files to be finished before the window actually goes.
        /// </summary>
        private async void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_closeAfterRecordings) return;

            int count = _recorder.Active.Count;
            if (count > 0)
            {
                var answer = MessageBox.Show(this,
                    $"{count} camera{(count == 1 ? " is" : "s are")} still recording.\n\nStop recording, save the files and close?",
                    "Recording in progress", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _recorder.StopAll();
            var closed = _recorder.WhenFilesClosedAsync();
            if (closed.IsCompleted) return;

            e.Cancel = true;
            _closeAfterRecordings = true;
            IsEnabled = false;
            Title = "Saving recordings…";
            await Task.WhenAny(closed, Task.Delay(TimeSpan.FromSeconds(20)));
            Close();
        }
    }
}
