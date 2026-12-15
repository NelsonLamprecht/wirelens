using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Wirelens.Core;

namespace Wirelens.App;

/// <summary>Shows one side of an exchange (request or response): headers, decoded body, and raw text.</summary>
public sealed partial class MessageView : UserControl
{
    // Incremented on every Show call. Because Show awaits background work, a result may arrive after the user
    // already selected another session; comparing against this counter discards such stale results.
    private int _version;
    private bool _hasMessage;

    public MessageView()
    {
        InitializeComponent();
        UpdateTabs();
    }

    public string Title
    {
        get => TitleText.Text;
        set => TitleText.Text = value;
    }

    // async void: called from UI event handlers and not awaited by callers; exceptions are caught inside.
    public async void Show(MessageContent content)
    {
        int version = ++_version;
        try
        {
            SummaryText.Text = content.Summary;
            NoteBar.IsOpen = content.Note is not null;
            if (content.Note is not null)
            {
                NoteBar.Severity = content.NoteSeverity;
                NoteBar.Message = content.Note;
            }

            _hasMessage = content.HasMessage;
            EmptyText.Text = content.EmptyText;
            HeadersList.ItemsSource = content.Headers.Select(h => new HeaderItem(h.Key, h.Value)).ToList();
            UpdateTabs();

            if (!content.HasMessage)
            {
                BodyInfo.Text = "";
                BodyText.Text = "";
                RawText.Text = "";
                BodyImage.Source = null;
                // Hide an image left over from the previously selected session.
                ImagePanel.Visibility = Visibility.Collapsed;
                BodyText.Visibility = Visibility.Visible;
                return;
            }

            // Decompressing and formatting can take a moment for big bodies; keep the UI responsive.
            // Render is pure (touches no XAML objects), so it can run on a thread-pool thread; the code after the await
            // resumes on the UI thread (the captured SynchronizationContext), where controls may be updated.
            var rendered = await Task.Run(() => Render(content));
            if (version != _version)
            {
                return; // a newer session was selected meanwhile
            }

            BodyInfo.Text = rendered.Info;
            RawText.Text = rendered.Raw;

            if (rendered.ImageBytes is { } imageBytes && await TryShowImageAsync(imageBytes, version))
            {
                return;
            }

            if (version != _version)
            {
                return;
            }

            BodyImage.Source = null;
            ImagePanel.Visibility = Visibility.Collapsed;
            BodyText.Visibility = Visibility.Visible;
            BodyText.Text = rendered.Text;
        }
        catch (Exception ex)
        {
            if (version != _version)
            {
                return;
            }

            BodyText.Visibility = Visibility.Visible;
            ImagePanel.Visibility = Visibility.Collapsed;
            BodyText.Text = $"Couldn't display this body: {ex.Message}";
        }
    }

    private async Task<bool> TryShowImageAsync(byte[] bytes, int version)
    {
        try
        {
            // BitmapImage must be created and filled on the UI thread; SetSourceAsync throws if Windows can't decode the data.
            var bitmap = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            if (version != _version)
            {
                return true;
            }

            BodyImage.Source = bitmap;
            ImagePanel.Visibility = Visibility.Visible;
            BodyText.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception)
        {
            return false; // not decodable by Windows; fall back to the hex view
        }
    }

    private sealed record Rendered(string Info, string Text, string Raw, byte[]? ImageBytes);

    private static Rendered Render(MessageContent c)
    {
        if (c.BodyLength == 0)
        {
            return new Rendered("No body", "", c.HeadText, null);
        }

        var decoded = BodyFormatter.Decode(c.Body, c.Headers);
        var info = new List<string>();
        var media = BodyFormatter.MediaType(c.ContentType);
        if (media is not null)
        {
            info.Add(media);
        }

        info.Add(BodyFormatter.FormatSize(c.BodyLength));
        if (decoded.AppliedEncoding is not null)
        {
            info.Add($"{decoded.AppliedEncoding} → {BodyFormatter.FormatSize(decoded.Bytes.Length)}");
        }

        if (decoded.Error is not null)
        {
            info.Add($"couldn't decompress: {decoded.Error}");
        }

        if (c.Truncated)
        {
            info.Add($"only the first {BodyFormatter.FormatSize(c.Body.Length)} was captured");
        }

        bool decodedOk = decoded.Error is null;
        bool isImage = decodedOk && BodyFormatter.IsImage(c.ContentType);
        bool isText = decodedOk && !isImage && BodyFormatter.IsTextual(c.ContentType, decoded.Bytes);

        string text = isText
            ? BodyFormatter.ToText(decoded.Bytes, c.ContentType)
            : BodyFormatter.HexDump(decoded.Bytes);
        string rawBody = isText
            ? BodyFormatter.ToText(decoded.Bytes, c.ContentType, prettyJson: false)
            : $"[{BodyFormatter.FormatSize(c.BodyLength)} of binary data — see the Body tab]";

        return new Rendered(string.Join("   ·   ", info), text, c.HeadText + "\r\n" + rawBody, isImage ? decoded.Bytes : null);
    }

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => UpdateTabs();

    private void UpdateTabs()
    {
        // SelectionChanged can fire from InitializeComponent while the page is still being built, before all
        // named elements are assigned, so guard against nulls (the compiler thinks they're never null).
        if (HeadersList is null || BodyPanel is null || RawText is null || EmptyText is null)
        {
            return; // still loading
        }

        // Nothing is selected until the user clicks a tab, so default to Headers.
        var selected = Tabs.SelectedItem ?? HeadersTab;
        HeadersList.Visibility = Vis(_hasMessage && selected == HeadersTab);
        BodyPanel.Visibility = Vis(_hasMessage && selected == BodyTab);
        RawText.Visibility = Vis(_hasMessage && selected == RawTab);
        EmptyText.Visibility = Vis(!_hasMessage);

        static Visibility Vis(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
