using System.Windows;

namespace ClipboardLM;

// This is the actual startup point of a WPF app (App.xaml's build action
// "ApplicationDefinition" generates a Main() method behind the scenes that
// creates this class and calls Run() on it - that's why there's no
// Program.cs anymore).
public partial class App : System.Windows.Application
{
    private HotkeyWindow? _hotkeyWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;

        // Created here, on the same UI thread WPF pumps messages on, so its
        // hidden window still receives WM_HOTKEY even though WPF (not
        // Windows Forms) owns the message loop for this thread.
        _hotkeyWindow = new HotkeyWindow();
        _hotkeyWindow.TextCaptured += capturedText => mainWindow.AddCapturedEntry(capturedText);

        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeyWindow?.Dispose();
        base.OnExit(e);
    }
}
