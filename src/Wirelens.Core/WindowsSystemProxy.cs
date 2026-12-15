using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Wirelens.Core;

/// <summary>
/// Points the Windows per-user proxy (the one in Settings › Network › Proxy, used by Edge, Chrome,
/// most desktop apps and .NET's HttpClient) at wirelens, and restores the previous settings.
/// The original settings are saved to a backup file first, so they can be restored after a crash.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsSystemProxy
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // ProxyEnable is a REG_DWORD (1 = on). ProxyServer is "host:port" (or a per-protocol list),
    // ProxyOverride is the semicolon-separated bypass list, and AutoConfigURL is the PAC script address.
    public sealed record ProxySettings(int ProxyEnable, string? ProxyServer, string? ProxyOverride, string? AutoConfigUrl);

    public static ProxySettings Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return new ProxySettings(
            key?.GetValue("ProxyEnable") as int? ?? 0,
            key?.GetValue("ProxyServer") as string,
            key?.GetValue("ProxyOverride") as string,
            key?.GetValue("AutoConfigURL") as string);
    }

    /// <summary>True if the system proxy currently points at the given address.</summary>
    public static bool IsPointingAt(string proxyAddress)
    {
        var s = Read();
        return s.ProxyEnable == 1 && string.Equals(s.ProxyServer, proxyAddress, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Saves the current settings to <paramref name="backupFile"/> (if not already saved) and enables the proxy.</summary>
    public static void Enable(string proxyAddress, string backupFile)
    {
        var current = Read();
        if (!File.Exists(backupFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
            File.WriteAllText(backupFile, JsonSerializer.Serialize(current, ProxyJsonContext.Default.ProxySettings));
        }

        // A PAC script takes precedence over the manual proxy, so it is removed while capturing
        // and put back on restore.
        // (The backup written above still holds the original value.)
        Write(current with { ProxyEnable = 1, ProxyServer = proxyAddress, AutoConfigUrl = null });
    }

    /// <summary>Restores the settings saved by <see cref="Enable"/>. Returns false if there was nothing to restore.</summary>
    public static bool Restore(string backupFile)
    {
        if (!File.Exists(backupFile))
        {
            return false;
        }

        ProxySettings? saved = null;
        try
        {
            saved = JsonSerializer.Deserialize(File.ReadAllText(backupFile), ProxyJsonContext.Default.ProxySettings);
        }
        catch (JsonException)
        {
        }

        // If the backup is unreadable, at least switch the proxy off.
        // (Otherwise traffic would keep going to a proxy that is no longer running and connectivity would appear lost.)
        Write(saved ?? Read() with { ProxyEnable = 0 });
        File.Delete(backupFile);
        return true;
    }

    private static void Write(ProxySettings s)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true))
        {
            key.SetValue("ProxyEnable", s.ProxyEnable, RegistryValueKind.DWord);
            SetOrDelete(key, "ProxyServer", s.ProxyServer);
            SetOrDelete(key, "ProxyOverride", s.ProxyOverride);
            SetOrDelete(key, "AutoConfigURL", s.AutoConfigUrl);
        }
        NotifySettingsChanged();
    }

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (value is null)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            key.SetValue(name, value, RegistryValueKind.String);
        }
    }

    // WinINet option codes. Editing the registry alone doesn't notify running apps: SETTINGS_CHANGED (39)
    // tells WinINet clients to re-read the proxy settings, and REFRESH (37) makes them reload the cached
    // settings now. Sending SETTINGS_CHANGED followed by REFRESH is the sequence Microsoft documents
    // for applying proxy changes to running applications.
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private static void NotifySettingsChanged()
    {
        // A null handle applies the option process-wide/globally rather than to one internet session.
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }
}

// Source-generated JSON context: avoids runtime reflection (trimming/AOT friendly) for the backup file.
[JsonSerializable(typeof(WindowsSystemProxy.ProxySettings))]
internal sealed partial class ProxyJsonContext : JsonSerializerContext;
