using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;

namespace SCANiD.Setup;

public partial class MainWindow : Window
{
    private const string AppName = "SCANiD Remote Support";
    private const string ExeName = "UltraRemote.Client.exe";
    private readonly string _installDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SCANiDRemoteSupport");

    public MainWindow()
    {
        InitializeComponent();
        InstallPathBox.Text = _installDir;
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        InstallButton.IsEnabled = false;
        CancelButton.IsEnabled = false;

        try
        {
            StatusLabel.Text = "Stopping any running instances...";
            foreach (var proc in Process.GetProcessesByName("UltraRemote.Client"))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            await Task.Delay(300);

            Directory.CreateDirectory(_installDir);
            InstallProgress.Value = 20;

            StatusLabel.Text = "Extracting application files...";
            var asm = Assembly.GetExecutingAssembly();
            var payloads = new[]
            {
                ("payload.UltraRemote.Client.exe", "UltraRemote.Client.exe"),
                ("payload.uninstall.cmd", "uninstall.cmd")
            };

            for (int i = 0; i < payloads.Length; i++)
            {
                var (resName, fileName) = payloads[i];
                using var stream = asm.GetManifestResourceStream(resName)
                    ?? throw new InvalidOperationException($"Missing embedded resource: {resName}");
                using var fs = File.Create(Path.Combine(_installDir, fileName));
                await stream.CopyToAsync(fs);
                InstallProgress.Value = 20 + ((i + 1) * 50 / payloads.Length);
            }

            string targetExe = Path.Combine(_installDir, ExeName);

            StatusLabel.Text = "Creating shortcuts...";
            if (DesktopShortcutCheck.IsChecked == true)
            {
                string desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    $"{AppName}.lnk");
                CreateShortcut(desktopLnk, targetExe, _installDir);
            }

            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                AppName);
            Directory.CreateDirectory(startMenuDir);
            CreateShortcut(Path.Combine(startMenuDir, $"{AppName}.lnk"), targetExe, _installDir);
            InstallProgress.Value = 85;

            StatusLabel.Text = "Registering application...";
            RegisterUninstaller(targetExe);
            InstallProgress.Value = 100;
            StatusLabel.Text = "Installation complete!";

            if (LaunchAfterCheck.IsChecked == true)
            {
                Process.Start(new ProcessStartInfo(targetExe)
                {
                    WorkingDirectory = _installDir,
                    UseShellExecute = true
                });
            }

            MessageBox.Show(this, $"{AppName} has been installed successfully.", "Setup Complete",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Error: {ex.Message}";
            MessageBox.Show(this, $"Installation failed:\n{ex.Message}", "Setup Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            InstallButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            Arguments = $"-NoProfile -WindowStyle Hidden -Command \"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{shortcutPath}');$s.TargetPath='{targetPath}';$s.WorkingDirectory='{workingDir}';$s.Description='{AppName}';$s.Save()\"",
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(5000);
    }

    private void RegisterUninstaller(string targetExe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SCANiDRemoteSupport");
        key.SetValue("DisplayName", AppName);
        key.SetValue("Publisher", "SCANiD SYSTEMS PVT. LTD.");
        key.SetValue("DisplayVersion", "1.0.0");
        key.SetValue("InstallLocation", _installDir);
        key.SetValue("UninstallString", $"\"{Path.Combine(_installDir, "uninstall.cmd")}\"");
        key.SetValue("DisplayIcon", targetExe);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();
}
