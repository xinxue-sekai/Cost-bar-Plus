# Build from a Windows x64 PowerShell prompt. See README.md for examples.
[CmdletBinding()]
param(
    [string]$OcrSource,
    [switch]$Offline,
    [switch]$Test,
    [switch]$UiTests,
    [switch]$RustTests,
    [ValidateRange(1,64)][int]$Jobs = 5
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -and $PSVersionTable.PSEdition -eq 'Core') { throw 'Windows x64 is required.' }
if (![Environment]::Is64BitProcess) { throw 'Run the 64-bit version of PowerShell.' }
if ($OcrSource) { $OcrSource = (Resolve-Path -LiteralPath $OcrSource).Path }
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (!(Test-Path -LiteralPath $csc)) { throw '.NET Framework 4.8 compiler not found.' }
if (!(Get-Command cargo.exe -ErrorAction SilentlyContinue)) { throw 'Install stable Rust for x86_64-pc-windows-msvc.' }

$root = $PSScriptRoot
$timer = Join-Path $root 'timer'
$build = Join-Path $root 'build'
$variant = if ($OcrSource) { 'Cost-bar-Plus-local' } else { 'Cost-bar-Plus' }
$dist = Join-Path $root "dist\$variant"
$target = if ($env:CARGO_TARGET_DIR) {
    $configuredTarget = $env:CARGO_TARGET_DIR
    if (![IO.Path]::IsPathRooted($configuredTarget)) { $configuredTarget = Join-Path $timer $configuredTarget }
    [IO.Path]::GetFullPath($configuredTarget)
} else { Join-Path $timer 'target' }
$flags = @('/nologo','/utf8output','/codepage:65001','/optimize+','/platform:x64',
    '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.Core.dll')
$code = @(Get-ChildItem -LiteralPath "$root\src" -File -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
$fonts = "$timer\crates\ruler-app\assets\fonts"

function Invoke-TimerBuild {
    $old = @{}
    $settings = @{
        CARGO_PROFILE_RELEASE_LTO = 'false'
        CARGO_PROFILE_RELEASE_CODEGEN_UNITS = '16'
        CARGO_PROFILE_RELEASE_OPT_LEVEL = '2'
    }
    $options = @('--release','--locked','--target-dir',$target,'-j',"$Jobs")
    if ($Offline) { $options += '--offline' }
    Push-Location -LiteralPath $timer
    try {
        foreach ($name in $settings.Keys) {
            $old[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name,$settings[$name])
        }
        & cargo.exe build @options -p ruler-app --bin ruler-app
        if ($LASTEXITCODE) { throw 'Rust compilation failed.' }
        if ($RustTests) {
            & cargo.exe test @options -p ruler-app -p ruler-core -- --test-threads=1
            if ($LASTEXITCODE) { throw 'Rust tests failed.' }
        }
    } finally {
        foreach ($name in $old.Keys) { [Environment]::SetEnvironmentVariable($name,$old[$name]) }
        Pop-Location
    }
}

function Invoke-DesktopChecks {
    $testDir = Join-Path $build "tests-$variant"
    New-Item -ItemType Directory -Path $testDir -Force | Out-Null
    # Isolate any UI state, scratch files and settings from an existing installation.
    foreach ($item in 'fonts','icons','maa_resource','FastRec.dll') {
        Copy-Item -LiteralPath "$dist\$item" -Destination $testDir -Recurse -Force
    }
    $cases = @()
    if ($Test) {
        $cases += @('BurstTests','CardIdentityTests','SkillEdgeTests','DeploymentTests',
            'MapTests','Tests','BattleTests','ResultVisionTests','SaveQueueTests')
    }
    if ($UiTests) { $cases += @('ControlTests','UITests') }
    foreach ($case in $cases) {
        $entry = if ($case -eq 'Tests') { 'Checks' } else { $case }
        $exe = "$testDir\$case.exe"
        & $csc @flags "/main:$entry" "/out:$exe" @code "$root\tests\$case.cs"
        if ($LASTEXITCODE) { throw "Test compilation failed: $case" }
        $params = @{
            FilePath=$exe
            WorkingDirectory=$testDir
            WindowStyle='Hidden'
            PassThru=$true
            RedirectStandardOutput="$testDir\$case.txt"
            RedirectStandardError="$testDir\$case.err"
        }
        if ($case -eq 'ResultVisionTests') { $params.ArgumentList = 'maa_resource' }
        $process = Start-Process @params
        if (!$process.WaitForExit(90000)) {
            $process.Kill()
            throw "Test timeout: $case"
        }
        if ($process.ExitCode) {
            Get-Content "$testDir\$case.txt","$testDir\$case.err" -Encoding UTF8
            throw "Test failed: $case"
        }
        Write-Host "PASS $case"
    }
}

Push-Location -LiteralPath $root
try {
    New-Item -ItemType Directory -Path $build,$dist,"$dist\fonts","$dist\calibration","$dist\timer-locales" -Force | Out-Null
    & "$root\tools\prepare-ocr.ps1" -OutputDir "$dist\maa_resource" -OcrSource $OcrSource -Offline:$Offline
    Copy-Item -LiteralPath "$root\native\LICENSE-MaaCommonAssets.txt" -Destination "$dist\maa_resource" -Force
    & "$root\native\build.cmd" $build
    if ($LASTEXITCODE) { throw 'MSVC build failed. Check the Desktop development with C++ workload.' }
    & $csc @flags /t:winexe "/win32icon:$root\assets\ruler.ico" "/out:$build\ruler-app.exe" @code
    if ($LASTEXITCODE) { throw 'WinForms build failed.' }
    Invoke-TimerBuild
    Copy-Item -LiteralPath "$build\FastRec.dll","$build\ruler-app.exe" -Destination $dist -Force
    Copy-Item -LiteralPath "$target\release\ruler-app.exe" -Destination "$dist\ruler-timer.exe" -Force
    Copy-Item -LiteralPath "$root\LICENSE","$root\THIRD_PARTY.md","$root\docs\使用说明.md","$root\assets\OBS-clock.html" -Destination $dist -Force
    Copy-Item -LiteralPath "$timer\icons","$timer\LICENSES" -Destination $dist -Recurse -Force
    Copy-Item -Path "$fonts\*.ttf","$fonts\*.txt" -Destination "$dist\fonts" -Force
    Copy-Item -Path "$timer\ruler\locales\*.json" -Destination "$dist\timer-locales" -Force
    if (!(Test-Path -LiteralPath "$dist\config.json")) {
        Copy-Item -LiteralPath "$root\assets\config.default.json" -Destination "$dist\config.json"
    }
    if (!(Test-Path -LiteralPath "$dist\calibration\standard_30f.json")) {
        Copy-Item -LiteralPath "$root\assets\calibration\standard_30f.json" -Destination "$dist\calibration"
    }
    if ($Test -or $UiTests) { Invoke-DesktopChecks }
    Write-Host "Build OK: $dist\ruler-app.exe"
} finally {
    Pop-Location
}
