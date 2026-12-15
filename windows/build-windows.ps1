[CmdletBinding()]
param(
    [switch]$NoPackage
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$project = Join-Path $PSScriptRoot "LanMouse.App\LanMouse.App.csproj"

if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    $cargoBin = Join-Path $env:USERPROFILE ".cargo\bin"
    if (Test-Path (Join-Path $cargoBin "cargo.exe")) {
        $env:PATH = "$cargoBin;$env:PATH"
    }
}
if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    throw "Rust and Cargo are required. Install the stable Rust toolchain, then reopen PowerShell."
}

$dotnetSdks = if (Get-Command dotnet -ErrorAction SilentlyContinue) { dotnet --list-sdks } else { @() }
if (-not ($dotnetSdks | Where-Object { $_ -match '^10\.' })) {
    throw ".NET 10 SDK and the Windows App SDK are required. Install the .NET 10 SDK, then reopen PowerShell."
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
$vsPath = if (Test-Path $vswhere) {
    & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
}
if (-not $vsPath) {
    throw "Visual Studio C++ build tools are required to compile the Rust Windows engine."
}
$devCmd = Join-Path $vsPath "Common7\Tools\VsDevCmd.bat"
if (-not (Test-Path $devCmd)) {
    throw "Could not find VsDevCmd.bat in the Visual Studio installation."
}
$msbuild = Join-Path $vsPath "MSBuild\Current\Bin\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    throw "Could not find MSBuild.exe in the Visual Studio installation."
}

$rustBuild = "call `"$devCmd`" -arch=x64 -host_arch=x64 -no_logo && cargo build --release --no-default-features --bin lan-mouse"
Push-Location $repoRoot
try { & $env:ComSpec /d /s /c $rustBuild }
finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw "Rust engine build failed with exit code $LASTEXITCODE." }

$packageMode = if ($NoPackage) { "None" } else { "MSIX" }
$generatePackage = if ($NoPackage) { "false" } else { "true" }
$appxPackage = if ($NoPackage) { "false" } else { "true" }
$msixTooling = if ($NoPackage) { "false" } else { "true" }
$publishProfile = if ($NoPackage) { "" } else { "Properties\PublishProfiles\win10-x64.pubxml" }
$publish = "call `"$devCmd`" -arch=x64 -host_arch=x64 -no_logo && `"$msbuild`" `"$project`" /restore /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:WindowsPackageType=$packageMode /p:AppxPackage=$appxPackage /p:GenerateAppxPackageOnBuild=$generatePackage /p:EnableMsixTooling=$msixTooling /p:PublishProfile=$publishProfile /p:WindowsAppSDKSelfContained=true /verbosity:minimal"
& $env:ComSpec /d /s /c $publish
if ($LASTEXITCODE -ne 0) { throw "Windows app publish failed with exit code $LASTEXITCODE." }
