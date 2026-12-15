using System.Diagnostics;
using System.Text;

namespace Wirelens.Core.Media;

/// <summary>Finds and runs an ffmpeg executable the user has installed (wirelens doesn't bundle it).</summary>
public static class Ffmpeg
{
    /// <summary>Returns a usable ffmpeg path: the configured one if it exists, else one found on PATH or in common install folders.</summary>
    public static string? Locate(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var p = configuredPath.Trim().Trim('"');
            if (Directory.Exists(p))
            {
                p = Path.Combine(p, ExeName);
            }

            return File.Exists(p) ? p : null;
        }

        // Manual PATH search, since .NET has no built-in "which". Entries may be quoted on Windows.
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(dir.Trim('"'), ExeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException) { }
        }

        if (OperatingSystem.IsWindows())
        {
            // Typical locations of package managers' shims (winget, Scoop, Chocolatey) and manual installs,
            // for when ffmpeg is installed but not on this process's PATH (GUI apps may see a stale PATH).
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] common =
            [
                Path.Combine(local, "Microsoft", "WinGet", "Links", ExeName),
                Path.Combine(home, "scoop", "shims", ExeName),
                @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
                @"C:\ffmpeg\bin\ffmpeg.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", ExeName),
            ];
            foreach (var c in common)
            {
                if (File.Exists(c))
                {
                    return c;
                }
            }
        }
        return null;
    }

    private static string ExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    internal static async Task<(int ExitCode, string Errors)> RunAsync(string ffmpeg, IEnumerable<string> arguments, CancellationToken ct)
    {
        // Arguments go through ArgumentList (not a command-line string) so paths with spaces/quotes need no escaping.
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // -hide_banner: skip the version banner; -nostdin: never wait for keyboard input;
        // -loglevel error: only print real failures, which are shown to the user on a non-zero exit.
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start ffmpeg.");
        // Both output pipes must be drained continuously; if a pipe buffer fills up, ffmpeg blocks on write
        // and the process never exits (a classic redirected-process deadlock). Only the first ~8 KB of errors is kept.
        var errors = new StringBuilder();
        var stderr = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (errors.Length < 8000)
                {
                    errors.AppendLine(line);
                }
            }
        }, ct);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(stderr, stdout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // On cancellation, stop ffmpeg (and any children) rather than leaving it running in the background.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            throw;
        }
        return (process.ExitCode, errors.ToString().Trim());
    }
}
