# Release build of the Windows app: publishes the self-contained package, checks it against publish-manifest.txt and
# builds the Setup.exe with Inno Setup 6. No machine-specific paths; .NET telemetry off.
# Usage:  .\build.ps1 [-OutputDir <folder>] [-Fingerprint <file>] [-WriteFingerprint <file>] [-PackageOnly]
#   -OutputDir         where Medientagger-Setup-<version>.exe goes (default: out\ next to this script)
#   -Fingerprint       package.sha256 of the tested package: the build stops if any file of the package, the .NET SDK
#                      or, for a Setup.exe, the Inno Setup version differs
#   -WriteFingerprint  writes package.sha256 of this package (SHA-256 of every file, with the .NET SDK and Inno Setup
#                      versions)
#   -PackageOnly       publish and check the package, no Setup.exe
# Inno Setup: -Iscc <path to ISCC.exe>, else the usual install folders, else ISCC.exe on PATH.
# .NET SDK: the one windows-app\global.json names, wherever the script is started from.
param([string]$OutputDir = (Join-Path $PSScriptRoot 'out'), [string]$Fingerprint, [string]$WriteFingerprint,
    [switch]$PackageOnly, [string]$Iscc)

# 'Continue': Windows PowerShell 5.1 turns stderr lines of native programs into errors; exit codes are checked instead.
$ErrorActionPreference = 'Continue'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$here = $PSScriptRoot

function Stop-Build([string]$message) { Write-Host "BUILD FAILED: $message"; exit 1 }

# dotnet takes global.json (the .NET SDK of the tested package) from its working folder and the folders above it, not
# from the project file, so it always runs in this folder - also when the script is started from somewhere else.
function Invoke-Dotnet {
    Push-Location $here
    try { & dotnet @args } finally { Pop-Location }
}

