using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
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
using Microsoft.Win32;

namespace CleanEvadus;

public partial class MainWindow : Window
{
    private const string CurrentAppVersion = "2.1.1";

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;

    private const string AutoStartRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "RAVEX";

    private readonly LicenseManager _licenseManager;
    private readonly string _activeCode;
    private LicenseVerifyResult _licenseInfo;
    private readonly DispatcherTimer _licenseHeartbeatTimer;
    private readonly DispatcherTimer _notesSaveTimer;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly DispatcherTimer _topmostGuardTimer;
    private readonly List<string> _clipboardHistory = new();
    private string _lastClipboardText = string.Empty;
    private string _dismissedAnnouncement = string.Empty;
    private NotifyIcon? _trayIcon;

    private readonly string _userDataFolder;
    private readonly string _settingsFilePath;
    private readonly string _screenshotsTempFolder;

    private AppSettings _settings = new();
    private CoreWebView2Environment? _webViewEnv;
    private readonly Dictionary<string, bool> _aiInitialized = new();
    private string _activeWorkspace = "ChatGPT";
    private bool _isSplitView;
    private bool _isHidden;
    private bool _isClickThrough;
    private bool _isCapturingHotkey;
    private bool _isLoadingNotes;

    private readonly GlobalKeyboardHook _keyboardHook;
    private bool _ctrlPressed, _shiftPressed, _altPressed, _winPressed;
    private readonly HashSet<uint> _swallowedKeys = new();

    public ObservableCollection<Screenshot> Screenshots { get; set; } = new();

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
        DataContext = this;

        _licenseManager = licenseManager;
        _activeCode = activeCode;
        _licenseInfo = licenseInfo;

        _userDataFolder = App.AppDataFolder;
        Directory.CreateDirectory(_userDataFolder);
        _settingsFilePath = Path.Combine(_userDataFolder, "settings.json");
        _screenshotsTempFolder = Path.Combine(Path.GetTempPath(), "RAVEX_Screenshots");
        Directory.CreateDirectory(_screenshotsTempFolder);

        LoadSettings();
        ApplyAccentTheme(_settings.AccentTheme);
        ApplySavedGeometry();
        Topmost = _settings.AlwaysOnTop;
        Opacity = Math.Clamp(_settings.Opacity, 0.08, 1.0);

        _isLoadingNotes = true;
        NotesTextBox.Text = _settings.ScratchpadText ?? string.Empty;
        _isLoadingNotes = false;

        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _notesSaveTimer.Tick += (_, _) => { _notesSaveTimer.Stop(); SaveSettings(); };

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        Deactivated += MainWindow_Deactivated;
        SizeChanged += (_, _) => SyncDrawerSize();
        LocationChanged += (_, _) => SaveGeometryDebounced();

        _keyboardHook = new GlobalKeyboardHook();
        _keyboardHook.KeyDown += GlobalKeyboardHook_KeyDown;
        _keyboardHook.KeyUp += GlobalKeyboardHook_KeyUp;

        // Faster 60-second kill-switch heartbeat
        _licenseHeartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _licenseHeartbeatTimer.Tick += async (_, _) => await RunLicenseHeartbeatAsync();
        _licenseHeartbeatTimer.Start();

        // Clipboard history watcher (keeps last 15 unique snippets)
        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _clipboardTimer.Tick += (_, _) => CaptureClipboardHistory();
        _clipboardTimer.Start();

        // Keep RAVEX above other normal topmost windows while visible & pinned
        _topmostGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _topmostGuardTimer.Tick += (_, _) =>
        {
            if (!_isHidden && _settings.AlwaysOnTop)
            {
                EnsureTopmost(activate: false);
            }
        };
        _topmostGuardTimer.Start();

