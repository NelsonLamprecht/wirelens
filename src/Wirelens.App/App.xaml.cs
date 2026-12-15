using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Wirelens.App;

public partial class App : Application
{
    private MainWindow? _window;
    private Mutex? _singleInstance;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // Keep the proxy alive rather than crashing (which would leave the system proxy pointing nowhere).
            e.Handled = true;
            _window?.ShowError("Unexpected error", e.Message);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Two copies would fight over the system proxy setting, so only allow one.
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\wirelens.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            BringExistingWindowToFront();
            Exit();
            return;
        }

        _window = new MainWindow();
        _window.Activate();
    }

    private static void BringExistingWindowToFront()
    {
        IntPtr hwnd = FindWindow(null, MainWindow.WindowTitle);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
    }

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
