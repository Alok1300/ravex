using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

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

        DeviceNameText.Text = _licenseManager.DeviceName;
        DeviceIdText.Text = _licenseManager.DeviceId.Length > 16
            ? $"{_licenseManager.DeviceId[..16]}..."
            : _licenseManager.DeviceId;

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
            CodeTextBox.Focus();
            CodeTextBox.SelectAll();
            string? ip = await _licenseManager.GetPublicIpAsync();
            IpText.Text = ip ?? "Server-detected on verify";
        };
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

    private async System.Threading.Tasks.Task VerifyAndUnlockAsync()
    {
        string code = CodeTextBox.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            StatusText.Foreground = System.Windows.Media.Brushes.Salmon;
            StatusText.Text = "Please enter an access code.";
            return;
        }

        ActivateButton.IsEnabled = false;
        ActivateButton.Content = "Verifying with Supabase...";
        StatusText.Foreground = System.Windows.Media.Brushes.LightGray;
        StatusText.Text = "Checking access code, device ID, and IP...";

        var result = await _licenseManager.VerifyAsync(code);

        if (result.Ok)
        {
            StatusText.Foreground = System.Windows.Media.Brushes.LimeGreen;
            StatusText.Text = result.Message;
            VerifiedCode = code;
            VerifiedResult = result;
            DialogResult = true;
            Close();
        }
        else
        {
            StatusText.Foreground = System.Windows.Media.Brushes.Salmon;
            StatusText.Text = result.Message;
            if (!string.IsNullOrWhiteSpace(result.CurrentIp))
            {
                IpText.Text = result.CurrentIp;
            }
            ActivateButton.IsEnabled = true;
            ActivateButton.Content = "Verify & Unlock";
        }
    }
}
