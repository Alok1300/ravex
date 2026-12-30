using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace CleanEvadus;

public class HotkeyBinding
{
    public uint Modifiers { get; set; } // MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint VirtualKey { get; set; }

    public HotkeyBinding() { }
    public HotkeyBinding(uint modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public string ToDisplayString()
    {
        var parts = new List<string>();
        if ((Modifiers & 0x0002) != 0) parts.Add("Ctrl");
        if ((Modifiers & 0x0001) != 0) parts.Add("Alt");
        if ((Modifiers & 0x0004) != 0) parts.Add("Shift");
        if ((Modifiers & 0x0008) != 0) parts.Add("Win");
        parts.Add(KeyInterop.KeyFromVirtualKey((int)VirtualKey).ToString());
        return string.Join(" + ", parts);
    }
}

public class AppSettings
{
    public double Width { get; set; }
    public double Height { get; set; }
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool MinimizeOnFocusLoss { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = true;
    public bool NoFocusOnShow { get; set; } = false;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool ClearScreenshotsOnClose { get; set; } = true;
    public bool EnableDevTools { get; set; } = false;
    public bool EnableContextMenus { get; set; } = false;
    public double Opacity { get; set; } = 1.0;
    public string AccentTheme { get; set; } = "Emerald"; // Emerald, Blue, Crimson, Violet, Amber, Stealth
    public string LastActiveAi { get; set; } = "ChatGPT"; // ChatGPT, Claude, Gemini
    public string AutoTypeSpeed { get; set; } = "Normal"; // Fast, Normal, Human
    public string ScratchpadText { get; set; } = string.Empty;

    // Customizable global hotkeys (defaults: Shift + Alt + key)
    public HotkeyBinding HideHotkey { get; set; } = new(0x0005, 0x43);         // C
    public HotkeyBinding ScreenshotHotkey { get; set; } = new(0x0005, 0x5A);   // Z
    public HotkeyBinding SnipHotkey { get; set; } = new(0x0005, 0x58);         // X
    public HotkeyBinding AutoTypeHotkey { get; set; } = new(0x0005, 0x56);     // V
    public HotkeyBinding ClickThroughHotkey { get; set; } = new(0x0005, 0x47); // G
    public HotkeyBinding PanicHotkey { get; set; } = new(0x0005, 0x50);        // P
    public HotkeyBinding OpacityUpHotkey { get; set; } = new(0x0005, 0x26);    // Up Arrow
    public HotkeyBinding OpacityDownHotkey { get; set; } = new(0x0005, 0x28);  // Down Arrow
    public HotkeyBinding MoveUpHotkey { get; set; } = new(0x0005, 0x57);       // W
    public HotkeyBinding MoveLeftHotkey { get; set; } = new(0x0005, 0x41);     // A
    public HotkeyBinding MoveDownHotkey { get; set; } = new(0x0005, 0x53);     // S
    public HotkeyBinding MoveRightHotkey { get; set; } = new(0x0005, 0x44);    // D
}

[StructLayout(LayoutKind.Sequential)]
public struct POINT
{
    public int X;
    public int Y;
}

public class Screenshot : INotifyPropertyChanged
{
    private BitmapImage? _image;
    public BitmapImage? Image
    {
        get => _image;
        set { _image = value; OnPropertyChanged(); }
    }

    public string FilePath { get; set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
