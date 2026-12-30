using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CleanEvadus;

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;

    private readonly LicenseManager _licenseManager;
    private readonly string _activeCode;
    private LicenseVerifyResult _licenseInfo;
    private readonly DispatcherTimer _licenseHeartbeatTimer;

    private readonly string _userDataFolder;
    private readonly string _bookmarksFilePath;
    private readonly string _screenshotsTempFolder;
    private readonly string _settingsFilePath;
    private readonly string _tabsFilePath;

    private bool _addressBarHasIntendedChanges;
    private bool _isMinimized;
    private bool _restoreTabsOnStartup;
    private bool _minimizeOnFocusLoss = true;
    private bool _isDarkMode = true;
    private double _overlayOpacity = 1.0;
    private bool _enableDevTools;
    private bool _enableContextMenus;

    private Border? _webViewPlaceholder;
    private System.Windows.Controls.Button? _backButton;
    private System.Windows.Controls.Button? _forwardButton;
    private System.Windows.Controls.Button? _refreshButton;
    private System.Windows.Controls.TextBox? _addressBar;
    private System.Windows.Controls.Image? _loadingSpinner;
    private Grid? _screenshotTray;
    private System.Windows.Controls.Button? _toggleScreenshotsButton;
    private Grid _modalOverlay;

    private readonly Dictionary<WebView2CompositionControl, bool> _tabLoadingStates = new();
    private readonly GlobalKeyboardHook _keyboardHook;
    private bool _ctrlPressed, _shiftPressed, _altPressed, _winPressed;
    private readonly HashSet<uint> _swallowedKeys = new();
    private bool _isCapturingHotkey;

    private HotkeyBinding _hideHotkey = new(MOD_SHIFT | MOD_ALT, 0x43);       // C
    private HotkeyBinding _screenshotHotkey = new(MOD_SHIFT | MOD_ALT, 0x5A); // Z
    private HotkeyBinding _moveUpHotkey = new(MOD_SHIFT | MOD_ALT, 0x57);     // W
    private HotkeyBinding _moveLeftHotkey = new(MOD_SHIFT | MOD_ALT, 0x41);   // A
    private HotkeyBinding _moveDownHotkey = new(MOD_SHIFT | MOD_ALT, 0x53);   // S
    private HotkeyBinding _moveRightHotkey = new(MOD_SHIFT | MOD_ALT, 0x44);  // D
    private HotkeyBinding _autoTypeHotkey = new(MOD_SHIFT | MOD_ALT, 0x56);   // V

    private System.Windows.Point _dragStartPoint;
    private TabItem? _draggedTab;

    public ObservableCollection<Bookmark> Bookmarks { get; set; }
    public ObservableCollection<Screenshot> Screenshots { get; set; }

    public static readonly DependencyProperty IsTabDraggingProperty =
        DependencyProperty.Register(nameof(IsTabDragging), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public bool IsTabDragging
    {
        get => (bool)GetValue(IsTabDraggingProperty);
        set => SetValue(IsTabDraggingProperty, value);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public MainWindow(LicenseManager licenseManager, string activeCode, LicenseVerifyResult licenseInfo)
    {
        InitializeComponent();

        _licenseManager = licenseManager;
        _activeCode = activeCode;
        _licenseInfo = licenseInfo;

        // Wrap root content with modal dim overlay
        var originalContent = Content as UIElement;
        var rootGrid = new Grid();
        Content = rootGrid;
        _modalOverlay = new Grid
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, 0, 0, 0)),
            Visibility = Visibility.Collapsed
        };
        if (originalContent != null) rootGrid.Children.Add(originalContent);
        rootGrid.Children.Add(_modalOverlay);

        var workArea = SystemParameters.WorkArea;
        Width = Math.Clamp(workArea.Width * 0.72, MinWidth, workArea.Width - 24);
        Height = Math.Clamp(workArea.Height * 0.80, MinHeight, workArea.Height - 24);
        Topmost = true;

        SourceInitialized += MainWindow_SourceInitialized;
        Closed += MainWindow_Closed;
        Loaded += MainWindow_Loaded;
        MouseLeftButtonDown += MainWindow_MouseLeftButtonDown;
        Deactivated += MainWindow_Deactivated;
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        _userDataFolder = App.AppDataFolder;
        Directory.CreateDirectory(_userDataFolder);
        _settingsFilePath = Path.Combine(_userDataFolder, "settings.json");
        _tabsFilePath = Path.Combine(_userDataFolder, "tabs.json");
        _bookmarksFilePath = Path.Combine(_userDataFolder, "bookmarks.json");

        LoadSettings();
        ApplyTheme(_isDarkMode);

        Bookmarks = new ObservableCollection<Bookmark>();
        LoadBookmarks();

        _screenshotsTempFolder = Path.Combine(Path.GetTempPath(), "RAVEX_Screenshots");
        Directory.CreateDirectory(_screenshotsTempFolder);
        Screenshots = new ObservableCollection<Screenshot>();

        _keyboardHook = new GlobalKeyboardHook();
        _keyboardHook.KeyDown += GlobalKeyboardHook_KeyDown;
        _keyboardHook.KeyUp += GlobalKeyboardHook_KeyUp;

        DataContext = this;

        if (!RestoreTabsIfEnabled())
        {
            AddNewBrowserTab("https://www.google.com");
        }

        // Silent license heartbeat every 5 minutes (enforces admin revokes / resets live)
        _licenseHeartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _licenseHeartbeatTimer.Tick += async (_, _) => await RunLicenseHeartbeatAsync();
        _licenseHeartbeatTimer.Start();
    }

    private async Task RunLicenseHeartbeatAsync()
    {
        var check = await _licenseManager.VerifyAsync(_activeCode);
        if (check.Ok)
        {
            _licenseInfo = check;
            return;
        }

        // Ignore transient network errors; lock only on explicit server rejections
        if (check.Reason is "revoked" or "expired" or "device_mismatch" or "ip_mismatch" or "invalid_code")
        {
            _licenseHeartbeatTimer.Stop();
            _licenseManager.ClearLocalLicense();
            System.Windows.MessageBox.Show(
                $"Your access code is no longer valid on this device:\n{check.Message}",
                "RAVEX — Access Revoked",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.T:
                    AddNewBrowserTab("https://www.google.com");
                    e.Handled = true;
                    break;
                case Key.L:
                    _addressBar?.Focus();
                    _addressBar?.SelectAll();
                    e.Handled = true;
                    break;
                case Key.R:
                    GetCurrentWebView()?.Reload();
                    e.Handled = true;
                    break;
                case Key.W:
                    if (BrowserTabs.SelectedItem is TabItem selected)
                    {
                        if (BrowserTabs.Items.Count > 1) CloseTab(selected);
                        e.Handled = true;
                    }
                    break;
            }
        }
    }

    #region Window Initialization & Capture Exclusion

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int extendedStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, extendedStyle | WS_EX_LAYERED | WS_EX_TOOLWINDOW);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        ApplyOverlayOpacity(_overlayOpacity);
    }

    private void Dialog_SourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not Window window) return;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        int extendedStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, extendedStyle | WS_EX_LAYERED | WS_EX_TOOLWINDOW);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private void ApplyOverlayOpacity(double opacity)
    {
        _overlayOpacity = Math.Clamp(opacity, 0.04, 1.0);
        Opacity = _overlayOpacity;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var template = BrowserTabs.Template;
        if (template.FindName("NewTabButton", BrowserTabs) is System.Windows.Controls.Button newTabBtn)
            newTabBtn.Click += (_, _) => AddNewBrowserTab("https://www.google.com");

        if (template.FindName("MinimizeButton", BrowserTabs) is System.Windows.Controls.Button minBtn)
            minBtn.Click += (_, _) => MinimizeCustom();

        if (template.FindName("ExitButton", BrowserTabs) is System.Windows.Controls.Button exitBtn)
            exitBtn.Click += ExitButton_Click;

        _backButton = template.FindName("BackButton", BrowserTabs) as System.Windows.Controls.Button;
        _forwardButton = template.FindName("ForwardButton", BrowserTabs) as System.Windows.Controls.Button;
        _refreshButton = template.FindName("RefreshButton", BrowserTabs) as System.Windows.Controls.Button;
        _addressBar = template.FindName("AddressBar", BrowserTabs) as System.Windows.Controls.TextBox;
        _loadingSpinner = template.FindName("LoadingSpinner", BrowserTabs) as System.Windows.Controls.Image;
        _webViewPlaceholder = template.FindName("WebViewPlaceholder", BrowserTabs) as Border;

        if (_backButton != null) _backButton.Click += (_, _) => GetCurrentWebView()?.GoBack();
        if (_forwardButton != null) _forwardButton.Click += (_, _) => GetCurrentWebView()?.GoForward();
        if (_refreshButton != null) _refreshButton.Click += (_, _) => GetCurrentWebView()?.Reload();

        if (_addressBar != null)
        {
            _addressBar.KeyDown += AddressBar_KeyDown;
            _addressBar.GotKeyboardFocus += AddressBar_GotKeyboardFocus;
            _addressBar.LostFocus += AddressBar_LostFocus;
            _addressBar.PreviewMouseLeftButtonDown += AddressBar_PreviewMouseLeftButtonDown;
        }

        _screenshotTray = template.FindName("ScreenshotTray", BrowserTabs) as Grid;
        _toggleScreenshotsButton = template.FindName("ToggleScreenshotsButton", BrowserTabs) as System.Windows.Controls.Button;
        if (_toggleScreenshotsButton != null)
        {
            _toggleScreenshotsButton.Click += ToggleScreenshotsButton_Click;
            _toggleScreenshotsButton.ToolTip = "Toggle Screenshots Tray (Shift + Alt + Z)";
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _licenseHeartbeatTimer.Stop();
        SaveBookmarks();
        SaveSettings();
        _keyboardHook.Dispose();
        try
        {
            if (Directory.Exists(_screenshotsTempFolder))
                Directory.Delete(_screenshotsTempFolder, true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not delete temp screenshot folder: {ex.Message}");
        }
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        if (_minimizeOnFocusLoss && !_isMinimized && OwnedWindows.Count == 0)
            MinimizeCustom();
    }

    private void MainWindow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isMinimized)
        {
            if (e.ClickCount >= 2) RestoreWindow();
            else { try { DragMove(); } catch { } }
            return;
        }

        if (e.Source == MainOverlayBorder ||
            (e.Source is Grid g && g.Name != "templateRoot") ||
            e.Source is DockPanel ||
            (e.Source is Border b && b.Name != "MainOverlayBorder" && b.TemplatedParent == null))
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }
    }

    private void MinimizeCustom()
    {
        if (_isMinimized) return;
        _isMinimized = true;
        Hide(); // Completely vanishes from screen (no square dot left behind)
    }

    private void RestoreWindow()
    {
        if (!_isMinimized) return;
        _isMinimized = false;
        Show();
        Activate();
        Focus();
    }

    private void AiQuickLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string targetUrl) return;
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri)) return;

        // If a tab for this AI is already open, switch to it instead of duplicating
        foreach (TabItem item in BrowserTabs.Items)
        {
            if (item.Content is WebView2CompositionControl wv &&
                wv.Source != null &&
                string.Equals(wv.Source.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                BrowserTabs.SelectedItem = item;
                return;
            }
        }

        AddNewBrowserTab(targetUrl);
    }

    #endregion

    #region Global Keyboard Hook & Screenshots

    private void GlobalKeyboardHook_KeyUp(object? sender, GlobalKeyEventArgs e)
    {
        if (_swallowedKeys.Remove(e.Kbdllhookstruct.vkCode))
            e.Handled = true;

        switch (e.Key)
        {
            case Key.LeftCtrl: case Key.RightCtrl: _ctrlPressed = false; break;
            case Key.LeftShift: case Key.RightShift: _shiftPressed = false; break;
            case Key.LeftAlt: case Key.RightAlt: _altPressed = false; break;
            case Key.LWin: case Key.RWin: _winPressed = false; break;
        }
    }

    private void GlobalKeyboardHook_KeyDown(object? sender, GlobalKeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.LeftCtrl: case Key.RightCtrl: _ctrlPressed = true; break;
            case Key.LeftShift: case Key.RightShift: _shiftPressed = true; break;
            case Key.LeftAlt: case Key.RightAlt: _altPressed = true; break;
            case Key.LWin: case Key.RWin: _winPressed = true; break;
        }

        if (_isCapturingHotkey) return;

        bool handled = false;
        const int step = 50;

        if (MatchesHotkey(_hideHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() => { if (_isMinimized) RestoreWindow(); else MinimizeCustom(); });
            handled = true;
        }
        else if (MatchesHotkey(_screenshotHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(CaptureActiveScreen);
            handled = true;
        }
        else if (MatchesHotkey(_moveUpHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() => Top -= step);
            handled = true;
        }
        else if (MatchesHotkey(_moveLeftHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() => Left -= step);
            handled = true;
        }
        else if (MatchesHotkey(_moveDownHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() => Top += step);
            handled = true;
        }
        else if (MatchesHotkey(_moveRightHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() => Left += step);
            handled = true;
        }
        else if (MatchesHotkey(_autoTypeHotkey, e.Kbdllhookstruct.vkCode))
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        string text = System.Windows.Clipboard.GetText();
                        AutoTyper.TypeTextAsync(text);
                    }
                }
                catch (Exception ex) { Debug.WriteLine($"AutoType failed: {ex.Message}"); }
            });
            handled = true;
        }

        if (handled)
        {
            e.Handled = true;
            _swallowedKeys.Add(e.Kbdllhookstruct.vkCode);
        }
    }

    private bool MatchesHotkey(HotkeyBinding binding, uint vkCode)
    {
        if (binding.VirtualKey != vkCode) return false;
        return _ctrlPressed == ((binding.Modifiers & MOD_CONTROL) != 0)
            && _shiftPressed == ((binding.Modifiers & MOD_SHIFT) != 0)
            && _altPressed == ((binding.Modifiers & MOD_ALT) != 0)
            && _winPressed == ((binding.Modifiers & MOD_WIN) != 0);
    }

    private void CaptureActiveScreen()
    {
        GetCursorPos(out POINT cursorPoint);
        var activeScreen = Screen.AllScreens.FirstOrDefault(s => s.Bounds.Contains(cursorPoint.X, cursorPoint.Y)) ?? Screen.PrimaryScreen;
        if (activeScreen == null) return;
        var bounds = activeScreen.Bounds;

        using var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var tempFilePath = Path.Combine(_screenshotsTempFolder, $"{Guid.NewGuid()}.png");
        bitmap.Save(tempFilePath, ImageFormat.Png);

        Screenshots.Add(new Screenshot { Image = BitmapToImageSource(bitmap), FilePath = tempFilePath });
        if (_screenshotTray != null && _screenshotTray.Visibility == Visibility.Collapsed)
            _screenshotTray.Visibility = Visibility.Visible;
    }

    private static BitmapImage BitmapToImageSource(Bitmap bitmap)
    {
        using var memory = new MemoryStream();
        bitmap.Save(memory, ImageFormat.Png);
        memory.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.StreamSource = memory;
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.EndInit();
        img.Freeze();
        return img;
    }

    private void ToggleScreenshotsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_screenshotTray != null)
            _screenshotTray.Visibility = _screenshotTray.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SendScreenshotToAi_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn ||
            btn.Tag is not string targetUrl ||
            btn.DataContext is not Screenshot screenshot ||
            !File.Exists(screenshot.FilePath))
            return;

        // Always copy screenshot to clipboard as an instant fallback (Ctrl+V works anywhere)
        try
        {
            if (screenshot.Image != null)
                System.Windows.Clipboard.SetImage(screenshot.Image);
        }
        catch (Exception ex) { Debug.WriteLine($"Clipboard image copy failed: {ex.Message}"); }

        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri)) return;

        // Find existing tab for this AI or open a new one
        WebView2CompositionControl? targetWebView = null;
        bool openedNew = false;
        foreach (TabItem item in BrowserTabs.Items)
        {
            if (item.Content is WebView2CompositionControl wv &&
                wv.Source != null &&
                string.Equals(wv.Source.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                BrowserTabs.SelectedItem = item;
                targetWebView = wv;
                break;
            }
        }

        if (targetWebView == null)
        {
            AddNewBrowserTab(targetUrl);
            openedNew = true;
            await Task.Delay(openedNew ? 2200 : 200);
            targetWebView = GetCurrentWebView();
        }

        if (targetWebView?.CoreWebView2 == null) return;

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(screenshot.FilePath);
            string base64 = Convert.ToBase64String(bytes);
            string fileNameJson = JsonSerializer.Serialize(Path.GetFileName(screenshot.FilePath));

            string script = $@"
(function(b64, name) {{
    try {{
        const bin = atob(b64);
        const arr = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
        const file = new File([arr], name, {{ type: 'image/png' }});
        const dt = new DataTransfer();
        dt.items.add(file);

        // Try direct file input first (ChatGPT / Claude / Gemini)
        const fileInput = document.querySelector('input[type=""file""]');
        if (fileInput) {{
            fileInput.files = dt.files;
            fileInput.dispatchEvent(new Event('input', {{ bubbles: true }}));
            fileInput.dispatchEvent(new Event('change', {{ bubbles: true }}));
        }}

        // Also dispatch paste event on active/composer element
        const target = document.querySelector('textarea, [contenteditable=""true""], #prompt-textarea') || document.activeElement || document.body;
        if (target && target.focus) target.focus();
        const pasteEvt = new ClipboardEvent('paste', {{ bubbles: true, cancelable: true, clipboardData: dt }});
        target.dispatchEvent(pasteEvt);
    }} catch (err) {{ console.error('Send to AI failed:', err); }}
}})('{base64}', {fileNameJson});";

            await targetWebView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex) { Debug.WriteLine($"SendScreenshotToAi failed: {ex.Message}"); }
    }

    private void DeleteScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is Screenshot s)
        {
            Screenshots.Remove(s);
            try { if (File.Exists(s.FilePath)) File.Delete(s.FilePath); } catch { }
        }
    }

    private static void Drag_GiveFeedback(object sender, System.Windows.GiveFeedbackEventArgs e)
    {
        e.UseDefaultCursors = false;
        Mouse.SetCursor(System.Windows.Input.Cursors.Arrow);
        e.Handled = true;
    }

    private void Screenshot_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && sender is System.Windows.Controls.Image image &&
            image.DataContext is Screenshot screenshot && File.Exists(screenshot.FilePath))
        {
            image.GiveFeedback += Drag_GiveFeedback;
            try
            {
                var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { screenshot.FilePath });
                DragDrop.DoDragDrop(image, data, System.Windows.DragDropEffects.Copy);
            }
            finally
            {
                image.GiveFeedback -= Drag_GiveFeedback;
            }
        }
    }

    #endregion

    #region Tabs & WebView2

    private WebView2CompositionControl? GetCurrentWebView()
        => BrowserTabs.SelectedItem is TabItem tab ? tab.Content as WebView2CompositionControl : null;

    private async void AddNewBrowserTab(string url)
    {
        var newTab = new TabItem();
        var headerPanel = new Grid();
        headerPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var closeButton = new System.Windows.Controls.Button
        {
            Content = "x",
            Tag = newTab,
            Margin = new Thickness(5, 0, 0, 0),
            Padding = new Thickness(4, 0, 4, 0),
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            Width = 15,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            Style = (Style)FindResource("TabCloseButtonStyle")
        };
        closeButton.Click += CloseTabOnHeader_Click;
        Grid.SetColumn(closeButton, 2);

        var faviconContainer = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        var iconBackground = new Border { Background = System.Windows.Media.Brushes.White, CornerRadius = new CornerRadius(3), Visibility = Visibility.Collapsed };
        var faviconImage = new System.Windows.Controls.Image();
        iconBackground.Child = faviconImage;

        var tabSpinner = new System.Windows.Controls.Image
        {
            Source = new BitmapImage(new Uri("./loading.png", UriKind.Relative)),
            Style = (Style)FindResource("LoadingSpinnerStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Visibility = Visibility.Visible
        };

        faviconContainer.Children.Add(iconBackground);
        faviconContainer.Children.Add(tabSpinner);
        Grid.SetColumn(faviconContainer, 0);

        var titleTextBlock = new TextBlock
        {
            Text = "Loading...",
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextPrimary");
        Grid.SetColumn(titleTextBlock, 1);

        headerPanel.Children.Add(faviconContainer);
        headerPanel.Children.Add(titleTextBlock);
        headerPanel.Children.Add(closeButton);
        newTab.Header = headerPanel;

        var webView = new WebView2CompositionControl();
        newTab.Content = webView;
        _tabLoadingStates[webView] = true;

        BrowserTabs.Items.Add(newTab);
        BrowserTabs.SelectedItem = newTab;

        var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
        await webView.EnsureCoreWebView2Async(env);

        try { WebViewDropForwarder.Attach(webView); } catch (Exception ex) { Debug.WriteLine($"Drop forwarder: {ex.Message}"); }

        webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        webView.CoreWebView2.Settings.AreDevToolsEnabled = _enableDevTools;
        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = _enableContextMenus;
        webView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        webView.CoreWebView2.IsMuted = true; // Always silent (sound feature removed)

        await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
            "(function(){const s=document.createElement('style');s.textContent='* { cursor: default !important; }';requestAnimationFrame(()=>{if(document.head)document.head.appendChild(s);});})();");
        await InjectTooltipSuppressionScript(webView.CoreWebView2);

        webView.CoreWebView2.NewWindowRequested += (_, args) => { args.Handled = true; AddNewBrowserTab(args.Uri); };
        webView.CoreWebView2.HistoryChanged += (_, _) => Dispatcher.Invoke(UpdateNavButtonState);
        webView.CoreWebView2.SourceChanged += CoreWebView2_SourceChanged;
        webView.CoreWebView2.DocumentTitleChanged += (_, _) => Dispatcher.Invoke(() => titleTextBlock.Text = webView.CoreWebView2.DocumentTitle);

        webView.CoreWebView2.NavigationStarting += (_, _) =>
        {
            _tabLoadingStates[webView] = true;
            if (GetCurrentWebView() == webView) UpdateSpinnerState(true);
            Dispatcher.Invoke(() => { tabSpinner.Visibility = Visibility.Visible; iconBackground.Visibility = Visibility.Collapsed; faviconImage.Source = null; });
        };
        webView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            _tabLoadingStates[webView] = false;
            if (GetCurrentWebView() == webView) UpdateSpinnerState(false);
            Dispatcher.Invoke(() => FetchTabFavicon(webView, faviconImage, iconBackground, tabSpinner));
        };

        webView.Source = new Uri(url);
        _addressBar?.Focus();
    }

    private static void FetchTabFavicon(WebView2CompositionControl webView, System.Windows.Controls.Image faviconImage, Border iconBg, System.Windows.Controls.Image spinner)
    {
        try
        {
            if (webView.CoreWebView2 != null && Uri.TryCreate(webView.CoreWebView2.Source, UriKind.Absolute, out var uri) &&
                !string.IsNullOrEmpty(uri.Host) && uri.Host != "about:blank")
            {
                var bitmap = new BitmapImage();
                bitmap.DownloadCompleted += (_, _) => { bitmap.Freeze(); faviconImage.Source = bitmap; iconBg.Visibility = Visibility.Visible; spinner.Visibility = Visibility.Collapsed; };
                bitmap.DownloadFailed += (_, _) => { faviconImage.Source = null; iconBg.Visibility = Visibility.Collapsed; spinner.Visibility = Visibility.Collapsed; };
                bitmap.BeginInit();
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bitmap.CacheOption = BitmapCacheOption.OnDemand;
                bitmap.UriSource = new Uri($"https://www.google.com/s2/favicons?domain={uri.Host}&sz=16");
                bitmap.EndInit();
                return;
            }
        }
        catch { }

        faviconImage.Source = null;
        iconBg.Visibility = Visibility.Collapsed;
        spinner.Visibility = Visibility.Collapsed;
    }

    private static async Task InjectTooltipSuppressionScript(CoreWebView2 core)
    {
        const string script = @"
(function(){
    'use strict';
    const style = document.createElement('style');
    style.textContent = '.tooltip,.ui-tooltip,[data-bs-toggle=""tooltip""],[role=""tooltip""],[class*=""tooltip""],[id*=""tooltip""],[class*=""tippy-box""],[data-tippy-root],tp-yt-paper-tooltip,.ytp-tooltip{display:none!important;visibility:hidden!important;opacity:0!important;pointer-events:none!important;}';
    requestAnimationFrame(()=>{if(document.head)document.head.appendChild(style);});
    const strip = el => { if(el.hasAttribute && el.hasAttribute('title') && el.getAttribute('title').trim()!==''){ el.setAttribute('data-hidden-title', el.getAttribute('title')); el.removeAttribute('title'); } };
    const init = () => document.querySelectorAll('[title]').forEach(strip);
    const obs = new MutationObserver(list => {
        for(const m of list){
            if(m.type==='childList'){ m.addedNodes.forEach(n=>{ if(n.nodeType===1){ strip(n); n.querySelectorAll && n.querySelectorAll('[title]').forEach(strip); } }); }
            else if(m.type==='attributes' && m.attributeName==='title'){ strip(m.target); }
        }
    });
    const start = () => { if(document.body){ init(); obs.observe(document.body,{childList:true,subtree:true,attributes:true,attributeFilter:['title']}); } };
    if(document.readyState==='loading') document.addEventListener('DOMContentLoaded', start); else start();
})();";
        await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
    }

    private void Navigate(string address)
    {
        var webView = GetCurrentWebView();
        if (webView?.CoreWebView2 == null || string.IsNullOrWhiteSpace(address)) return;

        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            webView.CoreWebView2.Navigate(address);
        else if (!address.Contains(' ') && address.Contains('.'))
            webView.CoreWebView2.Navigate("https://" + address);
        else
            webView.CoreWebView2.Navigate($"https://www.google.com/search?q={HttpUtility.UrlEncode(address)}");
    }

    private void UpdateNavButtonState()
    {
        var webView = GetCurrentWebView();
        if (_backButton != null) _backButton.IsEnabled = webView?.CanGoBack ?? false;
        if (_forwardButton != null) _forwardButton.IsEnabled = webView?.CanGoForward ?? false;
    }

    private void UpdateSpinnerState(bool isLoading)
    {
        Dispatcher.Invoke(() =>
        {
            if (_loadingSpinner != null) _loadingSpinner.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
            if (_refreshButton != null) _refreshButton.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        });
    }

    private static string GetSimplifiedUrl(Uri? uri)
    {
        if (uri == null) return string.Empty;
        string host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    private void CoreWebView2_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        var webView = GetCurrentWebView();
        if (webView?.Source != null && _addressBar != null)
            Dispatcher.Invoke(() => { if (!_addressBar.IsKeyboardFocusWithin) _addressBar.Text = GetSimplifiedUrl(webView.Source); });
    }

    private void AddressBar_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _addressBar != null)
        {
            _addressBarHasIntendedChanges = true;
            Navigate(_addressBar.Text);
            GetCurrentWebView()?.Focus();
        }
    }

    private void AddressBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb && !tb.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            tb.Focus();
        }
    }

    private void AddressBar_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb)
        {
            var webView = GetCurrentWebView();
            if (webView?.Source != null) tb.Text = webView.Source.ToString();
            tb.SelectAll();
            _addressBarHasIntendedChanges = false;
        }
    }

    private void AddressBar_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_addressBarHasIntendedChanges && _addressBar != null)
        {
            var webView = GetCurrentWebView();
            if (webView?.Source != null) _addressBar.Text = GetSimplifiedUrl(webView.Source);
        }
    }

    private void BrowserTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source is not System.Windows.Controls.TabControl) return;
        UpdateNavButtonState();
        var webView = GetCurrentWebView();
        if (webView != null)
        {
            if (_addressBar != null && webView.Source != null && !_addressBar.IsKeyboardFocusWithin)
                _addressBar.Text = GetSimplifiedUrl(webView.Source);
            _tabLoadingStates.TryGetValue(webView, out bool loading);
            UpdateSpinnerState(loading);
        }
        else
        {
            if (_addressBar != null) _addressBar.Text = string.Empty;
            UpdateSpinnerState(false);
        }
    }

    private async void CloseTabOnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is TabItem tab)
        {
            if (BrowserTabs.Items.Count == 1)
            {
                if (await ShowConfirmationDialog("Confirm Exit", "This is the last tab. Are you sure you want to exit?"))
                    System.Windows.Application.Current.Shutdown();
            }
            else
            {
                CloseTab(tab);
            }
        }
    }

    private void CloseTab(TabItem tabItem)
    {
        if (tabItem.Content is WebView2CompositionControl webView)
        {
            _tabLoadingStates.Remove(webView);
            if (webView.CoreWebView2 != null)
                webView.CoreWebView2.SourceChanged -= CoreWebView2_SourceChanged;
            webView.Dispose();
        }
        BrowserTabs.Items.Remove(tabItem);
    }

    private void TabItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var tabItem = FindAncestor<TabItem>((DependencyObject)e.OriginalSource);
        if (tabItem == null) return;
        _draggedTab = tabItem;
        _dragStartPoint = e.GetPosition(this);
    }

    private void TabItem_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_draggedTab == null || e.LeftButton != MouseButtonState.Pressed) { _draggedTab = null; return; }
        Vector diff = _dragStartPoint - e.GetPosition(this);
        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            var tab = _draggedTab;
            _draggedTab = null;
            tab.GiveFeedback += Drag_GiveFeedback;
            try { IsTabDragging = true; DragDrop.DoDragDrop(tab, tab, System.Windows.DragDropEffects.Move); }
            finally { IsTabDragging = false; tab.GiveFeedback -= Drag_GiveFeedback; }
        }
    }

    private void TabItem_Drop(object sender, System.Windows.DragEventArgs e)
    {
        var dragged = e.Data.GetData(typeof(TabItem)) as TabItem;
        var target = FindAncestor<TabItem>((DependencyObject)e.OriginalSource);
        if (dragged == null || target == null || dragged == target) return;
        int src = BrowserTabs.Items.IndexOf(dragged);
        int dst = BrowserTabs.Items.IndexOf(target);
        if (src < 0 || dst < 0) return;
        BrowserTabs.Items.RemoveAt(src);
        BrowserTabs.Items.Insert(dst, dragged);
        BrowserTabs.SelectedItem = dragged;
    }

    private void HeaderPanel_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetData(typeof(TabItem)) is TabItem ? System.Windows.DragDropEffects.Move : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void HeaderPanel_Drop(object sender, System.Windows.DragEventArgs e)
    {
        var dragged = e.Data.GetData(typeof(TabItem)) as TabItem;
        if (dragged == null) return;
        if (FindAncestor<TabItem>((DependencyObject)e.OriginalSource) == null)
        {
            int src = BrowserTabs.Items.IndexOf(dragged);
            if (src < 0) return;
            BrowserTabs.Items.RemoveAt(src);
            BrowserTabs.Items.Add(dragged);
            BrowserTabs.SelectedItem = dragged;
        }
    }

    private async void ShortcutsButton_Click(object sender, RoutedEventArgs e)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "RAVEX Shortcuts", Owner = this, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 500, SizeToContent = SizeToContent.Height
        };
        dialog.SourceInitialized += Dialog_SourceInitialized;

        var border = new Border { Style = (Style)FindResource("DialogBorderStyle"), Padding = new Thickness(22, 18, 22, 20) };
        var parentGrid = new Grid();
        border.Child = parentGrid;

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "CUSTOMIZABLE SHORTCUTS", Foreground = System.Windows.Media.Brushes.LimeGreen, FontFamily = new System.Windows.Media.FontFamily("Bahnschrift"), FontSize = 14, FontWeight = FontWeights.Bold });
        stack.Children.Add(new TextBlock { Text = "Click any shortcut button below, then press your new key combo.", Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 10) });

        var statusText = new TextBlock { Text = "", Foreground = System.Windows.Media.Brushes.LimeGreen, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) };
        var keyButtons = new List<(System.Windows.Controls.Button btn, Func<HotkeyBinding> getter)>();
        System.Windows.Controls.Button? activeCaptureBtn = null;
        Action<HotkeyBinding>? activeSetter = null;

        void RefreshButtons()
        {
            foreach (var (b, g) in keyButtons)
            {
                b.Content = g().ToDisplayString();
                b.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x32, 0xCD, 0x32));
                b.Foreground = System.Windows.Media.Brushes.LimeGreen;
            }
        }

        void AddSection(string title)
        {
            stack.Children.Add(new TextBlock { Text = title, Foreground = System.Windows.Media.Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4) });
        }

        void AddEditableShortcut(string label, Func<HotkeyBinding> getter, Action<HotkeyBinding> setter)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(185) });

            var descText = new TextBlock { Text = label, Style = (Style)FindResource("DialogTextStyle"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var btn = new System.Windows.Controls.Button
            {
                Content = getter().ToDisplayString(),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 11.5,
                Padding = new Thickness(10, 4, 10, 4),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x28, 0x23)),
                Foreground = System.Windows.Media.Brushes.LimeGreen,
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x32, 0xCD, 0x32)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                RefreshButtons();
                activeCaptureBtn = btn;
                activeSetter = setter;
                _isCapturingHotkey = true;
                btn.Content = "Press keys...";
                btn.BorderBrush = System.Windows.Media.Brushes.Orange;
                btn.Foreground = System.Windows.Media.Brushes.Orange;
                statusText.Foreground = System.Windows.Media.Brushes.Orange;
                statusText.Text = $"Recording shortcut for '{label}' — press a modifier + key (Esc to cancel).";
            };
            keyButtons.Add((btn, getter));
            Grid.SetColumn(descText, 0);
            Grid.SetColumn(btn, 1);
            row.Children.Add(descText);
            row.Children.Add(btn);
            stack.Children.Add(row);
        }

        void AddReadOnly(string keys, string label)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(185) });
            var descText = new TextBlock { Text = label, Style = (Style)FindResource("DialogTextStyle"), FontSize = 11.5 };
            var keyText = new TextBlock { Text = keys, Foreground = System.Windows.Media.Brushes.DarkGray, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            Grid.SetColumn(descText, 0); Grid.SetColumn(keyText, 1);
            row.Children.Add(descText); row.Children.Add(keyText);
            stack.Children.Add(row);
        }

        AddSection("GLOBAL HOTKEYS (CLICK TO CUSTOMIZE)");
        AddEditableShortcut("Hide / Show RAVEX completely", () => _hideHotkey, h => _hideHotkey = h);
        AddEditableShortcut("Capture screenshot to tray", () => _screenshotHotkey, h => _screenshotHotkey = h);
        AddEditableShortcut("Auto-type copied clipboard text", () => _autoTypeHotkey, h => _autoTypeHotkey = h);
        AddEditableShortcut("Move overlay Up", () => _moveUpHotkey, h => _moveUpHotkey = h);
        AddEditableShortcut("Move overlay Left", () => _moveLeftHotkey, h => _moveLeftHotkey = h);
        AddEditableShortcut("Move overlay Down", () => _moveDownHotkey, h => _moveDownHotkey = h);
        AddEditableShortcut("Move overlay Right", () => _moveRightHotkey, h => _moveRightHotkey = h);

        AddSection("IN-APP & MOUSE");
        AddReadOnly("Ctrl + T / W / L / R", "New tab / Close / Address bar / Reload");
        AddReadOnly("Drag any edge or corner", "Freely resize RAVEX");
        AddReadOnly("Right-click bookmark", "Edit or delete bookmark");

        stack.Children.Add(statusText);

        var footer = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var resetBtn = new System.Windows.Controls.Button { Content = "Reset Defaults", Style = (Style)FindResource("DialogButtonStyle"), Margin = new Thickness(0, 0, 10, 0) };
        resetBtn.Click += (_, _) =>
        {
            _hideHotkey = new(MOD_SHIFT | MOD_ALT, 0x43);
            _screenshotHotkey = new(MOD_SHIFT | MOD_ALT, 0x5A);
            _moveUpHotkey = new(MOD_SHIFT | MOD_ALT, 0x57);
            _moveLeftHotkey = new(MOD_SHIFT | MOD_ALT, 0x41);
            _moveDownHotkey = new(MOD_SHIFT | MOD_ALT, 0x53);
            _moveRightHotkey = new(MOD_SHIFT | MOD_ALT, 0x44);
            _autoTypeHotkey = new(MOD_SHIFT | MOD_ALT, 0x56);
            _isCapturingHotkey = false;
            activeCaptureBtn = null;
            activeSetter = null;
            RefreshButtons();
            SaveSettings();
            statusText.Foreground = System.Windows.Media.Brushes.LimeGreen;
            statusText.Text = "Shortcuts reset to defaults and saved.";
        };
        var doneBtn = new System.Windows.Controls.Button { Content = "Done", Style = (Style)FindResource("DialogButtonStyle"), Width = 85 };
        doneBtn.Click += (_, _) => dialog.Close();
        footer.Children.Add(resetBtn);
        footer.Children.Add(doneBtn);
        stack.Children.Add(footer);

        dialog.PreviewKeyDown += (_, ke) =>
        {
            if (!_isCapturingHotkey || activeCaptureBtn == null || activeSetter == null) return;
            ke.Handled = true;
            var key = ke.Key == Key.System ? ke.SystemKey : ke.Key;
            if (key == Key.Escape)
            {
                _isCapturingHotkey = false; activeCaptureBtn = null; activeSetter = null;
                RefreshButtons(); statusText.Text = "Cancelled.";
                return;
            }
            // Ignore lone modifier presses
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;

            uint mods = 0;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= MOD_CONTROL;
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= MOD_ALT;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= MOD_SHIFT;
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= MOD_WIN;

            var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            var newBinding = new HotkeyBinding(mods, vk);
            activeSetter(newBinding);
            _isCapturingHotkey = false; activeCaptureBtn = null; activeSetter = null;
            RefreshButtons();
            SaveSettings();
            if (_toggleScreenshotsButton != null)
                _toggleScreenshotsButton.ToolTip = $"Toggle Screenshots Tray ({_screenshotHotkey.ToDisplayString()})";
            statusText.Foreground = System.Windows.Media.Brushes.LimeGreen;
            statusText.Text = $"Saved: {newBinding.ToDisplayString()}";
        };

        var closeTop = new System.Windows.Controls.Button { Content = "✕", Style = (Style)FindResource("DialogCloseButtonStyle"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -18, -22, 0) };
        closeTop.Click += (_, _) => dialog.Close();

        parentGrid.Children.Add(stack);
        parentGrid.Children.Add(closeTop);
        dialog.Content = border;

        var wv = GetCurrentWebView();
        if (wv != null) wv.Visibility = Visibility.Collapsed;
        if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Visible;
        dialog.Closed += (_, _) =>
        {
            _isCapturingHotkey = false;
            _modalOverlay.Visibility = Visibility.Collapsed;
            if (wv != null) wv.Visibility = Visibility.Visible;
            if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Collapsed;
            tcs.TrySetResult(true);
        };

        _modalOverlay.Visibility = Visibility.Visible;
        dialog.Show();
        await tcs.Task;
    }

    #endregion

    #region Settings, Theme, Dialogs & License Info

    private void LoadSettings()
    {
        if (!File.Exists(_settingsFilePath)) return;
        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsFilePath));
            if (s == null) return;
            if (s.Width > 200) Width = s.Width;
            if (s.Height > 200) Height = s.Height;
            _restoreTabsOnStartup = s.RestoreTabsOnStartup;
            _minimizeOnFocusLoss = s.MinimizeOnFocusLoss;
            _isDarkMode = !string.Equals(s.Theme, "Light", StringComparison.OrdinalIgnoreCase);
            if (s.Opacity >= 0.04 && s.Opacity <= 1.0) _overlayOpacity = s.Opacity;
            _enableDevTools = s.EnableDevTools;
            _enableContextMenus = s.EnableContextMenus;
            if (s.HideHotkey != null) _hideHotkey = s.HideHotkey;
            if (s.ScreenshotHotkey != null) _screenshotHotkey = s.ScreenshotHotkey;
            if (s.MoveUpHotkey != null) _moveUpHotkey = s.MoveUpHotkey;
            if (s.MoveLeftHotkey != null) _moveLeftHotkey = s.MoveLeftHotkey;
            if (s.MoveDownHotkey != null) _moveDownHotkey = s.MoveDownHotkey;
            if (s.MoveRightHotkey != null) _moveRightHotkey = s.MoveRightHotkey;
            if (s.AutoTypeHotkey != null) _autoTypeHotkey = s.AutoTypeHotkey;
        }
        catch (Exception ex) { Debug.WriteLine($"Could not load settings: {ex.Message}"); }
    }

    private void SaveSettings()
    {
        try
        {
            var s = new AppSettings
            {
                Width = Width,
                Height = Height,
                RestoreTabsOnStartup = _restoreTabsOnStartup,
                MinimizeOnFocusLoss = _minimizeOnFocusLoss,
                Theme = _isDarkMode ? "Dark" : "Light",
                Opacity = _overlayOpacity,
                EnableDevTools = _enableDevTools,
                EnableContextMenus = _enableContextMenus,
                HideHotkey = _hideHotkey,
                ScreenshotHotkey = _screenshotHotkey,
                MoveUpHotkey = _moveUpHotkey,
                MoveLeftHotkey = _moveLeftHotkey,
                MoveDownHotkey = _moveDownHotkey,
                MoveRightHotkey = _moveRightHotkey,
                AutoTypeHotkey = _autoTypeHotkey
            };
            File.WriteAllText(_settingsFilePath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            if (_restoreTabsOnStartup) SaveTabs();
            else if (File.Exists(_tabsFilePath)) File.Delete(_tabsFilePath);
        }
        catch (Exception ex) { Debug.WriteLine($"Could not save settings: {ex.Message}"); }
    }

    private bool RestoreTabsIfEnabled()
    {
        if (!_restoreTabsOnStartup || !File.Exists(_tabsFilePath)) return false;
        try
        {
            var urls = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_tabsFilePath));
            if (urls is { Count: > 0 })
            {
                BrowserTabs.Items.Clear();
                foreach (var url in urls) AddNewBrowserTab(url);
                return true;
            }
        }
        catch (Exception ex) { Debug.WriteLine($"Error loading tabs: {ex.Message}"); }
        return false;
    }

    private void SaveTabs()
    {
        try
        {
            var urls = new List<string>();
            foreach (TabItem item in BrowserTabs.Items)
            {
                if (item.Content is WebView2CompositionControl wv && wv.Source != null)
                    urls.Add(wv.Source.ToString());
            }
            if (urls.Count > 0)
                File.WriteAllText(_tabsFilePath, JsonSerializer.Serialize(urls, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Debug.WriteLine($"Could not save tabs: {ex.Message}"); }
    }

    private void ApplyTheme(bool dark)
    {
        _isDarkMode = dark;
        var res = System.Windows.Application.Current?.Resources ?? Resources;
        void Set(string k, string hex) => res[k] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        if (dark)
        {
            Set("Theme.AppBackground", "#FF0E1110"); Set("Theme.AppBorder", "#FF2A3630");
            Set("Theme.Surface", "#FF141917"); Set("Theme.SurfaceAlt", "#FF1C2320");
            Set("Theme.SurfaceHover", "#FF25302B"); Set("Theme.SurfacePressed", "#FF2E3B35");
            Set("Theme.DialogBackground", "#FF131816"); Set("Theme.Input", "#FF1B221E");
            Set("Theme.Border", "#FF26322C"); Set("Theme.ScrollTrack", "#FF1C2320");
            Set("Theme.ScrollThumb", "#FF43564C"); Set("Theme.TextPrimary", "#FFEEF3F0");
            Set("Theme.TextSecondary", "#FFC9D6CF"); Set("Theme.TextMuted", "#FF86998F");
            Set("Theme.TabSelectedBg", "#FF1C2D20"); Set("Theme.TabSelectedBorder", "#FF32CD32");
            Set("Theme.TabHover", "#FF1F2B24");
        }
        else
        {
            Set("Theme.AppBackground", "#FFF2F2F2"); Set("Theme.AppBorder", "#FFB8B8B8");
            Set("Theme.Surface", "#FFFFFFFF"); Set("Theme.SurfaceAlt", "#FFEAEAEA");
            Set("Theme.SurfaceHover", "#FFDADADA"); Set("Theme.SurfacePressed", "#FFCBCBCB");
            Set("Theme.DialogBackground", "#FFFAFAFA"); Set("Theme.Input", "#FFFFFFFF");
            Set("Theme.Border", "#FFC8C8C8"); Set("Theme.ScrollTrack", "#FFDCDCDC");
            Set("Theme.ScrollThumb", "#FF9E9E9E"); Set("Theme.TextPrimary", "#FF1A1A1A");
            Set("Theme.TextSecondary", "#FF2B2B2B"); Set("Theme.TextMuted", "#FF6E6E6E");
            Set("Theme.TabSelectedBg", "#FFD7F0D7"); Set("Theme.TabSelectedBorder", "#FF7FB97F");
            Set("Theme.TabHover", "#FFE6F4E6");
        }
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = "Settings", Owner = this, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 540, SizeToContent = SizeToContent.Height
        };
        dialog.SourceInitialized += Dialog_SourceInitialized;

        var mainBorder = new Border { Style = (Style)FindResource("DialogBorderStyle"), Padding = new Thickness(20) };
        dialog.Content = mainBorder;
        var parentGrid = new Grid();
        mainBorder.Child = parentGrid;

        var grid = new Grid { Margin = new Thickness(10, 22, 10, 10) };
        for (int i = 0; i < 12; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        void AddRow(int row, string label, UIElement control)
        {
            var lbl = new System.Windows.Controls.Label { Content = label, Style = (Style)FindResource("DialogLabelStyle") };
            Grid.SetRow(lbl, row); Grid.SetColumn(lbl, 0);
            Grid.SetRow(control, row); Grid.SetColumn(control, 1);
            grid.Children.Add(lbl); grid.Children.Add(control);
        }

        double aspect = Width / Height;
        bool updating = false;
        var lockRatio = new System.Windows.Controls.CheckBox { Content = "Lock Aspect Ratio (or drag any window edge to resize)", IsChecked = false, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };

        var wVal = new System.Windows.Controls.TextBox { Text = Width.ToString("F0"), Width = 50, IsReadOnly = true, Style = (Style)FindResource("DialogTextBoxStyle"), TextAlignment = TextAlignment.Center };
        var wSlider = new Slider { Minimum = 200, Maximum = SystemParameters.PrimaryScreenWidth, Value = Width, Margin = new Thickness(5), VerticalAlignment = VerticalAlignment.Center };
        var wPanel = new DockPanel(); DockPanel.SetDock(wVal, Dock.Right); wPanel.Children.Add(wVal); wPanel.Children.Add(wSlider);

        var hVal = new System.Windows.Controls.TextBox { Text = Height.ToString("F0"), Width = 50, IsReadOnly = true, Style = (Style)FindResource("DialogTextBoxStyle"), TextAlignment = TextAlignment.Center };
        var hSlider = new Slider { Minimum = 200, Maximum = SystemParameters.PrimaryScreenHeight, Value = Height, Margin = new Thickness(5), VerticalAlignment = VerticalAlignment.Center };
        var hPanel = new DockPanel(); DockPanel.SetDock(hVal, Dock.Right); hPanel.Children.Add(hVal); hPanel.Children.Add(hSlider);

        lockRatio.Checked += (_, _) => aspect = wSlider.Value / hSlider.Value;
        wSlider.ValueChanged += (_, args) => { if (updating) return; wVal.Text = args.NewValue.ToString("F0"); Width = args.NewValue; if (lockRatio.IsChecked == true) { updating = true; double nh = args.NewValue / aspect; if (nh >= 200 && nh <= hSlider.Maximum) { hSlider.Value = nh; hVal.Text = nh.ToString("F0"); Height = nh; } updating = false; } SaveSettings(); };
        hSlider.ValueChanged += (_, args) => { if (updating) return; hVal.Text = args.NewValue.ToString("F0"); Height = args.NewValue; if (lockRatio.IsChecked == true) { updating = true; double nw = args.NewValue * aspect; if (nw >= 200 && nw <= wSlider.Maximum) { wSlider.Value = nw; wVal.Text = nw.ToString("F0"); Width = nw; } updating = false; } SaveSettings(); };

        var opVal = new System.Windows.Controls.TextBox { Text = $"{(int)(_overlayOpacity * 100)}%", Width = 50, IsReadOnly = true, Style = (Style)FindResource("DialogTextBoxStyle"), TextAlignment = TextAlignment.Center };
        var opSlider = new Slider { Minimum = 0.04, Maximum = 1.0, Value = _overlayOpacity, Margin = new Thickness(5), VerticalAlignment = VerticalAlignment.Center };
        var opPanel = new DockPanel(); DockPanel.SetDock(opVal, Dock.Right); opPanel.Children.Add(opVal); opPanel.Children.Add(opSlider);
        opSlider.ValueChanged += (_, args) => { opVal.Text = $"{(int)(args.NewValue * 100)}%"; ApplyOverlayOpacity(args.NewValue); SaveSettings(); };

        var restoreCb = new System.Windows.Controls.CheckBox { Content = "Restore tabs on startup", IsChecked = _restoreTabsOnStartup, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };
        restoreCb.Click += (_, _) => { _restoreTabsOnStartup = restoreCb.IsChecked ?? false; SaveSettings(); };

        var minLossCb = new System.Windows.Controls.CheckBox { Content = "Minimize on focus loss", IsChecked = _minimizeOnFocusLoss, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };
        minLossCb.Click += (_, _) => { _minimizeOnFocusLoss = minLossCb.IsChecked ?? false; SaveSettings(); };

        var darkCb = new System.Windows.Controls.CheckBox { Content = "Dark Mode", IsChecked = _isDarkMode, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };
        darkCb.Click += (_, _) => { ApplyTheme(darkCb.IsChecked ?? true); SaveSettings(); };

        var devToolsCb = new System.Windows.Controls.CheckBox { Content = "Enable DevTools (new tabs)", IsChecked = _enableDevTools, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };
        devToolsCb.Click += (_, _) => { _enableDevTools = devToolsCb.IsChecked ?? false; SaveSettings(); };

        var ctxCb = new System.Windows.Controls.CheckBox { Content = "Enable Browser Context Menus (new tabs)", IsChecked = _enableContextMenus, Margin = new Thickness(5), Style = (Style)FindResource("DialogCheckBoxStyle") };
        ctxCb.Click += (_, _) => { _enableContextMenus = ctxCb.IsChecked ?? false; SaveSettings(); };

        AddRow(0, "Overlay Width:", wPanel);
        AddRow(1, "Overlay Height:", hPanel);
        AddRow(2, "", lockRatio);
        AddRow(3, "Overlay Opacity:", opPanel);
        AddRow(4, "Hotkeys:", new TextBlock { Text = "Move: Shift+Alt+WASD | Hide: Shift+Alt+C | Shot: Shift+Alt+Z", Style = (Style)FindResource("DialogTextStyle"), FontSize = 11, Margin = new Thickness(5) });
        AddRow(5, "Startup:", restoreCb);
        AddRow(6, "Behavior:", minLossCb);
        AddRow(7, "Theme:", darkCb);
        AddRow(8, "DevTools:", devToolsCb);
        AddRow(9, "Context Menus:", ctxCb);

        // License info box
        var licBox = new Border { Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x28, 0x28, 0x28)), CornerRadius = new CornerRadius(6), Padding = new Thickness(10), Margin = new Thickness(0, 10, 0, 0) };
        var licStack = new StackPanel();
        licStack.Children.Add(new TextBlock { Text = $"License: {LicenseManager.MaskCode(_activeCode)}  |  Label: {(_licenseInfo.Label == "" ? "—" : _licenseInfo.Label)}", Foreground = System.Windows.Media.Brushes.LimeGreen, FontSize = 11, FontFamily = new System.Windows.Media.FontFamily("Consolas") });
        licStack.Children.Add(new TextBlock { Text = $"Device: {_licenseManager.DeviceName} ({_licenseManager.DeviceId[..12]}...)  |  IP Lock: {(_licenseInfo.LockIp ? "ON" : "OFF")}", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 3, 0, 0) });
        licStack.Children.Add(new TextBlock { Text = $"Bound IP: {(_licenseInfo.BoundIp == "" ? "Server-tracked" : _licenseInfo.BoundIp)}  |  Current IP: {_licenseInfo.CurrentIp}", Foreground = System.Windows.Media.Brushes.DarkGray, FontSize = 11, Margin = new Thickness(0, 2, 0, 6) });
        var signOutBtn = new System.Windows.Controls.Button { Content = "Clear Local Code & Exit", Style = (Style)FindResource("DialogButtonStyle"), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4), FontSize = 11 };
        signOutBtn.Click += (_, _) => { _licenseManager.ClearLocalLicense(); dialog.Close(); System.Windows.Application.Current.Shutdown(); };
        licStack.Children.Add(signOutBtn);
        licBox.Child = licStack;
        Grid.SetRow(licBox, 10); Grid.SetColumnSpan(licBox, 2);
        grid.Children.Add(licBox);

        var closeBtn = new System.Windows.Controls.Button { Content = "✕", Style = (Style)FindResource("DialogCloseButtonStyle"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -20, -20, 0), IsCancel = true };
        closeBtn.Click += (_, _) => dialog.Close();
        parentGrid.Children.Add(grid);
        parentGrid.Children.Add(closeBtn);

        var wv = GetCurrentWebView();
        if (wv != null) wv.Visibility = Visibility.Collapsed;
        if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Visible;
        dialog.Closed += (_, _) =>
        {
            _modalOverlay.Visibility = Visibility.Collapsed;
            if (wv != null) wv.Visibility = Visibility.Visible;
            if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Collapsed;
            tcs.TrySetResult(true);
        };

        _modalOverlay.Visibility = Visibility.Visible;
        dialog.Show();
        await tcs.Task;
    }

    private Task<bool> ShowConfirmationDialog(string title, string message)
    {
        var tcs = new TaskCompletionSource<bool>();
        var dialog = new Window
        {
            Title = title, Owner = this, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 400, SizeToContent = SizeToContent.Height
        };
        dialog.SourceInitialized += Dialog_SourceInitialized;

        var border = new Border { Style = (Style)FindResource("DialogBorderStyle"), Padding = new Thickness(20) };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = message, Style = (Style)FindResource("DialogTextStyle"), TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 6, 0, 16) });
        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var yes = new System.Windows.Controls.Button { Content = "Yes", Style = (Style)FindResource("DialogButtonStyle"), Width = 80, Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
        var no = new System.Windows.Controls.Button { Content = "No", Style = (Style)FindResource("DialogButtonStyle"), Width = 80, IsCancel = true };
        yes.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        no.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        btns.Children.Add(yes); btns.Children.Add(no);
        stack.Children.Add(btns);
        border.Child = stack;
        dialog.Content = border;

        var wv = GetCurrentWebView();
        if (wv != null) wv.Visibility = Visibility.Collapsed;
        if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Visible;
        dialog.Closed += (_, _) =>
        {
            _modalOverlay.Visibility = Visibility.Collapsed;
            if (wv != null) wv.Visibility = Visibility.Visible;
            if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Collapsed;
            tcs.TrySetResult(false);
        };

        _modalOverlay.Visibility = Visibility.Visible;
        dialog.Show();
        return tcs.Task;
    }

    private async void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        if (await ShowConfirmationDialog("Confirm Exit", "Are you sure you want to exit?"))
            System.Windows.Application.Current.Shutdown();
    }

    #endregion

    #region Bookmarks

    private void LoadBookmarks()
    {
        if (!File.Exists(_bookmarksFilePath)) return;
        try
        {
            var list = JsonSerializer.Deserialize<ObservableCollection<Bookmark>>(File.ReadAllText(_bookmarksFilePath));
            if (list == null) return;
            Bookmarks = list;
            foreach (var b in Bookmarks) UpdateFavicon(b);
        }
        catch (Exception ex) { Debug.WriteLine($"Could not load bookmarks: {ex.Message}"); }
    }

    private void SaveBookmarks()
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true, IgnoreReadOnlyProperties = true };
            File.WriteAllText(_bookmarksFilePath, JsonSerializer.Serialize(Bookmarks, opts));
        }
        catch (Exception ex) { Debug.WriteLine($"Could not save bookmarks: {ex.Message}"); }
    }

    private Task<(bool ok, string name, string url)> ShowBookmarkDialog(string defaultName = "", string defaultUrl = "")
    {
        var tcs = new TaskCompletionSource<(bool, string, string)>();
        var dialog = new Window
        {
            Title = "Bookmark", Owner = this, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 440, SizeToContent = SizeToContent.Height
        };
        dialog.SourceInitialized += Dialog_SourceInitialized;

        var border = new Border { Style = (Style)FindResource("DialogBorderStyle"), Padding = new Thickness(20) };
        var stack = new StackPanel();
        var nameBox = new System.Windows.Controls.TextBox { Text = defaultName, Style = (Style)FindResource("DialogTextBoxStyle"), Margin = new Thickness(0, 4, 0, 10) };
        var urlBox = new System.Windows.Controls.TextBox { Text = defaultUrl, Style = (Style)FindResource("DialogTextBoxStyle"), Margin = new Thickness(0, 4, 0, 14) };
        stack.Children.Add(new TextBlock { Text = "Name", Style = (Style)FindResource("DialogTextStyle") });
        stack.Children.Add(nameBox);
        stack.Children.Add(new TextBlock { Text = "URL", Style = (Style)FindResource("DialogTextStyle") });
        stack.Children.Add(urlBox);

        var btns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var ok = new System.Windows.Controls.Button { Content = "Save", Style = (Style)FindResource("DialogButtonStyle"), Width = 80, Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", Style = (Style)FindResource("DialogButtonStyle"), Width = 80, IsCancel = true };
        ok.Click += (_, _) => { tcs.TrySetResult((true, nameBox.Text.Trim(), urlBox.Text.Trim())); dialog.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult((false, "", "")); dialog.Close(); };
        btns.Children.Add(ok); btns.Children.Add(cancel);
        stack.Children.Add(btns);
        border.Child = stack;
        dialog.Content = border;

        var wv = GetCurrentWebView();
        if (wv != null) wv.Visibility = Visibility.Collapsed;
        if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Visible;
        dialog.Closed += (_, _) =>
        {
            _modalOverlay.Visibility = Visibility.Collapsed;
            if (wv != null) wv.Visibility = Visibility.Visible;
            if (_webViewPlaceholder != null) _webViewPlaceholder.Visibility = Visibility.Collapsed;
            tcs.TrySetResult((false, "", ""));
        };

        _modalOverlay.Visibility = Visibility.Visible;
        dialog.Show();
        return tcs.Task;
    }

    private async void AddBookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        var wv = GetCurrentWebView();
        string url = wv?.Source?.ToString() ?? "https://www.google.com";
        string title = string.IsNullOrWhiteSpace(wv?.CoreWebView2?.DocumentTitle) ? "New Bookmark" : wv.CoreWebView2.DocumentTitle;
        var (ok, name, finalUrl) = await ShowBookmarkDialog(title, url);
        if (ok && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(finalUrl))
        {
            var b = new Bookmark { Name = name, Url = finalUrl };
            UpdateFavicon(b);
            Bookmarks.Add(b);
            SaveBookmarks();
        }
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is Bookmark b) Navigate(b.Url);
    }

    private void Bookmark_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is Bookmark b)
        {
            e.Handled = true;
            ShowCustomBookmarkMenu(b);
        }
    }

    private void ShowCustomBookmarkMenu(Bookmark bookmark)
    {
        GetCursorPos(out POINT cursor);
        var menu = new Window
        {
            Owner = this, ShowInTaskbar = false, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = cursor.X + 2, Top = cursor.Y + 2, Topmost = true
        };
        menu.SourceInitialized += Dialog_SourceInitialized;
        EventHandler? onDeact = null;
        onDeact = (_, _) => menu.Close();
        menu.Deactivated += onDeact;

        var panel = new StackPanel();
        var edit = new System.Windows.Controls.Button { Content = "Edit", Padding = new Thickness(14, 6, 14, 6), Background = System.Windows.Media.Brushes.Transparent, Foreground = System.Windows.Media.Brushes.LimeGreen, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        var del = new System.Windows.Controls.Button { Content = "Delete", Padding = new Thickness(14, 6, 14, 6), Background = System.Windows.Media.Brushes.Transparent, Foreground = System.Windows.Media.Brushes.Salmon, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };

        edit.Click += async (_, _) =>
        {
            menu.Deactivated -= onDeact; menu.Close();
            var (ok, name, url) = await ShowBookmarkDialog(bookmark.Name, bookmark.Url);
            if (ok && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
            {
                bookmark.Name = name; bookmark.Url = url; UpdateFavicon(bookmark); SaveBookmarks();
            }
        };
        del.Click += async (_, _) =>
        {
            menu.Deactivated -= onDeact; menu.Close();
            if (await ShowConfirmationDialog("Delete Bookmark", $"Delete '{bookmark.Name}'?"))
            {
                Bookmarks.Remove(bookmark); SaveBookmarks();
            }
        };

        panel.Children.Add(edit); panel.Children.Add(del);
        menu.Content = new Border { Background = System.Windows.Media.Brushes.Black, BorderBrush = System.Windows.Media.Brushes.LimeGreen, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = panel };
        menu.Show();
        menu.Activate();
    }

    private static void UpdateFavicon(Bookmark bookmark)
    {
        if (!Uri.TryCreate(bookmark.Url, UriKind.Absolute, out var uri)) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri($"https://www.google.com/s2/favicons?domain={uri.Host}&sz=16");
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bookmark.Favicon = bmp;
        }
        catch { bookmark.Favicon = null; }
    }

    #endregion

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
