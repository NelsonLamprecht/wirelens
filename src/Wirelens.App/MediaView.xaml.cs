using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wirelens.Core;
using Wirelens.Core.Media;
using MediaSource = Windows.Media.Core.MediaSource; // (the namespace also has a MediaTrackKind)

namespace Wirelens.App;

/// <summary>The Media tab: videos seen through the proxy, with preview and save.</summary>
public sealed partial class MediaView : UserControl
{
    private readonly ObservableCollection<MediaItemViewModel> _items = new();
    private readonly Dictionary<int, MediaItemViewModel> _byId = new();
    private readonly Button _showInFolderButton = new() { Content = "Show in folder" };
    private MediaLibrary? _library;
    private AppSettings? _settings;
    private DispatcherQueueTimer? _timer;
    private MediaItemViewModel? _selected;
    // Set by (frequent) item updates and consumed by the 500 ms timer, so the detail panel is rebuilt
    // at a bounded rate instead of once per captured segment.
    private bool _detailsDirty;
    private bool _decryptionOn;
    private bool _busy;
    private string? _lastSavedFile;

    public MediaView()
    {
        InitializeComponent();
        MediaList.ItemsSource = _items;
        _showInFolderButton.Click += ShowInFolder_Click;
        ResultBar.ActionButton = _showInFolderButton;
    }

    /// <summary>Raised with the number of captured videos when it changes.</summary>
    public event Action<int>? CountChanged;

    public void Initialize(MediaLibrary library, AppSettings settings)
    {
        _library = library;
        _settings = settings;

        // MediaLibrary raises its events on proxy worker threads, but XAML objects may only be touched on the UI thread,
        // so each handler is marshaled through the control's DispatcherQueue (TryEnqueue returns false if shutting down).
        library.ItemChanged += info => DispatcherQueue.TryEnqueue(() => OnItemChanged(info));
        library.Cleared += () => DispatcherQueue.TryEnqueue(OnCleared);
        library.Warning += message => DispatcherQueue.TryEnqueue(() =>
            ShowBanner(InfoBarSeverity.Warning, "Video capture", message));

        CaptureMediaToggle.IsChecked = library.Enabled;
        FfmpegBox.Text = settings.FfmpegPath ?? "";
        SaveFolderBox.Text = settings.SaveFolder;
        UpdateFfmpegStatus();

        // DispatcherQueueTimer ticks on the UI thread, so the handler can use controls directly.
        // Segments arrive many times a second; refresh the detail panel and cache size at most twice a second.
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) =>
        {
            CacheText.Text = $"Cache: {BodyFormatter.FormatSize(library.CacheBytes)} of {BodyFormatter.FormatSize(library.MaxCacheBytes)}";
            if (_detailsDirty)
            {
                ShowDetails();
            }
        };
        _timer.Start();

