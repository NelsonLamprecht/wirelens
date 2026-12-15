// wirelens command-line version: logs every request to the console.
//
//   wirelens [--port 8877] [--decrypt] [--system-proxy] [--bodies]
//
//   --decrypt       decrypt HTTPS (clients must trust the wirelens root certificate)
//   --system-proxy  point the Windows system proxy here while running (Windows only)
//   --bodies        print a preview of each response body
//   --media DIR     capture video/audio streams; on exit (Ctrl+C) save every captured video to DIR
//   --ffmpeg PATH   ffmpeg to use for combining tracks and thumbnails (default: found on PATH)

using System.Globalization;
using Wirelens.Core;
using Wirelens.Core.Media;

int port = 8877;
bool decrypt = false, systemProxy = false, bodies = false;
string? mediaDir = null, ffmpegPath = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length:
            port = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--decrypt":
            decrypt = true;
            break;
        case "--system-proxy":
            systemProxy = true;
            break;
        case "--bodies":
            bodies = true;
            break;
        case "--media" when i + 1 < args.Length:
            mediaDir = Path.GetFullPath(args[++i]);
            break;
        case "--ffmpeg" when i + 1 < args.Length:
            ffmpegPath = args[++i];
            break;
        default:
            Console.Error.WriteLine("usage: wirelens [--port N] [--decrypt] [--system-proxy] [--bodies] [--media DIR] [--ffmpeg PATH]");
            return 2;
    }
}

var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wirelens");
var backupFile = Path.Combine(dataDir, "system-proxy-backup.json");
using var ca = CertificateAuthority.LoadOrCreate(dataDir);
using var proxy = new ProxyServer(new ProxyOptions { Port = port }) { CertificateAuthority = ca, DecryptHttps = decrypt };

// Proxy and media events fire on arbitrary worker threads; serialize console output (and colour changes,
// which are process-wide state) so lines from concurrent requests don't interleave.
var consoleLock = new object();

MediaLibrary? media = null;
if (mediaDir is not null)
{
    media = new MediaLibrary(Path.Combine(dataDir, "media-cache-cli")) { FfmpegPath = Ffmpeg.Locate(ffmpegPath) };
    proxy.ResponseTap = media;
    // Media items fire ItemChanged for every captured segment; only print when the visible status line changes.
    var lastStatus = new Dictionary<int, string>();
    media.ItemChanged += item =>
    {
        lock (consoleLock)
        {
            var line = $"{item.Status} | {item.Summary}{(item.ThumbnailPath is not null ? " | thumbnail" : "")}";
            if (lastStatus.TryGetValue(item.Id, out var prev) && prev == line)
            {
                return;
            }

            lastStatus[item.Id] = line;
            Console.ForegroundColor = item.IsProtected ? ConsoleColor.Magenta : ConsoleColor.Cyan;
            Console.WriteLine($"[media {item.Id}] {item.Title} — {line}");
            Console.ResetColor();
        }
    };
    media.Warning += w =>
    {
        lock (consoleLock)
        {
            Console.WriteLine("[media] " + w);
        }
    };
}
proxy.SessionUpdated += s =>
{
    // SessionUpdated also fires when response headers arrive; print only once the exchange has finished.
    if (s.State == SessionState.Active)
    {
        return;
    }

    lock (consoleLock)
    {
        // A failed session with no status code never got a response from the server (DNS error, refused connection, ...).
        var status = s.State == SessionState.Failed && !s.HasResponse ? "ERR" : s.StatusCode.ToString(CultureInfo.InvariantCulture);
        var size = s.Kind is SessionKind.Tunnel or SessionKind.WebSocket
            ? $"↑{BodyFormatter.FormatSize(s.BytesUp)} ↓{BodyFormatter.FormatSize(s.BytesDown)}"
            : BodyFormatter.FormatSize(s.ResponseBodyLength);
        Console.ForegroundColor = s.State == SessionState.Failed ? ConsoleColor.Red
            : s.StatusCode >= 400 ? ConsoleColor.Yellow
            : s.Kind == SessionKind.Tunnel ? ConsoleColor.DarkGray : ConsoleColor.Gray;
        Console.WriteLine($"#{s.Id,-5} {status,-4} {s.Kind,-9} {s.Method,-7} {s.Url}  {size}  {s.Duration?.TotalMilliseconds:0}ms {s.ClientProcess}");
        Console.ResetColor();
        if (s.Error is not null)
        {
            Console.WriteLine($"       {s.Error}");
        }

        if (s.RequestBodyLength > 0)
        {
            Console.WriteLine($"       request body: {BodyFormatter.FormatSize(s.RequestBodyLength)}{(s.RequestBodyTruncated ? " (truncated)" : "")}");
        }

        if (bodies && s.ResponseBody.Length > 0)
        {
            var decoded = BodyFormatter.Decode(s.ResponseBody, s.ResponseHeaders);
            var preview = BodyFormatter.IsTextual(s.ResponseContentType, decoded.Bytes)
                ? BodyFormatter.ToText(decoded.Bytes, s.ResponseContentType, 400)
                : BodyFormatter.HexDump(decoded.Bytes, 64);
            if (decoded.AppliedEncoding is not null)
            {
                Console.WriteLine($"       (decoded from {decoded.AppliedEncoding})");
            }

            foreach (var line in preview.Split('\n').Take(12))
            {
                Console.WriteLine("       | " + line);
            }
        }
    }
};

