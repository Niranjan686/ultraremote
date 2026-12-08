$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$ClientDir = Join-Path $Root "publish\client"
$OutExe = Join-Path $Root "publish\SCANiD-Remote-Setup.exe"
$StageDir = Join-Path $PSScriptRoot "stage"
$SedPath = Join-Path $PSScriptRoot "setup.sed"

if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

Copy-Item (Join-Path $ClientDir "UltraRemote.Client.exe") $StageDir
Copy-Item (Join-Path $ClientDir "UltraRemote.Client.dll") $StageDir
Copy-Item (Join-Path $ClientDir "UltraRemote.Client.deps.json") $StageDir
Copy-Item (Join-Path $ClientDir "UltraRemote.Client.runtimeconfig.json") $StageDir
Copy-Item (Join-Path $PSScriptRoot "install.ps1") $StageDir
Copy-Item (Join-Path $PSScriptRoot "install.cmd") $StageDir
Copy-Item (Join-Path $PSScriptRoot "uninstall.cmd") $StageDir

$sed = @"
[Version]
Class=IEXPRESS
SEDVersion=3
[Options]
PackagePurpose=InstallApp
ShowInstallProgramWindow=0
HideExtractAnimation=0
UseLongFileName=1
InsideCompressed=0
CAB_FixedSize=0
CAB_ResvCodeSigning=0
RebootMode=N
InstallPrompt=Install SCANiD Remote Support on this computer?
DisplayLicense=
FinishMessage=
TargetName=$OutExe
FriendlyName=SCANiD Remote Support Setup
AppLaunched=cmd /c install.cmd
PostInstallCmd=<None>
AdminQuietInstCmd=
UserQuietInstCmd=
SourceFiles=SourceFiles
[SourceFiles]
SourceFiles0=$StageDir
[SourceFiles0]
%FILE0%=
%FILE1%=
%FILE2%=
%FILE3%=
%FILE4%=
%FILE5%=
%FILE6%=
[Strings]
FILE0=UltraRemote.Client.exe
FILE1=UltraRemote.Client.dll
FILE2=UltraRemote.Client.deps.json
FILE3=UltraRemote.Client.runtimeconfig.json
FILE4=install.ps1
FILE5=install.cmd
FILE6=uninstall.cmd
"@

Set-Content -Path $SedPath -Value $sed -Encoding ASCII
$proc = Start-Process -FilePath "iexpress.exe" -ArgumentList "/N `"$SedPath`"" -Wait -PassThru
if ($proc.ExitCode -ne 0 -or -not (Test-Path $OutExe)) {
    throw "IExpress failed with exit code $($proc.ExitCode)"
}

Write-Output "Created setup installer: $OutExe"
