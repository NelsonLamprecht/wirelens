using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Wirelens.Core;
using Wirelens.Core.Media;

namespace Wirelens.App;

public sealed partial class MainWindow : Window, IDisposable
{
    public const string WindowTitle = "wirelens";
    // Upper bound on retained sessions (each can hold captured bodies in memory); when exceeded, the oldest
    // tenth is dropped (see TrimOldest).
    private const int MaxSessions = 20_000;

    private readonly string _dataDir;
    private readonly string _proxyBackupFile;
    private readonly CertificateAuthority _ca;
    private readonly ProxyServer _proxy;
    private readonly AppSettings _settings;
    private readonly MediaLibrary _media;
    // The UI thread's dispatcher queue. Proxy events come from worker threads; touching XAML objects from them
    // throws, so every handler hops onto this queue first.
    private readonly DispatcherQueue _ui;
    private readonly DispatcherQueueTimer _tunnelTimer;
    // Restore can be triggered from several places at once (window close, process exit, unhandled exception on
    // another thread); the lock serializes them so the backup file is read/deleted only once.
    private readonly object _restoreLock = new();

    private readonly List<SessionViewModel> _all = new();
    private readonly Dictionary<int, SessionViewModel> _byId = new();
    private readonly HashSet<SessionViewModel> _openTunnels = new();
    private readonly ObservableCollection<SessionViewModel> _visible = new();
    private SessionViewModel? _selected;
    private string _filter = "";

    public MainWindow()
    {
        InitializeComponent();

        Title = WindowTitle;
        // Draw the app's own title bar (AppTitleBar) over the caption area; the element given to SetTitleBar acts as
        // the drag region. Mica is the translucent, wallpaper-tinted Windows 11 window material.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new SizeInt32(1480, 900));

        _ui = DispatcherQueue;
        RequestView.Title = "Request";
        ResponseView.Title = "Response";
        SessionList.ItemsSource = _visible;
        ShowDetails(null);

        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wirelens");
        _proxyBackupFile = Path.Combine(_dataDir, "system-proxy-backup.json");

        // If wirelens was killed while capturing, the system proxy still points at it. Put it back first.
        // (A leftover backup file is the signal: Restore deletes it after use, so its presence means a dirty exit.)
        bool recovered = TryRestoreSystemProxy();

        _ca = CertificateAuthority.LoadOrCreate(_dataDir);
        _proxy = new ProxyServer(new ProxyOptions()) { CertificateAuthority = _ca };
        // Marshal to the UI thread; the Session object keeps changing on workers, so handlers re-read its state when they run.
        _proxy.SessionCreated += s => _ui.TryEnqueue(() => OnSessionCreated(s));
        _proxy.SessionUpdated += s => _ui.TryEnqueue(() => OnSessionUpdated(s));
        _proxy.InternalError += ex => Debug.WriteLine($"wirelens internal error: {ex}");

        // Media capture: video/audio pieces are cached on disk for this run only.
        _settings = AppSettings.Load(Path.Combine(_dataDir, "settings.json"));
        _media = new MediaLibrary(Path.Combine(_dataDir, "media-cache"))
        {
            Enabled = _settings.CaptureMedia,
            FfmpegPath = Ffmpeg.Locate(_settings.FfmpegPath),
        };
        _proxy.ResponseTap = _media;
        MediaPanel.Initialize(_media, _settings);
        MediaPanel.CountChanged += count => MediaTab.Text = count > 0 ? $"Media ({count})" : "Media";

        // Tunnel and WebSocket sizes grow without new events; refresh those rows once a second.
        _tunnelTimer = _ui.CreateTimer();
        _tunnelTimer.Interval = TimeSpan.FromSeconds(1);
        _tunnelTimer.Tick += (_, _) =>
        {
            foreach (var vm in _openTunnels)
            {
                vm.Refresh();
            }

            if (_selected is not null && _openTunnels.Contains(_selected))
            {
                ShowDetails(_selected);
            }
        };
        _tunnelTimer.Start();

        Closed += OnClosed;
        // Last-chance restores for exits that bypass the Closed event (a normal close also restores in OnClosed).
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryRestoreSystemProxy();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => TryRestoreSystemProxy();

        try
        {
            _proxy.Start();
        }
        catch (Exception ex)
        {
            ShowError("wirelens couldn't start", ex.Message);
            CaptureToggle.IsEnabled = false;
            DecryptToggle.IsEnabled = false;
            UpdateStatus();
            return;
        }

        if (recovered)
        {
            ShowBanner(InfoBarSeverity.Informational, "Proxy settings restored",
                "wirelens didn't shut down cleanly last time, so your previous Windows proxy settings were put back.");
        }

        SetCapture(true);
    }

    // ------------------------------------------------------------------ capture & decryption

    private void CaptureToggle_Click(object sender, RoutedEventArgs e) => SetCapture(CaptureToggle.IsChecked == true);

