using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Wirelens.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The single-instance mutex must be held for the whole process lifetime; Windows releases it when the process exits.")]
public partial class App : Application
{
    private MainWindow? _window;
    // Kept in a field for the life of the app: if the Mutex object were garbage collected it would release
    // ownership and a second instance could start.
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
        // Named mutexes are machine-wide kernel objects. The "Local\" prefix scopes the name to the current login
        // session (so different users/RDP sessions don't block each other); "Global\" would span all sessions.
        // createdNew (isFirst) is false when another process already owns a mutex with this name.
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
        // Find the first instance's top-level window by its exact title (null class name = any class). WinUI 3 gives no
        // simple cross-process handle to it, so this Win32 lookup is the lightweight option.
        IntPtr hwnd = FindWindow(null, MainWindow.WindowTitle);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // Restore first so a minimized window is un-minimized; SetForegroundWindow alone doesn't do that.
        ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
    }

    // ShowWindow command: activates and displays the window at its original size/position, un-minimizing it.
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
