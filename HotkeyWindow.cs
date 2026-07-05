using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardLM;

/// <summary>
/// A native window with no visible UI, whose only job is to receive the
/// WM_HOTKEY message Windows sends when our global hotkey is pressed.
/// </summary>
// "NativeWindow" gives us a real OS window handle (HWND) without any visible
// UI - we only need it so Windows has somewhere to deliver the hotkey message.
// "IDisposable" is the standard C# contract for "I hold onto an external
// resource; call Dispose() to clean it up." App.xaml.cs calls Dispose() on
// this object when the app exits.
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    // Raised after every capture attempt (even an empty one) with whatever
    // text ended up on the clipboard. App.xaml.cs subscribes to this and
    // forwards the text into the main window's entry list.
    public event Action<string>? TextCaptured;

    // WM_HOTKEY is the numeric ID Windows uses for "a registered hotkey fired."
    // Every Windows message (key press, mouse move, resize, etc.) is just a
    // number like this under the hood.
    private const int WM_HOTKEY = 0x0312;

    // Our own made-up ID for *this* hotkey registration. You could register
    // several different hotkeys on the same window; this ID is how you'd tell
    // them apart when a WM_HOTKEY message arrives. We only have one, so it's
    // always 1.
    private const int HotkeyId = 1;

    // These are "modifier" bit flags that RegisterHotKey expects, OR'd (|)
    // together into a single number, because the Windows API packs multiple
    // yes/no options into the individual bits of one integer instead of using
    // separate parameters.
    private const uint ModControl = 0x0002;   // require Ctrl held
    private const uint ModAlt = 0x0001;       // require Alt held
    private const uint ModNoRepeat = 0x4000;  // fire once per press, not repeatedly while held

    // "Virtual key codes" - Windows' numeric ID for each physical key.
    private const uint VkC = 0x43;       // the 'C' key (used with RegisterHotKey, which wants a uint)
    private const byte VkMenu = 0x12;    // Alt (old Windows terminology called Alt the "menu" key)
    private const byte VkControl = 0x11; // Ctrl

    // Flag for keybd_event meaning "release this key" instead of "press it."
    private const uint KeyEventFKeyUp = 0x0002;

    // --- P/Invoke declarations ---
    // C# has no built-in idea of "global hotkey" or "simulate a keypress" -
    // those are OS features. [DllImport] + "extern" tells the runtime: "this
    // method has no C# body; go find the real implementation inside
    // user32.dll" (the core Windows library for windows, input, and
    // messages). Calling native OS functions like this is called P/Invoke.

    // Asks Windows to send WM_HOTKEY to `hWnd` whenever `vk` is pressed
    // together with the modifiers in `fsModifiers`. Returns false if some
    // other app already grabbed that combination.
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    // Cancels a registration made with RegisterHotKey.
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // Injects a fake key press or release into the system, as if a real
    // keyboard did it. We use this to simulate Ctrl+C.
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public HotkeyWindow()
    {
        // NativeWindow starts out with no actual OS window behind it. This
        // line forces Windows to create the real handle, which is required
        // before RegisterHotKey has anything to attach to.
        CreateHandle(new CreateParams());

        // Register Ctrl+Alt+C as our global hotkey. "Global" means it fires
        // no matter which app is focused, unlike a normal keyboard shortcut
        // which only fires inside one app's own window.
        if (!RegisterHotKey(Handle, HotkeyId, ModControl | ModAlt | ModNoRepeat, VkC))
        {
            Console.WriteLine("Failed to register Ctrl+Alt+C. Another app may already be using it.");
        }
    }

    // Windows calls this method for *every* message this window ever
    // receives - there are hundreds of message types (mouse clicks, paint
    // requests, focus changes, etc.). We only care about one of them.
    protected override void WndProc(ref Message m)
    {
        // m.WParam carries the HotkeyId we registered with, so if we had
        // multiple hotkeys we could tell them apart here.
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
        {
            CaptureSelectedText();
        }

        // Let the base class handle everything else normally. Skipping this
        // would break the window's default behavior for all other messages.
        base.WndProc(ref m);
    }

    // There is no Windows API that just hands you "the text the user has
    // selected in some other app." So we fake it: simulate a Ctrl+C
    // keypress, wait for the target app to react, then read whatever landed
    // on the clipboard.
    private void CaptureSelectedText()
    {
        // Remember whatever was already on the clipboard so we can put it
        // back at the end, instead of permanently overwriting it.
        string? previousClipboardText = Clipboard.ContainsText() ? Clipboard.GetText() : null;

        // Clear it so that afterward we can tell whether a copy actually
        // happened (if the clipboard is still empty, nothing was selected).
        Clipboard.Clear();

        // At the exact moment the hotkey fires, you are still physically
        // holding down Ctrl and Alt (you haven't let go yet). If we simply
        // simulated Ctrl+C now, the target app would actually see
        // Ctrl+Alt+C, not Ctrl+C, and most apps don't treat that as "copy."
        // So we forcibly tell Windows "treat Alt and Ctrl as released" first.
        keybd_event(VkMenu, 0, KeyEventFKeyUp, UIntPtr.Zero);
        keybd_event(VkControl, 0, KeyEventFKeyUp, UIntPtr.Zero);
        Thread.Sleep(30); // give that release a moment to register

        // Now simulate a clean Ctrl+C ourselves: Ctrl down, C down, C up,
        // Ctrl up. To the target app this is indistinguishable from you
        // actually pressing Ctrl+C.
        keybd_event(VkControl, 0, 0, UIntPtr.Zero);       // Ctrl down (0 = "key down" flag)
        keybd_event((byte)VkC, 0, 0, UIntPtr.Zero);       // C down
        Thread.Sleep(30);
        keybd_event((byte)VkC, 0, KeyEventFKeyUp, UIntPtr.Zero);    // C up
        keybd_event(VkControl, 0, KeyEventFKeyUp, UIntPtr.Zero);   // Ctrl up

        // The target app's copy handler runs asynchronously - give it a
        // moment to actually populate the clipboard before we read it.
        Thread.Sleep(150);

        string capturedText = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;

        // Restore whatever was on the clipboard before, so this tool doesn't
        // disrupt your normal copy/paste.
        if (previousClipboardText != null)
        {
            Clipboard.SetText(previousClipboardText);
        }

        // Let anyone listening (the main window) know a capture happened.
        TextCaptured?.Invoke(capturedText);
    }

    // Called from App.xaml.cs when the app exits. Cleans up so the hotkey
    // isn't left dangling and other apps (or a future run of this one) can
    // use it.
    public void Dispose()
    {
        UnregisterHotKey(Handle, HotkeyId);
        DestroyHandle();
    }
}
