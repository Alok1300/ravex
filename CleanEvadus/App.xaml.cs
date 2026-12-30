using System;
using System.IO;
using System.Windows;

namespace CleanEvadus;

public partial class App : System.Windows.Application
{
    public static string AppDataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RAVEX");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Directory.CreateDirectory(AppDataFolder);

        var licenseManager = new LicenseManager(AppDataFolder);

        // Try silent verification using cached (DPAPI-protected) code first
        string? cachedCode = licenseManager.LoadCachedCode();
        if (!string.IsNullOrWhiteSpace(cachedCode))
        {
            var autoResult = await licenseManager.VerifyAsync(cachedCode);
            if (autoResult.Ok)
            {
                LaunchMainWindow(licenseManager, cachedCode, autoResult);
                return;
            }
        }

        // Otherwise show the capture-excluded Activation Window
        var activationWindow = new ActivationWindow(licenseManager, cachedCode);
        bool? activated = activationWindow.ShowDialog();
        if (activated == true && activationWindow.VerifiedResult != null && !string.IsNullOrWhiteSpace(activationWindow.VerifiedCode))
        {
            LaunchMainWindow(licenseManager, activationWindow.VerifiedCode, activationWindow.VerifiedResult);
        }
        else
        {
            Shutdown();
        }
    }

    private void LaunchMainWindow(LicenseManager licenseManager, string code, LicenseVerifyResult result)
    {
        var mainWindow = new MainWindow(licenseManager, code, result);
        MainWindow = mainWindow;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        mainWindow.Show();
    }
}