        InitSystemTrayIcon();
        ShowAnnouncementIfAny(_licenseInfo.Announcement);
        UpdatePinButtonUi();
    }

    private void SaveGeometryDebounced()
    {
        if (_isHidden || WindowState != WindowState.Normal) return;
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Width = Width;
        _settings.Height = Height;
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private void ApplySavedGeometry()
    {
        var wa = SystemParameters.WorkArea;
        double w = _settings.Width >= MinWidth ? _settings.Width : wa.Width * 0.72;
        double h = _settings.Height >= MinHeight ? _settings.Height : wa.Height * 0.80;
        Width = Math.Clamp(w, MinWidth, wa.Width - 16);
        Height = Math.Clamp(h, MinHeight, wa.Height - 16);

        if (_settings.Left.HasValue && _settings.Top.HasValue &&
            _settings.Left.Value > wa.Left - Width + 80 && _settings.Left.Value < wa.Right - 80 &&
            _settings.Top.Value > wa.Top - 20 && _settings.Top.Value < wa.Bottom - 60)
        {
            Left = _settings.Left.Value;
            Top = _settings.Top.Value;
        }
        else
        {
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }
    }

    private void SyncDrawerSize()
    {
        // Always keep drawers neatly inside the current window dimensions
        DrawerCard.MaxWidth = Math.Max(300, ActualWidth - 36);
        DrawerCard.MaxHeight = Math.Max(200, ActualHeight - 76);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SyncDrawerSize();
        _webViewEnv = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);

        // Switch immediately to last active AI
        string initial = string.IsNullOrWhiteSpace(_settings.LastActiveAi) ? "ChatGPT" : _settings.LastActiveAi;
        await SwitchWorkspaceAsync(initial);

        // Pre-warm the other AIs quietly in background so switching is instant
        _ = EnsureAiInitializedAsync("ChatGPT");
        _ = EnsureAiInitializedAsync("Claude");
        _ = EnsureAiInitializedAsync("Gemini");

        // Non-blocking GitHub Release update check
        _ = CheckForUpdatesAsync();
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_LAYERED | WS_EX_TOOLWINDOW);
        SetWindowPos(hwnd, _settings.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _licenseHeartbeatTimer.Stop();
        _notesSaveTimer.Stop();
        _clipboardTimer.Stop();
        _topmostGuardTimer.Stop();
        if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
        _settings.Width = Width;
        _settings.Height = Height;
        _settings.Left = Left;
        _settings.Top = Top;
        SaveSettings();
        _keyboardHook.Dispose();

        if (_settings.ClearScreenshotsOnClose)
        {
            try { if (Directory.Exists(_screenshotsTempFolder)) Directory.Delete(_screenshotsTempFolder, true); } catch { }
        }
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        if (_settings.MinimizeOnFocusLoss && !_isHidden && DrawerOverlay.Visibility != Visibility.Visible)
        {
            HideCompletely();
        }
    }

    private async Task RunLicenseHeartbeatAsync()
    {
        var check = await _licenseManager.VerifyAsync(_activeCode);
        if (check.Ok)
        {
            _licenseInfo = check;
            ShowAnnouncementIfAny(check.Announcement);
            return;
        }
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

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.Add("User-Agent", "RAVEX-Desktop");
            string json = await http.GetStringAsync("https://api.github.com/repos/Alok1300/ravex/releases/latest");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("tag_name", out var tagProp))
            {
                string latest = (tagProp.GetString() ?? "").TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(latest) &&
                    Version.TryParse(latest, out var vLatest) &&
                    Version.TryParse(CurrentAppVersion, out var vCurrent) &&
                    vLatest > vCurrent)
                {
                    Dispatcher.Invoke(() => FlashStatus($"Update v{latest} available!"));
                }
            }
        }
        catch { }
    }

    private void ShowAnnouncementIfAny(string? msg)
    {
        string text = (msg ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            AnnouncementBar.Visibility = Visibility.Collapsed;
            return;
        }
        if (text == _dismissedAnnouncement) return;
        AnnouncementText.Text = $"📢 {text}";
        AnnouncementBar.Visibility = Visibility.Visible;
    }

    private void DismissAnnouncement_Click(object sender, RoutedEventArgs e)
    {
        _dismissedAnnouncement = _licenseInfo.Announcement?.Trim() ?? string.Empty;
        AnnouncementBar.Visibility = Visibility.Collapsed;
    }

    private void InitSystemTrayIcon()
    {
        try
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show / Hide RAVEX", null, (_, _) => Dispatcher.Invoke(() => { if (_isHidden) ShowCompletely(); else HideCompletely(); }));
            menu.Items.Add("Region Snip", null, (_, _) => Dispatcher.Invoke(CaptureRegionSnip));
            menu.Items.Add("Panic (Hide + Wipe)", null, (_, _) => Dispatcher.Invoke(TriggerPanic));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit RAVEX", null, (_, _) => Dispatcher.Invoke(() => System.Windows.Application.Current.Shutdown()));

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "RAVEX v2.1",
                Visible = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => { if (_isHidden) ShowCompletely(); else HideCompletely(); });
        }
        catch { }
    }

    private void CaptureClipboardHistory()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsText()) return;
            string txt = System.Windows.Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(txt) || txt == _lastClipboardText) return;
            _lastClipboardText = txt;
            _clipboardHistory.Remove(txt);
            _clipboardHistory.Insert(0, txt);
            if (_clipboardHistory.Count > 15) _clipboardHistory.RemoveAt(_clipboardHistory.Count - 1);
        }
        catch { }
    }

    private void QuickPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string prefix) return;
        string clip = string.Empty;
        try { if (System.Windows.Clipboard.ContainsText()) clip = System.Windows.Clipboard.GetText().Trim(); } catch { }
        BroadcastInput.Text = string.IsNullOrEmpty(clip) ? prefix : $"{prefix}\n{clip}";
        BroadcastInput.Focus();
        BroadcastInput.CaretIndex = BroadcastInput.Text.Length;
    }

    private void OpenClipsDrawer_Click(object sender, RoutedEventArgs e)
    {
        var stack = new StackPanel();
        if (_clipboardHistory.Count == 0)
        {
            stack.Children.Add(new TextBlock { Text = "No copied text yet. Copy anything on your PC and it appears here automatically.", Foreground = (System.Windows.Media.Brush)FindResource("Theme.TextMuted"), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        }
        else
        {
            foreach (var item in _clipboardHistory.ToList())
            {
                string preview = item.Length > 120 ? item[..120].Replace('\n', ' ') + "…" : item.Replace('\n', ' ');
                var card = new Border { Background = (System.Windows.Media.Brush)FindResource("Theme.SurfaceAlt"), BorderBrush = (System.Windows.Media.Brush)FindResource("Theme.Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6) };
                var col = new StackPanel();
                col.Children.Add(new TextBlock { Text = preview, Foreground = (System.Windows.Media.Brush)FindResource("Theme.TextPrimary"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
                var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
                var copyBtn = new System.Windows.Controls.Button { Content = "Copy", Style = (Style)FindResource("ToolBtn"), Margin = new Thickness(0, 0, 4, 0) };
                var typeBtn = new System.Windows.Controls.Button { Content = "Auto-Type", Style = (Style)FindResource("ToolBtn"), Margin = new Thickness(0, 0, 4, 0) };
                var askBtn = new System.Windows.Controls.Button { Content = "Ask All", Style = (Style)FindResource("ToolBtn"), Margin = new Thickness(0) };
                copyBtn.Click += (_, _) => { try { System.Windows.Clipboard.SetText(item); FlashStatus("Copied!"); } catch { } };
                typeBtn.Click += (_, _) => { CloseDrawer(); FlashStatus("Typing in 1s…"); Task.Delay(1000).ContinueWith(_ => AutoTyper.TypeTextAsync(item, _settings.AutoTypeSpeed, t => Dispatcher.Invoke(() => FlashStatus(t ? "Typing… (Esc stops)" : "")), pct => Dispatcher.Invoke(() => StatusChip.Text = $"Typing… {pct}% (Esc)"))); };
                askBtn.Click += (_, _) => { CloseDrawer(); BroadcastBar.Visibility = Visibility.Visible; BroadcastInput.Text = item; BroadcastInput.Focus(); };
                actions.Children.Add(copyBtn); actions.Children.Add(typeBtn); actions.Children.Add(askBtn);
                col.Children.Add(actions);
                card.Child = col;
                stack.Children.Add(card);
            }
            var clearBtn = new System.Windows.Controls.Button { Content = "Clear History", Style = (Style)FindResource("ToolBtn"), HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
            clearBtn.Click += (_, _) => { _clipboardHistory.Clear(); OpenClipsDrawer_Click(sender, e); };
            stack.Children.Add(clearBtn);
        }
        ShowDrawer("CLIPBOARD HISTORY (LAST 15)", stack);
    }

    private async void FlashStatus(string text, int durationMs = 3000)
    {
        StatusChip.Text = text;
        await Task.Delay(durationMs);
        if (StatusChip.Text == text) StatusChip.Text = "";
    }

    #region Persistent AI Workspaces & Split View

    private WebView2CompositionControl GetWebViewFor(string ai) => ai switch
    {
        "Claude" => WebViewClaude,
        "Gemini" => WebViewGemini,
        _ => WebViewChatGpt
    };

    private static string GetUrlFor(string ai) => ai switch
    {
        "Claude" => "https://claude.ai",
        "Gemini" => "https://gemini.google.com",
        _ => "https://chatgpt.com"
    };

    private async Task EnsureAiInitializedAsync(string ai)
    {
        if (_aiInitialized.GetValueOrDefault(ai) || _webViewEnv == null) return;
        _aiInitialized[ai] = true;

        var wv = GetWebViewFor(ai);
        await wv.EnsureCoreWebView2Async(_webViewEnv);
        try { WebViewDropForwarder.Attach(wv); } catch { }

        wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
        wv.CoreWebView2.Settings.AreDevToolsEnabled = _settings.EnableDevTools;
        wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = _settings.EnableContextMenus;
        wv.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        wv.CoreWebView2.IsMuted = true; // Always silent

        wv.CoreWebView2.NewWindowRequested += (_, args) =>
        {
            // Keep external links inside the same AI pane or ignore popups cleanly
            if (args.Uri.StartsWith("https://accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
                args.Uri.StartsWith("https://auth.", StringComparison.OrdinalIgnoreCase))
            {
                args.Handled = false; // Allow OAuth sign-in popups
                return;
            }
            args.Handled = true;
            wv.CoreWebView2.Navigate(args.Uri);
        };

        wv.Source = new Uri(GetUrlFor(ai));
    }

    private async void SwitchWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string name)
        {
            await SwitchWorkspaceAsync(name);
        }
    }

    private async Task SwitchWorkspaceAsync(string name)
    {
        _activeWorkspace = name;
        if (name != "Notes")
        {
            _settings.LastActiveAi = name;
            await EnsureAiInitializedAsync(name);
        }

        UpdateWorkspaceLayout();
        HighlightNavButton(name);
        SaveSettings();
    }

    private void UpdateWorkspaceLayout()
    {
        bool drawerOpen = DrawerOverlay.Visibility == Visibility.Visible;
        if (drawerOpen)
        {
            WebViewChatGpt.Visibility = Visibility.Collapsed;
            WebViewClaude.Visibility = Visibility.Collapsed;
            WebViewGemini.Visibility = Visibility.Collapsed;
            NotesView.Visibility = Visibility.Collapsed;
            SplitDivider.Visibility = Visibility.Collapsed;
            return;
        }

        if (_isSplitView && _activeWorkspace != "Notes")
        {
            string secondary = _activeWorkspace == "ChatGPT" ? "Claude" : "ChatGPT";
            _ = EnsureAiInitializedAsync(secondary);

            PrimaryCol.Width = new GridLength(1, GridUnitType.Star);
            SplitterCol.Width = new GridLength(4);
            SecondaryCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDivider.Visibility = Visibility.Visible;

            NotesView.Visibility = Visibility.Collapsed;
            WebViewChatGpt.Visibility = Visibility.Collapsed;
            WebViewClaude.Visibility = Visibility.Collapsed;
            WebViewGemini.Visibility = Visibility.Collapsed;

            var pWv = GetWebViewFor(_activeWorkspace);
            var sWv = GetWebViewFor(secondary);
            Grid.SetColumn(pWv, 0);
            Grid.SetColumn(sWv, 2);
            pWv.Visibility = Visibility.Visible;
            sWv.Visibility = Visibility.Visible;
        }
        else
        {
            PrimaryCol.Width = new GridLength(1, GridUnitType.Star);
            SplitterCol.Width = new GridLength(0);
            SecondaryCol.Width = new GridLength(0);
            SplitDivider.Visibility = Visibility.Collapsed;

            Grid.SetColumn(WebViewChatGpt, 0);
            Grid.SetColumn(WebViewClaude, 0);
            Grid.SetColumn(WebViewGemini, 0);

            NotesView.Visibility = _activeWorkspace == "Notes" ? Visibility.Visible : Visibility.Collapsed;
            WebViewChatGpt.Visibility = _activeWorkspace == "ChatGPT" ? Visibility.Visible : Visibility.Collapsed;
            WebViewClaude.Visibility = _activeWorkspace == "Claude" ? Visibility.Visible : Visibility.Collapsed;
            WebViewGemini.Visibility = _activeWorkspace == "Gemini" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void HighlightNavButton(string active)
    {
        var accent = (System.Windows.Media.Brush)FindResource("Theme.Accent");
        var soft = (System.Windows.Media.Brush)FindResource("Theme.AccentSoft");
        var muted = (System.Windows.Media.Brush)FindResource("Theme.TextSecondary");

        foreach (var (btn, name) in new[] { (TabChatGpt, "ChatGPT"), (TabClaude, "Claude"), (TabGemini, "Gemini"), (TabNotes, "Notes") })
        {
            bool isSel = name == active;
            btn.Background = isSel ? soft : System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = isSel ? accent : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = isSel ? accent : muted;
        }
    }

    private void SplitBtn_Click(object sender, RoutedEventArgs e)
    {
        _isSplitView = !_isSplitView;
        SplitBtn.Content = _isSplitView ? "Single" : "Split";
        UpdateWorkspaceLayout();
    }

    #endregion

    #region Broadcast Prompt (Ask All 3 AIs Simultaneously!)

    private void BroadcastBtn_Click(object sender, RoutedEventArgs e)
    {
        BroadcastBar.Visibility = BroadcastBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (BroadcastBar.Visibility == Visibility.Visible) BroadcastInput.Focus();
    }

    private async void BroadcastInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SendBroadcastAsync();
    }

    private async void BroadcastSend_Click(object sender, RoutedEventArgs e)
    {
        await SendBroadcastAsync();
    }

    private async Task SendBroadcastAsync()
    {
        string prompt = BroadcastInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(prompt)) return;

        BroadcastInput.Clear();
        BroadcastBar.Visibility = Visibility.Collapsed;
        FlashStatus("Sent to all 3 AIs!");

        string promptJson = JsonSerializer.Serialize(prompt);
        string script = $@"
(function(text) {{
    try {{
        const el = document.querySelector('#prompt-textarea, textarea, [contenteditable=""true""]');
        if (!el) return;
        el.focus();
        if (el.tagName === 'TEXTAREA') {{
            const setter = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value').set;
            setter.call(el, text);
            el.dispatchEvent(new Event('input', {{ bubbles: true }}));
        }} else {{
            el.textContent = text;
            el.dispatchEvent(new InputEvent('input', {{ bubbles: true, data: text }}));
        }}
        setTimeout(() => {{
            const sendBtn = document.querySelector('button[data-testid=""send-button""], button[aria-label*=""Send""], button[type=""submit""]');
            if (sendBtn && !sendBtn.disabled) sendBtn.click();
        }}, 180);
    }} catch (e) {{ console.error(e); }}
}})({promptJson});";

        foreach (var ai in new[] { "ChatGPT", "Claude", "Gemini" })
        {
            await EnsureAiInitializedAsync(ai);
            var wv = GetWebViewFor(ai);
            if (wv.CoreWebView2 != null)
            {
                try { await wv.CoreWebView2.ExecuteScriptAsync(script); } catch { }
            }
        }
    }

    #endregion

    #region Global Hotkeys, Hide, Click-Through, Panic, Auto-Type 2.0

    private void GlobalKeyboardHook_KeyUp(object? sender, GlobalKeyEventArgs e)
    {
        if (_swallowedKeys.Remove(e.Kbdllhookstruct.vkCode)) e.Handled = true;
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

        // Always allow Esc to abort active Auto-Type immediately
        if (e.Key == Key.Escape && AutoTyper.IsTyping)
        {
            AutoTyper.Abort();
            Dispatcher.Invoke(() => FlashStatus("Auto-Type stopped"));
            return;
        }

        if (_isCapturingHotkey) return;

        bool handled = false;
        const int step = 50;
        uint vk = e.Kbdllhookstruct.vkCode;

        if (MatchesHotkey(_settings.HideHotkey, vk))
        {
            Dispatcher.Invoke(() => { if (_isHidden) ShowCompletely(); else HideCompletely(); });
            handled = true;
        }
        else if (MatchesHotkey(_settings.PanicHotkey, vk))
        {
            Dispatcher.Invoke(TriggerPanic);
            handled = true;
        }
        else if (MatchesHotkey(_settings.ClickThroughHotkey, vk))
        {
            Dispatcher.Invoke(ToggleClickThrough);
            handled = true;
        }
        else if (MatchesHotkey(_settings.SnipHotkey, vk))
        {
            Dispatcher.Invoke(CaptureRegionSnip);
            handled = true;
        }
        else if (MatchesHotkey(_settings.ScreenshotHotkey, vk))
        {
            Dispatcher.Invoke(CaptureActiveScreen);
            handled = true;
        }
        else if (MatchesHotkey(_settings.AutoTypeHotkey, vk))
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        string text = System.Windows.Clipboard.GetText();
                        AutoTyper.TypeTextAsync(text, _settings.AutoTypeSpeed,
                            typing => Dispatcher.Invoke(() => FlashStatus(typing ? "Typing… (Esc stops)" : "")),
                            pct => Dispatcher.Invoke(() => StatusChip.Text = $"Typing… {pct}% (Esc)"));
                    }
                }
                catch { }
            });
            handled = true;
        }
        else if (MatchesHotkey(_settings.OpacityUpHotkey, vk))
        {
            Dispatcher.Invoke(() => { SetOpacity(_settings.Opacity + 0.08); FlashStatus($"Opacity {(int)(_settings.Opacity * 100)}%"); });
            handled = true;
        }
        else if (MatchesHotkey(_settings.OpacityDownHotkey, vk))
        {
            Dispatcher.Invoke(() => { SetOpacity(_settings.Opacity - 0.08); FlashStatus($"Opacity {(int)(_settings.Opacity * 100)}%"); });
            handled = true;
        }
        else if (MatchesHotkey(_settings.MoveUpHotkey, vk)) { Dispatcher.Invoke(() => Top -= step); handled = true; }
        else if (MatchesHotkey(_settings.MoveLeftHotkey, vk)) { Dispatcher.Invoke(() => Left -= step); handled = true; }
        else if (MatchesHotkey(_settings.MoveDownHotkey, vk)) { Dispatcher.Invoke(() => Top += step); handled = true; }
        else if (MatchesHotkey(_settings.MoveRightHotkey, vk)) { Dispatcher.Invoke(() => Left += step); handled = true; }

        if (handled)
        {
            e.Handled = true;
            _swallowedKeys.Add(vk);
        }
    }

    private bool MatchesHotkey(HotkeyBinding binding, uint vkCode)
        => binding.VirtualKey == vkCode
        && _ctrlPressed == ((binding.Modifiers & MOD_CONTROL) != 0)
        && _shiftPressed == ((binding.Modifiers & MOD_SHIFT) != 0)
        && _altPressed == ((binding.Modifiers & MOD_ALT) != 0)
        && _winPressed == ((binding.Modifiers & MOD_WIN) != 0);

    private void HideCompletely()
    {
        if (_isHidden) return;
        _isHidden = true;
        Hide();
    }

    private void EnsureTopmost(bool activate)
    {
        if (!_settings.AlwaysOnTop) return;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | (activate ? 0 : SWP_NOACTIVATE);
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
    }

    private void ShowCompletely()
    {
        if (!_isHidden) return;
        _isHidden = false;

        if (_settings.NoFocusOnShow)
        {
            ShowActivated = false;
            Show();
            EnsureTopmost(activate: false);
            ShowActivated = true;
        }
        else
        {
            Show();
            EnsureTopmost(activate: true);
            Activate();
            Focus();
        }
    }

    private void ToggleClickThrough()
    {
        _isClickThrough = !_isClickThrough;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, _isClickThrough ? (style | WS_EX_TRANSPARENT) : (style & ~WS_EX_TRANSPARENT));
        FlashStatus(_isClickThrough ? "Ghost Click-Through ON" : "Click-Through OFF", 2500);
    }

    private void TriggerPanic()
    {
        AutoTyper.Abort();
        try { System.Windows.Clipboard.Clear(); } catch { }
        ClearTrayScreenshots();
        HideCompletely();
    }

    private void SetOpacity(double value)
    {
        _settings.Opacity = Math.Clamp(value, 0.08, 1.0);
        Opacity = _settings.Opacity;
        SaveSettings();
    }

    private void HideBtn_Click(object sender, RoutedEventArgs e) => HideCompletely();

    private void ExitBtn_Click(object sender, RoutedEventArgs e) => System.Windows.Application.Current.Shutdown();

    private void PinBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
        Topmost = _settings.AlwaysOnTop;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(hwnd, _settings.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        UpdatePinButtonUi();
        SaveSettings();
    }

    private void UpdatePinButtonUi()
    {
        PinBtn.Content = _settings.AlwaysOnTop ? "Pinned" : "Unpin";
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    #endregion

    #region Screenshots & Region Snip

    private void SnipBtn_Click(object sender, RoutedEventArgs e) => CaptureRegionSnip();

    private void CaptureRegionSnip()
    {
        bool wasVisible = !_isHidden;
        if (wasVisible) Hide();

        var snip = new RegionSnipWindow();
        bool? ok = snip.ShowDialog();

        if (wasVisible) Show();
        if (ok == true && snip.CapturedBitmap != null)
        {
            using (snip.CapturedBitmap)
            {
                AddScreenshotFromBitmap(snip.CapturedBitmap);
            }
            FlashStatus("Region snipped!");
        }
    }

    private void CaptureActiveScreen()
    {
        GetCursorPos(out POINT pt);
        var screen = Screen.AllScreens.FirstOrDefault(s => s.Bounds.Contains(pt.X, pt.Y)) ?? Screen.PrimaryScreen;
        if (screen == null) return;
        var b = screen.Bounds;

        using var bmp = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(b.X, b.Y, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
        }
        AddScreenshotFromBitmap(bmp);
    }

    private void AddScreenshotFromBitmap(Bitmap bmp)
    {
        Directory.CreateDirectory(_screenshotsTempFolder);
        string path = Path.Combine(_screenshotsTempFolder, $"{Guid.NewGuid()}.png");
        bmp.Save(path, ImageFormat.Png);

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.StreamSource = ms;
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.EndInit();
        img.Freeze();

        Screenshots.Add(new Screenshot { Image = img, FilePath = path });
        try { System.Windows.Clipboard.SetImage(img); } catch { }
        ScreenshotTray.Visibility = Visibility.Visible;
    }

    private void ToggleTray_Click(object sender, RoutedEventArgs e)
    {
        ScreenshotTray.Visibility = ScreenshotTray.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearTray_Click(object sender, RoutedEventArgs e) => ClearTrayScreenshots();

    private void ClearTrayScreenshots()
    {
        foreach (var s in Screenshots.ToList())
        {
            try { if (File.Exists(s.FilePath)) File.Delete(s.FilePath); } catch { }
        }
        Screenshots.Clear();
    }

    private void DeleteScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.DataContext is Screenshot s)
        {
            Screenshots.Remove(s);
            try { if (File.Exists(s.FilePath)) File.Delete(s.FilePath); } catch { }
        }
    }

    private async void SendScreenshotToAi_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn ||
            btn.Tag is not string aiName ||
            btn.DataContext is not Screenshot shot ||
            !File.Exists(shot.FilePath)) return;

        try { if (shot.Image != null) System.Windows.Clipboard.SetImage(shot.Image); } catch { }

        await SwitchWorkspaceAsync(aiName);
        await Task.Delay(350);

        var wv = GetWebViewFor(aiName);
        if (wv.CoreWebView2 == null) return;

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(shot.FilePath);
            string b64 = Convert.ToBase64String(bytes);
            string nameJson = JsonSerializer.Serialize(Path.GetFileName(shot.FilePath));
            string script = $@"
