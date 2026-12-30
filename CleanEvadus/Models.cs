using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        var parts = new System.Collections.Generic.List<string>();
        if ((Modifiers & 0x0002) != 0) parts.Add("Ctrl");
        if ((Modifiers & 0x0001) != 0) parts.Add("Alt");
        if ((Modifiers & 0x0004) != 0) parts.Add("Shift");
        if ((Modifiers & 0x0008) != 0) parts.Add("Win");
        parts.Add(System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)VirtualKey).ToString());
        return string.Join(" + ", parts);
    }
}

public class AppSettings
{
    public double Width { get; set; }
    public double Height { get; set; }
    public bool RestoreTabsOnStartup { get; set; }
    public bool MinimizeOnFocusLoss { get; set; }
    public string Theme { get; set; } = "Dark";
    public double Opacity { get; set; } = 1.0;
    public bool EnableDevTools { get; set; } = false;
    public bool EnableContextMenus { get; set; } = false;

    // Customizable global shortcuts (default: Shift + Alt + key)
    public HotkeyBinding HideHotkey { get; set; } = new(0x0005, 0x43);       // C
    public HotkeyBinding ScreenshotHotkey { get; set; } = new(0x0005, 0x5A); // Z
    public HotkeyBinding MoveUpHotkey { get; set; } = new(0x0005, 0x57);     // W
    public HotkeyBinding MoveLeftHotkey { get; set; } = new(0x0005, 0x41);   // A
    public HotkeyBinding MoveDownHotkey { get; set; } = new(0x0005, 0x53);   // S
    public HotkeyBinding MoveRightHotkey { get; set; } = new(0x0005, 0x44);  // D
    public HotkeyBinding AutoTypeHotkey { get; set; } = new(0x0005, 0x56);   // V
}

public class Bookmark : INotifyPropertyChanged
{
    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    private string _url = string.Empty;
    public string Url
    {
        get => _url;
        set { _url = value; OnPropertyChanged(); }
    }

    private BitmapImage? _favicon;
    public BitmapImage? Favicon
    {
        get => _favicon;
        set { _favicon = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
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