    private void SetCapture(bool on)
    {
        try
        {
            if (on)
            {
                WindowsSystemProxy.Enable(_proxy.Address, _proxyBackupFile);
            }
            else
            {
                WindowsSystemProxy.Restore(_proxyBackupFile);
            }
        }
        catch (Exception ex)
        {
            ShowError(on ? "Couldn't set the system proxy" : "Couldn't restore the system proxy", ex.Message);
        }

        // Re-read the real state instead of trusting `on`: Enable/Restore may have failed or been overridden.
        bool capturing = WindowsSystemProxy.IsPointingAt(_proxy.Address);
        CaptureToggle.IsChecked = capturing;
        CaptureIcon.Glyph = capturing ? "" : "";
        CaptureText.Text = capturing ? "Capturing" : "Capture";
        UpdateStatus();
    }

    private async void DecryptToggle_Click(object sender, RoutedEventArgs e)
    {
        bool want = DecryptToggle.IsChecked == true;

        if (want && !_ca.IsRootTrusted())
        {
            DecryptToggle.IsChecked = false;
            // A ContentDialog isn't attached to a window automatically; XamlRoot says which window to show it in
            // (omitting it throws in WinUI 3 desktop apps).
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "Trust the wirelens certificate?",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "To read HTTPS traffic, wirelens acts as a certificate authority on this PC and needs " +
                           "Windows to trust its root certificate. Windows will ask you to confirm.\n\n" +
                           "The certificate was generated on this PC and its private key never leaves it. " +
                           "You can remove it any time from the Certificate menu.",
                },
                PrimaryButtonText = "Trust and decrypt",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            if (!TryTrustRoot())
            {
                return;
            }

            DecryptToggle.IsChecked = true;
        }

        // Applies to new CONNECT requests only, which is why open connections are dropped next.
        _proxy.DecryptHttps = want;
        // Existing tunnels were set up in the old mode; drop them so clients reconnect in the new one.
        _proxy.CloseAllConnections();
        MediaPanel.SetDecryptionState(want);
        UpdateStatus();

