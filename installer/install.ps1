$ErrorActionPreference = "Stop"

$AppName = "SCANiD Remote Support"
$ExeName = "UltraRemote.Client.exe"
$InstallDir = Join-Path $env:LOCALAPPDATA "SCANiDRemoteSupport"
$SourceDir = Split-Path -Parent $MyInvocation.MyCommand.Path

# Ensure .NET 10 Windows Desktop Runtime is present
$desktopRuntimeBase = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.WindowsDesktop.App"
$hasNet10 = $false
if (Test-Path $desktopRuntimeBase) {
    $hasNet10 = (Get-ChildItem $desktopRuntimeBase -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "10.*" }).Count -gt 0
}

if (-not $hasNet10) {
    Add-Type -AssemblyName PresentationFramework
    $res = [System.Windows.MessageBox]::Show(
        "$AppName requires the .NET 10 Desktop Runtime (x64).`n`nWould you like to open the Microsoft download page now?",
        $AppName,
        [System.Windows.MessageBoxButton]::YesNo,
        [System.Windows.MessageBoxImage]::Warning
    )
    if ($res -eq [System.Windows.MessageBoxResult]::Yes) {
        Start-Process "https://dotnet.microsoft.com/en-us/download/dotnet/10.0"
    }
    exit 1
}

# Stop running instance if open
Get-Process -Name "UltraRemote.Client" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

# Copy application files
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$files = @(
    "UltraRemote.Client.exe",
    "UltraRemote.Client.dll",
    "UltraRemote.Client.deps.json",
    "UltraRemote.Client.runtimeconfig.json",
    "uninstall.cmd"
)
foreach ($f in $files) {
    $src = Join-Path $SourceDir $f
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination (Join-Path $InstallDir $f) -Force
    }
}

$TargetExe = Join-Path $InstallDir $ExeName
$WshShell = New-Object -ComObject WScript.Shell

# Desktop Shortcut
$DesktopShortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "$AppName.lnk"
$sc1 = $WshShell.CreateShortcut($DesktopShortcut)
$sc1.TargetPath = $TargetExe
$sc1.WorkingDirectory = $InstallDir
$sc1.Description = "SCANiD Remote Support"
$sc1.Save()

# Start Menu Shortcut
$StartMenuDir = Join-Path ([Environment]::GetFolderPath("Programs")) $AppName
New-Item -ItemType Directory -Force -Path $StartMenuDir | Out-Null
$StartShortcut = Join-Path $StartMenuDir "$AppName.lnk"
$sc2 = $WshShell.CreateShortcut($StartShortcut)
$sc2.TargetPath = $TargetExe
$sc2.WorkingDirectory = $InstallDir
$sc2.Description = "SCANiD Remote Support"
$sc2.Save()

# Register in Windows Installed Apps (Current User)
$RegPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SCANiDRemoteSupport"
New-Item -Path $RegPath -Force | Out-Null
Set-ItemProperty -Path $RegPath -Name "DisplayName" -Value $AppName
Set-ItemProperty -Path $RegPath -Name "Publisher" -Value "SCANiD SYSTEMS PVT. LTD."
Set-ItemProperty -Path $RegPath -Name "DisplayVersion" -Value "1.0.0"
Set-ItemProperty -Path $RegPath -Name "InstallLocation" -Value $InstallDir
Set-ItemProperty -Path $RegPath -Name "UninstallString" -Value "`"$(Join-Path $InstallDir 'uninstall.cmd')`""
Set-ItemProperty -Path $RegPath -Name "DisplayIcon" -Value $TargetExe
Set-ItemProperty -Path $RegPath -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $RegPath -Name "NoRepair" -Value 1 -Type DWord

# Launch app after install
Start-Process -FilePath $TargetExe -WorkingDirectory $InstallDir