(function(b64, name) {{
    try {{
        const bin = atob(b64);
        const arr = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
        const file = new File([arr], name, {{ type: 'image/png' }});
        const dt = new DataTransfer();
        dt.items.add(file);
        const input = document.querySelector('input[type=""file""]');
        if (input) {{
            input.files = dt.files;
            input.dispatchEvent(new Event('input', {{ bubbles: true }}));
            input.dispatchEvent(new Event('change', {{ bubbles: true }}));
        }}
        const target = document.querySelector('#prompt-textarea, textarea, [contenteditable=""true""]') || document.activeElement || document.body;
        if (target && target.focus) target.focus();
        target.dispatchEvent(new ClipboardEvent('paste', {{ bubbles: true, cancelable: true, clipboardData: dt }}));
    }} catch (err) {{ console.error(err); }}
}})('{b64}', {nameJson});";
            await wv.CoreWebView2.ExecuteScriptAsync(script);
            FlashStatus($"Sent to {aiName}!");
        }
        catch { }
    }

    #endregion

    #region Scratchpad Notes

    private void NotesTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingNotes) return;
        _settings.ScratchpadText = NotesTextBox.Text;
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private void NotesCopy_Click(object sender, RoutedEventArgs e)
    {
        try { System.Windows.Clipboard.SetText(NotesTextBox.Text); FlashStatus("Notes copied!"); } catch { }
    }

    private void NotesClear_Click(object sender, RoutedEventArgs e) => NotesTextBox.Clear();

    private void NotesAutoType_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(NotesTextBox.Text)) return;
        FlashStatus("Switching to cursor… typing in 1s");
        Task.Delay(1000).ContinueWith(_ =>
            AutoTyper.TypeTextAsync(NotesTextBox.Text, _settings.AutoTypeSpeed));
    }

    #endregion

    #region Responsive In-Window Drawers (Shortcuts & Settings)

    private void ShowDrawer(string title, UIElement content)
    {
        SyncDrawerSize();
        DrawerTitle.Text = title;
        DrawerContent.Content = content;
        DrawerOverlay.Visibility = Visibility.Visible;
        UpdateWorkspaceLayout();
    }

    private void CloseDrawer_Click(object sender, RoutedEventArgs e) => CloseDrawer();

    private void DrawerOverlay_BackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == DrawerOverlay) CloseDrawer();
    }

    private void CloseDrawer()
    {
        _isCapturingHotkey = false;
        DrawerOverlay.Visibility = Visibility.Collapsed;
        DrawerContent.Content = null;
        UpdateWorkspaceLayout();
    }

    private void OpenShortcutsDrawer_Click(object sender, RoutedEventArgs e)
    {
        var stack = new StackPanel();
        var status = new TextBlock { Foreground = (System.Windows.Media.Brush)FindResource("Theme.Accent"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0) };
        var buttons = new List<(System.Windows.Controls.Button btn, Func<HotkeyBinding> get)>();
        Action<HotkeyBinding>? activeSetter = null;

        void Refresh()
        {
            foreach (var (b, g) in buttons)
            {
                b.Content = g().ToDisplayString();
                b.Foreground = (System.Windows.Media.Brush)FindResource("Theme.Accent");
                b.BorderBrush = (System.Windows.Media.Brush)FindResource("Theme.Accent");
            }
        }

        void AddRow(string label, Func<HotkeyBinding> get, Action<HotkeyBinding> set)
        {
            var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            var lbl = new TextBlock { Text = label, Foreground = (System.Windows.Media.Brush)FindResource("Theme.TextSecondary"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var btn = new System.Windows.Controls.Button
            {
                Content = get().ToDisplayString(),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 11,
                Padding = new Thickness(8, 4, 8, 4),
                Background = (System.Windows.Media.Brush)FindResource("Theme.SurfaceAlt"),
                Foreground = (System.Windows.Media.Brush)FindResource("Theme.Accent"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("Theme.Accent"),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                Refresh();
                activeSetter = set;
                _isCapturingHotkey = true;
                btn.Content = "Press keys…";
                btn.Foreground = System.Windows.Media.Brushes.Orange;
                btn.BorderBrush = System.Windows.Media.Brushes.Orange;
                status.Text = $"Recording '{label}' — Esc cancels.";
            };
            buttons.Add((btn, get));
            Grid.SetColumn(lbl, 0); Grid.SetColumn(btn, 1);
            g.Children.Add(lbl); g.Children.Add(btn);
            stack.Children.Add(g);
        }

        AddRow("Hide / Show completely", () => _settings.HideHotkey, h => _settings.HideHotkey = h);
        AddRow("Region Snip Screenshot", () => _settings.SnipHotkey, h => _settings.SnipHotkey = h);
        AddRow("Full Screen Screenshot", () => _settings.ScreenshotHotkey, h => _settings.ScreenshotHotkey = h);
        AddRow("Auto-Type Clipboard", () => _settings.AutoTypeHotkey, h => _settings.AutoTypeHotkey = h);
        AddRow("Ghost Click-Through", () => _settings.ClickThroughHotkey, h => _settings.ClickThroughHotkey = h);
        AddRow("Panic (Hide + Wipe)", () => _settings.PanicHotkey, h => _settings.PanicHotkey = h);
        AddRow("Opacity Up", () => _settings.OpacityUpHotkey, h => _settings.OpacityUpHotkey = h);
        AddRow("Opacity Down", () => _settings.OpacityDownHotkey, h => _settings.OpacityDownHotkey = h);
        AddRow("Move Up", () => _settings.MoveUpHotkey, h => _settings.MoveUpHotkey = h);
        AddRow("Move Left", () => _settings.MoveLeftHotkey, h => _settings.MoveLeftHotkey = h);
        AddRow("Move Down", () => _settings.MoveDownHotkey, h => _settings.MoveDownHotkey = h);
        AddRow("Move Right", () => _settings.MoveRightHotkey, h => _settings.MoveRightHotkey = h);

        stack.Children.Add(status);
        var footer = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var reset = new System.Windows.Controls.Button { Content = "Reset Defaults", Style = (Style)FindResource("ToolBtn"), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
        reset.Click += (_, _) =>
        {
            var fresh = new AppSettings();
            _settings.HideHotkey = fresh.HideHotkey; _settings.SnipHotkey = fresh.SnipHotkey;
            _settings.ScreenshotHotkey = fresh.ScreenshotHotkey; _settings.AutoTypeHotkey = fresh.AutoTypeHotkey;
            _settings.ClickThroughHotkey = fresh.ClickThroughHotkey; _settings.PanicHotkey = fresh.PanicHotkey;
            _settings.OpacityUpHotkey = fresh.OpacityUpHotkey; _settings.OpacityDownHotkey = fresh.OpacityDownHotkey;
            _settings.MoveUpHotkey = fresh.MoveUpHotkey; _settings.MoveLeftHotkey = fresh.MoveLeftHotkey;
            _settings.MoveDownHotkey = fresh.MoveDownHotkey; _settings.MoveRightHotkey = fresh.MoveRightHotkey;
            _isCapturingHotkey = false; activeSetter = null; Refresh(); SaveSettings();
            status.Text = "Reset to defaults!";
        };
        var done = new System.Windows.Controls.Button { Content = "Done", Style = (Style)FindResource("AccentBtn") };
        done.Click += (_, _) => CloseDrawer();
        footer.Children.Add(reset); footer.Children.Add(done);
        stack.Children.Add(footer);

        DrawerCard.PreviewKeyDown += (_, ke) =>
        {
            if (!_isCapturingHotkey || activeSetter == null) return;
            ke.Handled = true;
            var key = ke.Key == Key.System ? ke.SystemKey : ke.Key;
            if (key == Key.Escape) { _isCapturingHotkey = false; activeSetter = null; Refresh(); status.Text = "Cancelled."; return; }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
            uint mods = 0;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= MOD_CONTROL;
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= MOD_ALT;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= MOD_SHIFT;
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= MOD_WIN;
            var binding = new HotkeyBinding(mods, (uint)KeyInterop.VirtualKeyFromKey(key));
            activeSetter(binding);
            _isCapturingHotkey = false; activeSetter = null; Refresh(); SaveSettings();
            status.Text = $"Saved: {binding.ToDisplayString()}";
        };

        ShowDrawer("CUSTOMIZABLE SHORTCUTS", stack);
    }

    private void OpenSettingsDrawer_Click(object sender, RoutedEventArgs e)
    {
        var stack = new StackPanel();
        var secBrush = (System.Windows.Media.Brush)FindResource("Theme.TextSecondary");

        void AddLabel(string text) => stack.Children.Add(new TextBlock { Text = text, Foreground = secBrush, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 3) });

        // Accent Themes
        AddLabel("ACCENT THEME");
        var themeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (name, hex) in new[] { ("Emerald", "#32CD32"), ("Blue", "#3B82F6"), ("Crimson", "#EF4444"), ("Violet", "#A855F7"), ("Amber", "#F59E0B"), ("Stealth", "#CBD5E1") })
        {
            var b = new System.Windows.Controls.Button
            {
                Content = name, Margin = new Thickness(0, 0, 5, 5), Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11, FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand,
                Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)),
                Foreground = System.Windows.Media.Brushes.Black, BorderThickness = new Thickness(0)
            };
            b.Click += (_, _) => { _settings.AccentTheme = name; ApplyAccentTheme(name); SaveSettings(); HighlightNavButton(_activeWorkspace); };
            themeRow.Children.Add(b);
        }
        stack.Children.Add(themeRow);

        // Opacity
        AddLabel($"OPACITY ({(int)(_settings.Opacity * 100)}%)");
        var opSlider = new Slider { Minimum = 0.08, Maximum = 1.0, Value = _settings.Opacity };
        opSlider.ValueChanged += (_, args) => SetOpacity(args.NewValue);
        stack.Children.Add(opSlider);

        // Auto-Type Speed
        AddLabel("AUTO-TYPE SPEED");
        var speedRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        foreach (var mode in new[] { "Fast", "Normal", "Human" })
        {
            var rb = new System.Windows.Controls.RadioButton { Content = mode, IsChecked = _settings.AutoTypeSpeed == mode, Foreground = secBrush, Margin = new Thickness(0, 0, 14, 0) };
            rb.Checked += (_, _) => { _settings.AutoTypeSpeed = mode; SaveSettings(); };
            speedRow.Children.Add(rb);
        }
        stack.Children.Add(speedRow);

        // Toggles
        void AddToggle(string text, bool initial, Action<bool> onChange)
        {
            var cb = new System.Windows.Controls.CheckBox { Content = text, IsChecked = initial, Foreground = secBrush, Margin = new Thickness(0, 7, 0, 0), FontSize = 12 };
            cb.Click += (_, _) => { onChange(cb.IsChecked == true); SaveSettings(); };
            stack.Children.Add(cb);
        }

        AddToggle("Hide on focus loss", _settings.MinimizeOnFocusLoss, v => _settings.MinimizeOnFocusLoss = v);
        AddToggle("Show without stealing focus (no blur)", _settings.NoFocusOnShow, v => _settings.NoFocusOnShow = v);
        AddToggle("Auto-clear screenshots on exit", _settings.ClearScreenshotsOnClose, v => _settings.ClearScreenshotsOnClose = v);
        AddToggle("Launch RAVEX with Windows", _settings.AutoStartWithWindows, v => { _settings.AutoStartWithWindows = v; SetAutoStart(v); });
        AddToggle("Enable DevTools (restart tab)", _settings.EnableDevTools, v => _settings.EnableDevTools = v);
        AddToggle("Enable browser context menus", _settings.EnableContextMenus, v => _settings.EnableContextMenus = v);

        // License Card
        var licBox = new Border { Background = (System.Windows.Media.Brush)FindResource("Theme.SurfaceAlt"), BorderBrush = (System.Windows.Media.Brush)FindResource("Theme.Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Margin = new Thickness(0, 12, 0, 0) };
        var licStack = new StackPanel();
        licStack.Children.Add(new TextBlock { Text = $"RAVEX v{CurrentAppVersion}  ·  {LicenseManager.MaskCode(_activeCode)}", Foreground = (System.Windows.Media.Brush)FindResource("Theme.Accent"), FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11 });
        licStack.Children.Add(new TextBlock { Text = $"Device: {_licenseManager.DeviceName} ({_licenseManager.DeviceId[..12]}…)", Foreground = secBrush, FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
        licStack.Children.Add(new TextBlock { Text = $"IP: {_licenseInfo.CurrentIp}  ·  IP Lock: {(_licenseInfo.LockIp ? "ON" : "OFF")}", Foreground = secBrush, FontSize = 11, Margin = new Thickness(0, 2, 0, 6) });
        var signOut = new System.Windows.Controls.Button { Content = "Clear Local Code & Exit", Style = (Style)FindResource("ToolBtn"), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        signOut.Click += (_, _) => { _licenseManager.ClearLocalLicense(); System.Windows.Application.Current.Shutdown(); };
        licStack.Children.Add(signOut);
        licBox.Child = licStack;
        stack.Children.Add(licBox);

        ShowDrawer("SETTINGS & THEMES", stack);
    }

    private void ApplyAccentTheme(string name)
    {
        var (accent, soft) = name switch
        {
            "Blue" => ("#FF3B82F6", "#223B82F6"),
            "Crimson" => ("#FFEF4444", "#22EF4444"),
            "Violet" => ("#FFA855F7", "#22A855F7"),
            "Amber" => ("#FFF59E0B", "#22F59E0B"),
            "Stealth" => ("#FFCBD5E1", "#22CBD5E1"),
            _ => ("#FF32CD32", "#1F32CD32")
        };

        var res = System.Windows.Application.Current.Resources;
        void Set(string k, string h) => res[k] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(h));
        Set("Theme.Accent", accent);
        Set("Theme.AccentSoft", soft);
        Set("Theme.AppBackground", "#FF0C0F0E");
        Set("Theme.AppBorder", "#FF24302A");
        Set("Theme.Surface", "#FF131816");
        Set("Theme.SurfaceAlt", "#FF1B221E");
        Set("Theme.SurfaceHover", "#FF242E29");
        Set("Theme.DialogBackground", "#FF121715");
        Set("Theme.Input", "#FF181F1C");
        Set("Theme.Border", "#FF26322C");
        Set("Theme.TextPrimary", "#FFEEF3F0");
        Set("Theme.TextSecondary", "#FFB8C8C0");
        Set("Theme.TextMuted", "#FF7F9389");
    }

    private static void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, true);
            if (key == null) return;
            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe)) key.SetValue(AutoStartValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AutoStartValueName, false);
            }
        }
        catch { }
    }

    #endregion

    #region Settings Persistence

    private void LoadSettings()
    {
        if (!File.Exists(_settingsFilePath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsFilePath));
            if (loaded != null) _settings = loaded;
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(_settingsFilePath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    #endregion
}
