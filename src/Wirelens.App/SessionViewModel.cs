using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Wirelens.Core;

namespace Wirelens.App;

/// <summary>One row in the session list. Call <see cref="Refresh"/> (on the UI thread) after the session changes.</summary>
public sealed class SessionViewModel(Session session) : INotifyPropertyChanged
{
    public Session Session { get; } = session;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Re-reads every property (an empty property name tells bindings that everything changed).</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public string IdText => Session.Id.ToString(CultureInfo.InvariantCulture);

    // Matches on property patterns of the Session; "Error" means no response was ever received.
    public string ResultText => Session switch
    {
        { State: SessionState.Failed, HasResponse: false } => "Error",
        { HasResponse: false } => "…",
        _ => Session.StatusCode.ToString(CultureInfo.InvariantCulture),
    };

    public Brush ResultBrush => ThemeBrush(
        Session.State == SessionState.Failed || Session.StatusCode >= 500 ? "SystemFillColorCriticalBrush"
        : Session.StatusCode >= 400 ? "SystemFillColorCautionBrush"
        : Session.Kind == SessionKind.Tunnel || !Session.HasResponse || Session.StatusCode >= 300 ? "TextFillColorSecondaryBrush"
        : "TextFillColorPrimaryBrush");

    /// <summary>Segoe Fluent Icons glyph: open padlock = decrypted HTTPS, closed padlock = opaque tunnel.</summary>
    public string KindGlyph => Session.Kind switch
    {
        SessionKind.Https => "",
        SessionKind.Tunnel => "",
        SessionKind.WebSocket => "",
        _ => "",
    };

    public string KindDescription => Session.Kind switch
    {
        SessionKind.Https => "HTTPS (decrypted)",
        SessionKind.Tunnel => "HTTPS tunnel (not decrypted)",
        SessionKind.WebSocket => "WebSocket",
        _ => "HTTP",
    };

    public string Method => Session.Method;
    public string Host => Session.Host;
    public string Url => Session.Url;

    public string Path => Session.Kind == SessionKind.Tunnel
        ? (Session.State == SessionState.Failed ? "Tunnel failed" : "Encrypted tunnel")
        : Session.PathAndQuery;

    public string TypeText => Session.Kind switch
    {
        SessionKind.Tunnel => "tunnel",
        SessionKind.WebSocket => "websocket",
        _ => ShortType(BodyFormatter.MediaType(Session.ResponseContentType)),
    };

    public string SizeText
    {
        get
        {
            if (Session.Kind is SessionKind.Tunnel or SessionKind.WebSocket)
            {
                long total = Session.BytesUp + Session.BytesDown;
                return total == 0 ? "" : BodyFormatter.FormatSize(total);
            }
            return Session.HasResponse && Session.State != SessionState.Active
                ? BodyFormatter.FormatSize(Session.ResponseBodyLength)
                : "";
        }
    }

    public string TimeText => Session.Duration switch
    {
        null => "",
        { TotalMilliseconds: < 1000 } d => $"{d.TotalMilliseconds:0} ms",
        // Pattern cases are ordered from shortest to longest, so each only sees durations the previous ones didn't match.
        { TotalSeconds: < 60 } d => $"{d.TotalSeconds:0.0} s",
        var d => $"{(int)d.Value.TotalMinutes}m {d.Value.Seconds}s",
    };

    public string ProcessText => Session.ClientProcess ?? "";

    public bool Matches(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        return Contains(Session.Url) || Contains(Session.Method) || Contains(ResultText) ||
               Contains(ProcessText) || Contains(TypeText);

        bool Contains(string value) => value.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static string ShortType(string? mediaType)
    {
        if (mediaType is null)
        {
            return "";
        }

        int slash = mediaType.IndexOf('/');
        var sub = slash >= 0 ? mediaType[(slash + 1)..] : mediaType;
        if (sub.StartsWith("x-", StringComparison.Ordinal))
        {
            sub = sub[2..];
        }

        // Friendly names for the Type column; "+json" is a structured-syntax suffix (e.g. application/problem+json).
        return sub switch
        {
            "javascript" or "ecmascript" => "js",
            "plain" => "text",
            "svg+xml" => "svg",
            "x-icon" or "vnd.microsoft.icon" => "ico",
            "octet-stream" => "binary",
            "www-form-urlencoded" => "form",
            _ when sub.EndsWith("+json", StringComparison.Ordinal) => "json",
            _ => sub,
        };
    }

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];
}