        if (want)
        {
            ShowBanner(InfoBarSeverity.Success, "HTTPS decryption is on",
                "New HTTPS connections are decrypted. Firefox uses its own certificate store; if it shows " +
                "certificate errors, enable security.enterprise_roots.enabled in about:config. Apps that pin " +
                "certificates will fail and show up as errors.");
        }
        else
        {
            Banner.IsOpen = false;
        }
    }

    private bool TryTrustRoot()
    {
        try
        {
            // Adding to the CurrentUser Root store makes Windows show its own confirmation dialog (no admin rights needed).
            _ca.TrustRoot();
        }
        catch (CryptographicException)
        {
            // Thrown when the user clicks "No" in the Windows security warning.
        }

        if (_ca.IsRootTrusted())
        {
            return true;
        }

        ShowBanner(InfoBarSeverity.Warning, "Certificate not trusted",
            "Windows didn't add the wirelens certificate, so HTTPS can't be decrypted.");
        return false;
    }

    // ------------------------------------------------------------------ sessions

    private void OnSessionCreated(Session session)
    {
        var vm = new SessionViewModel(session);
        _all.Add(vm);
        _byId[session.Id] = vm;
        if (IsOpenTunnel(session))
        {
            _openTunnels.Add(vm);
        }

        if (_all.Count > MaxSessions)
        {
            // TrimOldest rebuilds the visible list from _all (which already includes this session), so don't add it twice.
            TrimOldest(MaxSessions / 10);
            return;
        }

        if (vm.Matches(_filter))
        {
            _visible.Add(vm);
            if (AutoScrollToggle.IsChecked == true)
            {
                SessionList.ScrollIntoView(vm);
            }
        }
        UpdateCounts();
    }

    private void OnSessionUpdated(Session session)
    {
        if (!_byId.TryGetValue(session.Id, out var vm))
        {
            return;
        }

        vm.Refresh();
        if (IsOpenTunnel(session))
        {
            _openTunnels.Add(vm);
        }
        else
        {
            _openTunnels.Remove(vm);
        }

        if (vm == _selected)
        {
            ShowDetails(vm);
        }
    }

    // Open tunnels/WebSockets get no update events while bytes flow, so they are polled by _tunnelTimer instead.
    private static bool IsOpenTunnel(Session s) =>
        s.State == SessionState.Active && s.Kind is SessionKind.Tunnel or SessionKind.WebSocket;

    private void TrimOldest(int count)
    {
        foreach (var vm in _all.Take(count))
        {
            _byId.Remove(vm.Session.Id);
            _openTunnels.Remove(vm);
        }
        _all.RemoveRange(0, count);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        // Clearing the bound collection resets the ListView selection, so remember it and re-select afterwards.
        var selected = _selected;
        _visible.Clear();
        foreach (var vm in _all)
        {
            if (vm.Matches(_filter))
            {
                _visible.Add(vm);
            }
        }
        if (selected is not null && _visible.Contains(selected))
        {
            SessionList.SelectedItem = selected;
        }

        UpdateCounts();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filter = FilterBox.Text.Trim();
        ApplyFilter();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _all.Clear();
        _byId.Clear();
        _openTunnels.Clear();
        _visible.Clear();
        ShowDetails(null);
        UpdateCounts();
    }

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = SessionList.SelectedItem as SessionViewModel;
        ShowDetails(_selected);
    }

    private void ShowDetails(SessionViewModel? vm)
    {
        if (vm is null)
        {
            RequestView.Show(MessageContent.Empty("Select a session to inspect its request."));
            ResponseView.Show(MessageContent.Empty("Select a session to inspect its response."));
            return;
        }
        RequestView.Show(MessageContent.ForRequest(vm.Session));
        ResponseView.Show(MessageContent.ForResponse(vm.Session));
    }

    // Right-clicking a row selects it, so the context menu acts on the selected session.
    private void SessionList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is SessionViewModel vm)
        {
            SessionList.SelectedItem = vm;
        }
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(_selected.Url);
        Clipboard.SetContent(package);
    }

    private void FilterHost_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not null)
        {
            FilterBox.Text = _selected.Host; // TextChanged applies the filter
        }
    }

    // ------------------------------------------------------------------ view switching

    private void ViewSwitcher_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (MediaPanel is null || TrafficPanel is null)
        {
            return; // can fire while the page is still loading
        }

        bool media = ViewSwitcher.SelectedItem == MediaTab;
        MediaPanel.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        TrafficPanel.Visibility = media ? Visibility.Collapsed : Visibility.Visible;
        TrafficTools.Visibility = TrafficPanel.Visibility;
        FilterBox.Visibility = TrafficPanel.Visibility;
    }

    // ------------------------------------------------------------------ certificate menu

    private void TrustCertificate_Click(object sender, RoutedEventArgs e)
    {
        if (_ca.IsRootTrusted())
        {
            ShowBanner(InfoBarSeverity.Success, "Already trusted", "The wirelens root certificate is already trusted on this PC.");
            return;
        }
        if (TryTrustRoot())
        {
            ShowBanner(InfoBarSeverity.Success, "Certificate trusted", "Turn on \"Decrypt HTTPS\" to start reading HTTPS traffic.");
        }
    }

    private void RemoveCertificate_Click(object sender, RoutedEventArgs e)
    {
        if (DecryptToggle.IsChecked == true)
        {
            DecryptToggle.IsChecked = false;
            _proxy.DecryptHttps = false;
            _proxy.CloseAllConnections();
            MediaPanel.SetDecryptionState(false);
        }

        try
        {
            int removed = _ca.UntrustRoots();
            ShowBanner(InfoBarSeverity.Success, "Certificate removed",
                removed > 0 ? "The wirelens root certificate is no longer trusted. HTTPS decryption is off."
                            : "The wirelens root certificate wasn't in your trusted roots.");
        }
        catch (CryptographicException ex)
        {
            ShowError("Couldn't remove the certificate", ex.Message);
        }
        UpdateStatus();
    }

    private void ExportCertificate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var target = Path.Combine(desktop, "wirelensRoot.cer");
            File.Copy(_ca.PublicCertificatePath, target, overwrite: true);
            ShowBanner(InfoBarSeverity.Success, "Certificate saved",
                $"Saved to {target}. Install it on another device or browser to decrypt its traffic. " +
                $"Devices on your network can't reach wirelens, which only listens on this PC.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("Couldn't save the certificate", ex.Message);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dataDir}\"") { UseShellExecute = true });

    // ------------------------------------------------------------------ status & messages

    private void UpdateStatus()
    {
        if (!_proxy.IsRunning)
        {
            StatusText.Text = "Not running";
            return;
        }
        var parts = new List<string> { $"Listening on {_proxy.Address}" };
        parts.Add(CaptureToggle.IsChecked == true
            ? "System proxy on"
            : "System proxy off — only apps set to use this address are captured");
        parts.Add(_proxy.DecryptHttps ? "HTTPS decrypted" : "HTTPS shown as tunnels");
        StatusText.Text = string.Join("   ·   ", parts);
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        CountText.Text = _visible.Count == _all.Count
            ? $"{_all.Count:N0} sessions"
            : $"{_visible.Count:N0} of {_all.Count:N0} sessions";
        EmptyListText.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyListText.Text = _all.Count == 0
            ? "Waiting for traffic… Open a website or app to see its requests here."
            : "No sessions match the filter.";
    }

    private void ShowBanner(InfoBarSeverity severity, string title, string message)
    {
        Banner.Severity = severity;
        Banner.Title = title;
        Banner.Message = message;
        Banner.IsOpen = true;
    }

    public void ShowError(string title, string message) => ShowBanner(InfoBarSeverity.Error, title, message);

    // ------------------------------------------------------------------ shutdown

    private bool TryRestoreSystemProxy()
    {
        lock (_restoreLock)
        {
            try
            {
                return WindowsSystemProxy.Restore(_proxyBackupFile);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _tunnelTimer.Stop();
        TryRestoreSystemProxy();
        MediaPanel.Shutdown();
        Dispose();
    }

    /// <summary>Stops the proxy and releases the media cache and certificate authority. Called when the window closes.</summary>
    public void Dispose()
    {
        // Stop the proxy before disposing the media library it feeds.
        _proxy.Dispose();
        _media.Dispose(); // deletes the cached pieces; saved videos are kept
        _ca.Dispose();
    }
}
