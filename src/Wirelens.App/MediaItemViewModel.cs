using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Wirelens.Core.Media;

namespace Wirelens.App;

/// <summary>One row in the Media list. Update it on the UI thread.</summary>
public sealed class MediaItemViewModel : INotifyPropertyChanged
{
    private string? _thumbnailPath;

    public MediaItemViewModel(MediaItemInfo info) => Update(info);

    public event PropertyChangedEventHandler? PropertyChanged;

    public MediaItemInfo Info { get; private set; } = null!;

    public int Id => Info.Id;
    public string Title => Info.Title;
    public string Host => Info.Host;
    public string Summary => Info.Summary;
    public string Status => Info.Status;

    public double Percent => (Info.Coverage ?? 0) * 100;

    public Visibility ProgressVisibility =>
        Info.Coverage is not null && !Info.IsProtected && Info.UnsupportedReason is null && !Info.IsLive
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Brush StatusBrush => ThemeBrush(
        Info.IsProtected ? "SystemFillColorCriticalBrush"
        : Info.UnsupportedReason is not null ? "SystemFillColorCautionBrush"
        : Info.Coverage is >= 0.999 ? "SystemFillColorSuccessBrush"
        : "TextFillColorSecondaryBrush");

    /// <summary>Shown until a thumbnail exists: padlock for protected, note for audio, film for video.</summary>
    public string PlaceholderGlyph =>
        Info.IsProtected ? ""
        : Info.Tracks.Count > 0 && Info.Tracks.All(t => t.Kind == MediaTrackKind.Audio) ? ""
        : "";

    public ImageSource? Thumbnail { get; private set; }

    public void Update(MediaItemInfo info)
    {
        Info = info;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        if (info.ThumbnailPath is not null && info.ThumbnailPath != _thumbnailPath)
        {
            _thumbnailPath = info.ThumbnailPath;
            LoadThumbnail(info.ThumbnailPath);
        }
    }

    private async void LoadThumbnail(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(await File.ReadAllBytesAsync(path)))
            {
                await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            }

            Thumbnail = bitmap;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
        catch (Exception)
        {
            // Thumbnail is optional.
        }
    }

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];
}

/// <summary>An entry in a track picker. ToString is what the ComboBox shows.</summary>
public sealed record TrackChoice(string? Key, string Label)
{
    public override string ToString() => Label;
}