        ShowDetails();
        UpdateEmptyState();
    }

    /// <summary>Video is almost always HTTPS, so the empty state explains when decryption is off.</summary>
    public void SetDecryptionState(bool on)
    {
        _decryptionOn = on;
        UpdateEmptyState();
    }

    public void Shutdown()
    {
        _timer?.Stop();
        StopPlayer();
    }

    // ------------------------------------------------------------------ list

    private void OnItemChanged(MediaItemInfo info)
    {
        if (_byId.TryGetValue(info.Id, out var vm))
        {
            vm.Update(info);
            if (vm == _selected)
            {
                _detailsDirty = true;
            }

            return;
        }

        vm = new MediaItemViewModel(info);
        _byId[info.Id] = vm;
        // (ObservableCollection changes must also happen on the UI thread.)
        _items.Insert(0, vm); // newest first
        UpdateEmptyState();
        CountChanged?.Invoke(_items.Count);
    }

    private void OnCleared()
    {
        StopPlayer();
        _items.Clear();
        _byId.Clear();
        _selected = null;
        ResultBar.IsOpen = false;
        ShowDetails();
        UpdateEmptyState();
        CountChanged?.Invoke(0);
    }

    private void MediaList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectedItem is null when the selection is cleared (e.g. the list was emptied).
        _selected = MediaList.SelectedItem as MediaItemViewModel;
        StopPlayer();
        ResultBar.IsOpen = false;
        ShowDetails();
    }

    private void UpdateEmptyState()
    {
        EmptyMediaText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMediaText.Text = _decryptionOn
            ? "No video yet. Play a video in your browser and it will appear here as it streams."
            : "No video yet. Turn on \"Decrypt HTTPS\" first: almost all video is delivered over HTTPS, " +
              "so wirelens can't see it otherwise.";
    }

    // ------------------------------------------------------------------ details

    private void ShowDetails()
    {
        _detailsDirty = false;
        var info = _selected?.Info;

        if (info is null)
        {
            DetailTitle.Text = "Select a video";
            DetailSource.Text = "";
            DetailPage.Text = "";
            DetailBar.IsOpen = false;
            SetTracks(VideoTrackBox, []);
            SetTracks(AudioTrackBox, []);
            AudioTrackBox.Visibility = Visibility.Visible;
            PreviewButton.IsEnabled = SaveButton.IsEnabled = false;
            if (Player.Source is null)
            {
                PlayerHint.Text = "Pick a video on the left to preview or save it.";
            }

            return;
        }

        DetailTitle.Text = info.Title;
        DetailSource.Text = info.SourceUrl;
        DetailPage.Text = info.PageUrl is null ? "" : "Page: " + info.PageUrl;

        if (info.IsProtected)
        {
            SetDetailBar(InfoBarSeverity.Error, "Protected video", info.ProtectionNote ?? "This video is protected and can't be saved.");
        }
        else if (info.UnsupportedReason is not null)
        {
            SetDetailBar(InfoBarSeverity.Warning, "Not supported", info.UnsupportedReason);
        }
        else if (!info.CanExport)
        {
            SetDetailBar(InfoBarSeverity.Informational, "Waiting for video data", "Play the video and its pieces will be captured as they stream.");
        }
        else if (!info.IsLive && info.Coverage is < 0.999)
        {
            SetDetailBar(InfoBarSeverity.Informational, info.Status,
                "Only the parts that were played or buffered are captured. Play the rest of the video to fill the gaps, or save what's there.");
        }
        else
        {
            DetailBar.IsOpen = false;
        }

        SetTracks(VideoTrackBox, info.Tracks.Where(t => t.Kind != MediaTrackKind.Audio).ToList());
        var audio = info.Tracks.Where(t => t.Kind == MediaTrackKind.Audio).ToList();
        SetTracks(AudioTrackBox, audio);
        AudioTrackBox.Visibility = audio.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        PreviewButton.IsEnabled = SaveButton.IsEnabled = info.CanExport && !_busy;
        if (Player.Source is null)
        {
            PlayerHint.Text = info.CanExport ? "Click Preview to watch what was captured." : "";
        }
    }

    private void SetDetailBar(InfoBarSeverity severity, string title, string message)
    {
        DetailBar.Severity = severity;
        DetailBar.Title = title;
        DetailBar.Message = message;
        DetailBar.IsOpen = true;
    }

    /// <summary>Fills a track picker with "automatic" plus each track, keeping the user's choice.</summary>
    private static void SetTracks(ComboBox box, List<MediaTrackInfo> tracks)
    {
        var choices = new List<TrackChoice> { new(null, "Best captured (automatic)") };
        choices.AddRange(tracks.Select(t => new TrackChoice(t.Key, $"{t.Label} — {Coverage(t)}")));

        if (box.ItemsSource is List<TrackChoice> current && current.SequenceEqual(choices))
        {
            // Resetting ItemsSource would close the drop-down and lose the selection.
            return; // unchanged; don't disturb an open drop-down
        }

        // Remember the user's choice by track key, since the ComboBox items are rebuilt as new tracks appear.
        var selectedKey = (box.SelectedItem as TrackChoice)?.Key;
        box.ItemsSource = choices;
        box.SelectedItem = choices.FirstOrDefault(c => c.Key == selectedKey) ?? choices[0];
        box.IsEnabled = tracks.Count > 0;
    }

    private static string Coverage(MediaTrackInfo t) =>
        t.CapturedSegments == 0 ? "not played"
        : t.Coverage is { } c ? $"{Math.Floor(c * 100)}% captured"
        : $"{BodyFormatter.FormatSize(t.CapturedBytes)} captured";

    // A null key means "automatic": a hidden audio box must not contribute a stale selection.
    private static string? SelectedKey(ComboBox box) =>
        box.Visibility == Visibility.Visible ? (box.SelectedItem as TrackChoice)?.Key : null;

    // ------------------------------------------------------------------ preview & save

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _settings is null || _selected is null)
        {
            return;
        }

        // Remember which item was requested: the user may select another while the (slow) build runs.
        int id = _selected.Id;
        StopPlayer();
        SetBusy(true, "Building a preview…");
        try
        {
            var result = await _library.CreatePreviewAsync(id, _settings.FfmpegPath, SelectedKey(VideoTrackBox), SelectedKey(AudioTrackBox));
            if (_selected?.Id != id)
            {
                return;
            }

            if (result.Success && result.OutputPath is not null)
            {
                // MediaPlayerElement.Source takes a Windows.Media.Core.MediaSource (not a plain Uri); setting it loads the
                // temporary preview file and, with AutoPlay, starts playback.
                Player.Source = MediaSource.CreateFromUri(new Uri(result.OutputPath));
                PlayerHint.Text = "";
                if (result.Message != "Saved.")
                {
                    ShowResult(InfoBarSeverity.Informational, "Preview", result.Message, null);
                }
                else
                {
                    ResultBar.IsOpen = false;
                }
            }
            else
            {
                ShowResult(InfoBarSeverity.Error, "Couldn't build a preview", result.Message, null);
            }
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _settings is null || _selected is null)
        {
            return;
        }

        int id = _selected.Id;
        SetBusy(true, "Saving…");
        try
        {
            var result = await _library.ExportAsync(id, new MediaExportRequest(
                _settings.SaveFolder, _settings.FfmpegPath, SelectedKey(VideoTrackBox), SelectedKey(AudioTrackBox)));
            if (result.Success)
            {
                var names = string.Join(" and ", result.Files.Select(Path.GetFileName));
                bool clean = result.Message == "Saved.";
                ShowResult(clean ? InfoBarSeverity.Success : InfoBarSeverity.Warning, "Saved",
                    clean ? names : $"{names}. {result.Message}", result.OutputPath);
            }
            else
            {
                ShowResult(InfoBarSeverity.Error, "Couldn't save", result.Message, null);
            }
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        Busy.IsActive = busy;
        if (text is not null)
        {
            PlayerHint.Text = text;
        }

        ShowDetails();
    }

    private void ShowResult(InfoBarSeverity severity, string title, string message, string? savedFile)
    {
        _lastSavedFile = savedFile;
        _showInFolderButton.Visibility = savedFile is null ? Visibility.Collapsed : Visibility.Visible;
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSavedFile is not null && File.Exists(_lastSavedFile))
        {
            // "explorer.exe /select,<file>" opens the folder with the file highlighted; UseShellExecute is required to launch it this way.
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedFile}\"") { UseShellExecute = true });
        }
    }

    private void StopPlayer()
    {
        // Pause and clear the source so the player releases its handle on the preview file (otherwise it stays locked
        // and can't be deleted when the cache is cleared). MediaPlayer is null until a source has been set.
        Player.MediaPlayer?.Pause();
        Player.Source = null;
        PlayerHint.Text = "";
    }

    // ------------------------------------------------------------------ toolbar & settings

    private void CaptureMediaToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _settings is null)
        {
            return;
        }

        _library.Enabled = CaptureMediaToggle.IsChecked == true;
        _settings.CaptureMedia = _library.Enabled;
        _settings.Save();
    }

    private void ClearMedia_Click(object sender, RoutedEventArgs e)
    {
        StopPlayer();
        _library?.Clear();
    }

    private void OpenSaveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_settings is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_settings.SaveFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.SaveFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ShowBanner(InfoBarSeverity.Error, "Couldn't open the folder", ex.Message);
        }
    }

    private void ApplySettings_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _settings is null)
        {
            return;
        }

        var ffmpeg = FfmpegBox.Text.Trim().Trim('"');
        _settings.FfmpegPath = ffmpeg.Length == 0 ? null : ffmpeg;
        var folder = SaveFolderBox.Text.Trim().Trim('"');
        _settings.SaveFolder = folder.Length == 0 ? AppSettings.DefaultSaveFolder : folder;
        SaveFolderBox.Text = _settings.SaveFolder;
        _settings.Save();
        _library.FfmpegPath = Ffmpeg.Locate(_settings.FfmpegPath);
        UpdateFfmpegStatus();
        SettingsFlyout.Hide();
    }

    private void UpdateFfmpegStatus()
    {
        if (_settings is null)
        {
            return;
        }

        var found = Ffmpeg.Locate(_settings.FfmpegPath);
        FfmpegStatus.Text = found is not null
            ? $"Using {found}"
            : _settings.FfmpegPath is not null
                ? "There's no ffmpeg at that path."
                : "ffmpeg wasn't found. Install it with \"winget install Gyan.FFmpeg\" and restart wirelens. " +
                  "Without it, videos with separate audio are saved as two files, HLS is saved as .ts, and there are no thumbnails.";
    }

    private void ShowBanner(InfoBarSeverity severity, string title, string message)
    {
        MediaBanner.Severity = severity;
        MediaBanner.Title = title;
        MediaBanner.Message = message;
        MediaBanner.IsOpen = true;
    }
}
