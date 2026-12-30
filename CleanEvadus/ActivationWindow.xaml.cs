using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CleanEvadus;

public partial class ActivationWindow : Window
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly LicenseManager _licenseManager;

    public string? VerifiedCode { get; private set; }
    public LicenseVerifyResult? VerifiedResult { get; private set; }

    public ActivationWindow(LicenseManager licenseManager, string? prefillCode = null)
    {
        InitializeComponent();
        _licenseManager = licenseManager;

        string shortId = _licenseManager.DeviceId.Length > 10 ? _licenseManager.DeviceId[..10] : _licenseManager.DeviceId;
        DevicePillText.Text = $"{_licenseManager.DeviceName} · {shortId}… · Checking IP";

        if (!string.IsNullOrWhiteSpace(prefillCode))
        {
            CodeTextBox.Text = prefillCode;
        }

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        };

        Loaded += async (_, _) =>
        {
            PlayEntranceAnimation();
            CodeTextBox.Focus();
            CodeTextBox.SelectAll();

            string? ip = await _licenseManager.GetPublicIpAsync();
            DevicePillText.Text = $"{_licenseManager.DeviceName} · {shortId}… · {(ip ?? "Online")}";
        };
    }

    private void PlayEntranceAnimation()
    {
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void PlayErrorShake()
    {
        var shake = new DoubleAnimationUsingKeyFrames();
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(-8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(45))));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95))));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(145))));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195))));
        shake.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250))));
        CardTranslate.BeginAnimation(TranslateTransform.XProperty, shake);
        InputBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
    }

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                CodeTextBox.Text = System.Windows.Clipboard.GetText().Trim().ToUpperInvariant();
                CodeTextBox.CaretIndex = CodeTextBox.Text.Length;
                CodeTextBox.Focus();
            }
        }
        catch { }
    }

    private async void CopyIdButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(_licenseManager.DeviceId);
            CopyIdButton.Content = "Copied!";
            await Task.Delay(1200);
            CopyIdButton.Content = "Copy ID";
        }
        catch { }
    }

    private void CodeTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        InputBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x32, 0xCD, 0x32));
    }

    private void CodeTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        InputBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x36, 0x30));
    }

    private async void CodeTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await VerifyAndUnlockAsync();
        }
    }

    private async void ActivateButton_Click(object sender, RoutedEventArgs e)
    {
        await VerifyAndUnlockAsync();
    }

    private async Task VerifyAndUnlockAsync()
    {
        string code = CodeTextBox.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x6B));
            StatusText.Text = "Please enter an access code.";
            PlayErrorShake();
            return;
        }

        ActivateButton.IsEnabled = false;
        ActivateButton.Content = "Verifying...";
        StatusDot.Fill = System.Windows.Media.Brushes.Orange;
        StatusText.Foreground = System.Windows.Media.Brushes.LightGray;
        StatusText.Text = "Checking access code, device fingerprint, and IP...";

        var result = await _licenseManager.VerifyAsync(code);

        if (result.Ok)
        {
            StatusDot.Fill = System.Windows.Media.Brushes.LimeGreen;
            InputBorder.BorderBrush = System.Windows.Media.Brushes.LimeGreen;
            StatusText.Foreground = System.Windows.Media.Brushes.LimeGreen;
            StatusText.Text = "✔ Authorized — launching RAVEX...";
            ActivateButton.Content = "✔ Unlocked";
            VerifiedCode = code;
            VerifiedResult = result;
            await Task.Delay(320);
            DialogResult = true;
            Close();
        }
        else
        {
            StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
            StatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x6B));
            StatusText.Text = result.Message;
            PlayErrorShake();
            ActivateButton.IsEnabled = true;
            ActivateButton.Content = "Verify & Unlock RAVEX";
        }
    }
}