proxy.InternalError += ex =>
{
    lock (consoleLock)
    {
        Console.Error.WriteLine($"[internal error] {ex}");
    }
};
proxy.Start();
Console.WriteLine($"wirelens listening on {proxy.Address}{(decrypt ? " (HTTPS decryption on)" : "")}");
Console.WriteLine($"Root certificate: {ca.PublicCertificatePath}");

if (systemProxy)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("--system-proxy is only supported on Windows.");
    }
    else
    {
        WindowsSystemProxy.Enable(proxy.Address, backupFile);
        // Safety net: restores the user's proxy settings even if the process exits without reaching the normal
        // restore path below (the original settings are also kept in the backup file for crash recovery).
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsSystemProxy.Restore(backupFile);
            }
        };
        Console.WriteLine("System proxy enabled; it will be restored on exit.");
    }
}

var exit = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    // Cancel = true keeps the process alive so the code after "await exit.Task" can clean up (restore the
    // system proxy, export media) instead of being killed immediately by Ctrl+C.
    e.Cancel = true;
    exit.TrySetResult();
};
await exit.Task;

if (systemProxy && OperatingSystem.IsWindows())
{
    WindowsSystemProxy.Restore(backupFile);
}

if (media is not null)
{
    // Stop capturing new responses before exporting, so the item list doesn't change during the export.
    proxy.ResponseTap = null;
    var items = media.GetItems();
    Console.WriteLine($"Saving {items.Count} captured media item(s) to {mediaDir}…");
    foreach (var item in items)
    {
        Console.WriteLine($"  #{item.Id} {item.Title} [{item.Status}]");
        foreach (var t in item.Tracks)
        {
            Console.WriteLine($"     {(t.IsAutoSelected ? "*" : " ")} {t.Kind,-6} {t.Label,-34} {t.CapturedSegments}/{t.TotalSegments?.ToString(CultureInfo.InvariantCulture) ?? "?"} {(t.Coverage is { } c ? $"{c:P0}" : "")}");
        }

        if (!item.CanExport)
        {
            Console.WriteLine($"     skipped: {item.ProtectionNote ?? item.UnsupportedReason ?? "nothing captured"}");
            continue;
        }
        var result = await media.ExportAsync(item.Id, new MediaExportRequest(mediaDir!, ffmpegPath));
        Console.WriteLine(result.Success ? $"     saved: {string.Join(", ", result.Files.Select(Path.GetFileName))}" : "     failed");
        Console.WriteLine($"     {result.Message}");
    }
    media.Dispose();
}
Console.WriteLine("Stopped.");
return 0;