function Find-Iscc {
    $candidates = @($Iscc, (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'))
    foreach ($pf in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) { if ($pf) { $candidates += Join-Path $pf 'Inno Setup 6\ISCC.exe' } }
    $found = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $found) { $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue; if ($cmd) { $found = $cmd.Source } }
    return $found
}

# The version of Inno Setup from its preprocessor (ISCC.exe has no version resource): a script compiled without output.
function Get-InnoVersion([string]$compiler) {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('inno-version-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $dir | Out-Null
    try {
        $script = Join-Path $dir 'version.iss'
        [IO.File]::WriteAllText($script, (@('#define V Ver',
                    '#pragma message "inno-version " + Str(V >> 24) + "." + Str((V >> 16) & 0xFF) + "." + Str((V >> 8) & 0xFF)',
                    '[Setup]', 'AppName=x', 'AppVersion=1', 'DefaultDirName={tmp}\x', 'OutputDir=.') -join "`r`n"))
        $out = & $compiler '/O-' $script 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0 -and $out -match 'inno-version (\d+\.\d+\.\d+)') { return $Matches[1] }
        Stop-Build "no Inno Setup version from $compiler"
    }
    finally { Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue }
}

# SHA-256 of every file of the package, sorted by path, plus the SDK version that built it (the same sources give the
# same files only with the same compiler) and the Inno Setup version that wraps it into the Setup.exe.
function Get-PackageLines([string]$stage, [string[]]$files, [string]$inno, [string]$sdk) {
    $lines = @("# sdk $sdk")
    if ($inno) { $lines += "# inno $inno" }
    foreach ($f in $files) {
        $hash = (Get-FileHash (Join-Path $stage $f) -Algorithm SHA256).Hash.ToLowerInvariant()
        $lines += "$hash  $f"
    }
    return , $lines
}

$version = (Select-Xml -Path (Join-Path $here 'Directory.Build.props') -XPath '//Version').Node.InnerText
if ($version -notmatch '^\d+\.\d+\.\d+$') { Stop-Build "no valid <Version> in Directory.Build.props: '$version'" }
# The .NET SDK that builds the package: the one global.json names; checked against the tested package before building.
$sdkOut = (Invoke-Dotnet --version 2>&1 | ForEach-Object { "$_" } | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $sdkOut -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { Stop-Build "no .NET SDK as named in windows-app\global.json:`n$sdkOut" }
$sdk = $sdkOut
Write-Host ".NET SDK $sdk"
if ($Fingerprint) {
    $testedSdk = @([IO.File]::ReadAllLines($Fingerprint) | Where-Object { $_ -like '# sdk *' })
    if ($testedSdk -notcontains "# sdk $sdk") {
        Stop-Build ".NET SDK $sdk, but the tested package names $(if ($testedSdk) { $testedSdk -join ', ' } else { 'no .NET SDK version' })"
    }
}
# Not named $iscc: PowerShell variable names ignore case, so that would overwrite the parameter -Iscc.
$compilerExe = $null
$inno = $null
if (-not $PackageOnly -or $WriteFingerprint) {
    if ($Iscc -and -not (Test-Path $Iscc)) { Stop-Build "-Iscc: no file $Iscc" }
    $compilerExe = Find-Iscc
    if (-not $compilerExe) { Stop-Build 'Inno Setup 6 (ISCC.exe) not found - pass -Iscc <path>' }
    $inno = Get-InnoVersion $compilerExe
    Write-Host "Inno Setup $inno ($compilerExe)"
}
# A Setup.exe of the tested package needs the Inno Setup it was tested with: checked before anything is built.
if ($Fingerprint -and -not $PackageOnly) {
    $testedInno = @([IO.File]::ReadAllLines($Fingerprint) | Where-Object { $_ -like '# inno *' })
    if ($testedInno -notcontains "# inno $inno") {
        Stop-Build "Inno Setup $inno, but the tested package names $(if ($testedInno) { $testedInno -join ', ' } else { 'no Inno Setup version' })"
    }
}

New-Item -ItemType Directory -Force $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$stage = Join-Path $OutputDir 'package'
$list = Join-Path $OutputDir 'package.files'
try {
    # An empty folder: dotnet publish never deletes stale files from an existing output.
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
    # RestoreLockedMode: a lock file that drifted from the project files stops the build (NU1004).
    $publishArgs = @((Join-Path $here 'src\Medientagger.App\Medientagger.App.csproj'), '-c', 'Release', '-r', 'win-x64',
        '--self-contained', 'true', '-o', $stage, '-p:DebugType=none', '-p:DebugSymbols=false', '-p:RestoreLockedMode=true')
    Invoke-Dotnet publish @publishArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { Stop-Build "dotnet publish ended with $LASTEXITCODE" }

    $files = @(Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1).Replace('\', '/') } | Sort-Object)
    # Never ship debug or test leftovers.
    $bad = @($files | Where-Object { $_ -match '(?i)\.(pdb|cs|csproj|xml|log)$|test|xunit|TestResults' })
    if ($bad.Count -gt 0) { Stop-Build ("files not allowed in the package:`n  " + ($bad -join "`n  ")) }
    # Exactly the committed content list.
    $expected = @([IO.File]::ReadAllLines((Join-Path $here 'publish-manifest.txt')) | Where-Object { $_ })
    $diff = @(Compare-Object $expected $files)
    if ($diff.Count -gt 0) {
        $lines = $diff | ForEach-Object { if ($_.SideIndicator -eq '=>') { "  new:     $($_.InputObject)" } else { "  missing: $($_.InputObject)" } }
        Stop-Build ("package differs from publish-manifest.txt:`n" + ($lines -join "`n"))
    }

    $package = Get-PackageLines $stage $files $inno $sdk
    if ($WriteFingerprint) {
        [IO.File]::WriteAllText($WriteFingerprint, (($package -join "`n") + "`n"))
        Write-Host "Fingerprint written: $WriteFingerprint ($($files.Count) files)"
    }
    if ($Fingerprint) {
        $tested = @([IO.File]::ReadAllLines($Fingerprint) | Where-Object { $_ })
        $built = $package
        # without a Setup.exe the Inno Setup version does not matter
        if ($PackageOnly) { $tested = @($tested | Where-Object { $_ -notlike '# inno *' }); $built = @($package | Where-Object { $_ -notlike '# inno *' }) }
        $diff = @(Compare-Object $tested $built)
        if ($diff.Count -gt 0) {
            $lines = $diff | ForEach-Object { if ($_.SideIndicator -eq '=>') { "  built:  $($_.InputObject)" } else { "  tested: $($_.InputObject)" } }
            Stop-Build ("package differs from the tested package ($Fingerprint):`n" + ($lines -join "`n"))
        }
        Write-Host "Package equals the tested package: $($files.Count) files"
    }
    if ($PackageOnly) { Write-Host "Package checked: $($files.Count) files"; exit 0 }

    # The content list goes into the program folder as medientagger.files: an update removes exactly the files of the
    # previous version that the new one no longer has.
    [IO.File]::WriteAllText($list, (($files -join "`r`n") + "`r`n"))
    & $compilerExe '/Q' "/DAppVersion=$version" "/DAppFiles=$stage" "/DFileListSource=$list" "/DOutputDir=$OutputDir" (Join-Path $here 'installer\Medientagger.iss')
    if ($LASTEXITCODE -ne 0) { Stop-Build "ISCC ended with $LASTEXITCODE" }
    $setup = Join-Path $OutputDir "Medientagger-Setup-$version.exe"
    Write-Host "Installer: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)"
    Write-Host "SHA256: $((Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant())"
    exit 0
}
finally {
    foreach ($p in @($stage, $list)) { if (Test-Path $p) { Remove-Item -Recurse -Force $p } }
}
