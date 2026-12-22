# Builds the Windows setup: dist\DeskPanel-Setup-<version>.exe  (needs the .NET SDK and Inno Setup 6)
#   .\build-windows.ps1 [-Apk path\to\DeskPanel.apk] [-BuildApk -Signing C:\path\signing.properties] [-Version 1.8]
param(
    [string]$Version,
    [string]$Apk,                 # phone app to ship inside the setup (served by the agent at /app)
    [switch]$BuildApk,            # build it first with Gradle (needs the Android SDK and your signing properties)
    [string]$Signing,             # signing.properties for the release build (keep it outside the repository)
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$agent = Join-Path $dist 'agent'
if (-not $Version) {
    $Version = (Select-String -Path (Join-Path $root 'android\app\build.gradle.kts') -Pattern 'versionName\s*=\s*"([^"]+)"').Matches[0].Groups[1].Value
}
if ($BuildApk) {
    if (-not $Signing) { throw '-BuildApk needs -Signing <signing.properties>' }
    Push-Location (Join-Path $root 'android')
    try { & .\gradlew.bat :app:assembleRelease "-Pdeskpanel.signing=$($Signing -replace '\\','/')"; if ($LASTEXITCODE) { throw 'gradle failed' } } finally { Pop-Location }
    $Apk = Join-Path $root 'android\app\build\outputs\apk\release\app-release.apk'
}
if (-not $SkipPublish) {
    # nothing is deleted: the last build is moved aside
    if (Test-Path $agent) {
        $old = New-Item -ItemType Directory -Force (Join-Path $dist 'old-builds')
        Move-Item -LiteralPath $agent -Destination (Join-Path $old ('agent-{0:yyyyMMdd-HHmmss-fff}' -f (Get-Date)))
    }
    dotnet publish (Join-Path $root 'agent\DeckAgent') -c Release -r win-x64 --self-contained -p:DebugType=none -p:DebugSymbols=false -o $agent --nologo -v q
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }
}
# the desktop app (Rust); without it DeskPanel opens in the browser
if (-not $SkipPublish) {
    if (-not (Select-String -Path (Join-Path $root 'setup-window\Cargo.toml') -SimpleMatch "version = `"$Version`"" -Quiet)) {
        throw "setup-window\Cargo.toml does not say version $Version"
    }
    if (Get-Command cargo -ErrorAction SilentlyContinue) {
        # keep local paths (and with them the user name) out of the program: Rust panic locations,
        # __FILE__ in C code, and the path of the debug file the linker notes down
        $env:CARGO_ENCODED_RUSTFLAGS = @("--remap-path-prefix=$env:USERPROFILE=~", "--remap-path-prefix=$root=.",
            '-Clink-arg=/PDBALTPATH:%_PDB%') -join [char]0x1f
        $env:CFLAGS = "/d1trimfile:$env:USERPROFILE\"
        cargo build --release --quiet --manifest-path (Join-Path $root 'setup-window\Cargo.toml')
        if ($LASTEXITCODE) { throw 'cargo build failed' }
        Copy-Item (Join-Path $root 'setup-window\target\release\DeskPanel.exe') $agent -Force
    }
    else { Write-Warning 'No Rust toolchain: the desktop app is left out, DeskPanel opens in the browser.' }
}
if ($Apk) { Copy-Item $Apk (Join-Path $agent 'DeskPanel.apk') -Force }
if (-not (Test-Path (Join-Path $agent 'DeskPanel.apk'))) { Write-Warning 'No DeskPanel.apk in the setup: the phone app download in the editor will not work. Pass -Apk.' }

# the list of what the setup installs: the uninstaller removes exactly these files and nothing else
$listFile = Join-Path $agent 'deskpanel-files.txt'
if (Test-Path $listFile) { Remove-Item $listFile -Force }
$base = (Resolve-Path $agent).Path.TrimEnd('\') + '\'
Get-ChildItem $agent -Recurse -File | ForEach-Object { $_.FullName.Substring($base.Length) } | Sort-Object |
    Set-Content -Path $listFile -Encoding UTF8

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it: winget install JRSoftware.InnoSetup' }
$check = Join-Path $root 'tools\check-private-paths.ps1'
# the setup is compressed, so what goes into it is checked before it is packed
powershell -NoProfile -ExecutionPolicy Bypass -File $check $agent
if ($LASTEXITCODE) { throw 'private paths in the program files' }
& $iscc "/DAppVersion=$Version" "/DSourceDir=$agent" "/DOutDir=$dist" (Join-Path $root 'installer\deskpanel.iss')
if ($LASTEXITCODE) { throw 'Inno Setup failed' }

$setup = Join-Path $dist "DeskPanel-Setup-$Version.exe"
powershell -NoProfile -ExecutionPolicy Bypass -File $check $setup
if ($LASTEXITCODE) { throw 'private paths in the setup' }
Get-FileHash $setup -Algorithm SHA256 | ForEach-Object { "{0}  {1}" -f $_.Hash.ToLower(), (Split-Path $_.Path -Leaf) }
