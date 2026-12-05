# Build script for QuickLook.Plugin.SldDrawingViewer.
#
# The plugin is compiled with the Roslyn compiler (csc.exe) that ships with Visual Studio 2022 /
# its Build Tools, so there is no .NET SDK, MSBuild project or NuGet restore involved.
#
#   .\build.ps1                  compile the plugin into .\bin
#   .\build.ps1 -SelfTest        also compile and run the offline self test (add -SampleDir to scan samples)
#   .\build.ps1 -UiSmoke         also compile and run the UI smoke test in a real WPF window (add -SampleDir for samples)
#   .\build.ps1 -Package         also produce dist\QuickLook.Plugin.SldDrawingViewer.qlplugin
#   .\build.ps1 -Install         stop QuickLook, copy the plugin into its user plugin folder
#   .\build.ps1 -Install -Launch ... and start QuickLook again afterwards
[CmdletBinding()]
param(
    [switch]$SelfTest,
    [string[]]$SampleDir = @(),
    [switch]$UiSmoke,
    [switch]$Package,
    [switch]$Install,
    [switch]$Launch,
    [string]$QuickLookPath
)

$ErrorActionPreference = 'Stop'

$pluginName = 'QuickLook.Plugin.SldDrawingViewer'
$pluginDir = Join-Path $PSScriptRoot $pluginName
$binDir = Join-Path $PSScriptRoot 'bin'
$testBinDir = Join-Path $PSScriptRoot 'build\selftest'
$smokeBinDir = Join-Path $PSScriptRoot 'build\uismoke'
$distDir = Join-Path $PSScriptRoot 'dist'

function Find-Csc {
    $candidates = @()
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\Roslyn\csc.exe' 2>$null
        foreach ($f in @($found)) { if ($f -and (Test-Path -LiteralPath $f)) { $candidates += $f } }
    }
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) {
        if ($base) {
            $candidates += @(Get-ChildItem -Path (Join-Path $base 'Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe') -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
        }
    }
    foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { return $c } }
    throw 'csc.exe (Roslyn) was not found. Install "Visual Studio 2022 Build Tools" (workload: .NET desktop build tools) and retry.'
}

function Find-QuickLookCommon {
    $candidates = @()
    if ($QuickLookPath) {
        if (Test-Path -LiteralPath $QuickLookPath -PathType Container) {
            $candidates += (Join-Path $QuickLookPath 'QuickLook.Common.dll')
        } elseif ($QuickLookPath -like '*.dll') {
            $candidates += $QuickLookPath
        } else {
            $candidates += (Join-Path (Split-Path -Parent $QuickLookPath) 'QuickLook.Common.dll')
        }
    }
    $running = @(Get-Process -Name 'QuickLook' -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        try { $candidates += (Join-Path (Split-Path -Parent $running[0].MainModule.FileName) 'QuickLook.Common.dll') } catch { }
    }
    $candidates += (Join-Path $env:LOCALAPPDATA 'Programs\QuickLook\QuickLook.Common.dll')
    foreach ($c in $candidates) { if ($c -and (Test-Path -LiteralPath $c)) { return $c } }
    throw 'QuickLook.Common.dll was not found. Install QuickLook first, or pass -QuickLookPath <QuickLook folder>.'
}

function Get-FrameworkReferences {
    # Prefer the official reference assemblies when a .NET Framework targeting pack is installed;
    # otherwise fall back to the runtime copies (framework directory + GAC), which compile equally well.
    $names = 'mscorlib', 'System', 'System.Core', 'System.Xml', 'WindowsBase', 'PresentationCore', 'PresentationFramework', 'System.Xaml'
    $refRoot = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework'
    $latest = Get-ChildItem -Path $refRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^v\d+(\.\d+)*$' } |
        Sort-Object -Property { [version]$_.Name.TrimStart('v') } -Descending | Select-Object -First 1
    if ($latest) {
        $paths = @()
        $complete = $true
        foreach ($n in $names) {
            $p = Join-Path $latest.FullName "$n.dll"
            if (!(Test-Path -LiteralPath $p)) {
                $facade = Join-Path (Join-Path $latest.FullName 'Facades') "$n.dll"
                if (Test-Path -LiteralPath $facade) { $p = $facade } else { $complete = $false }
            }
            $paths += $p
        }
        if ($complete) { return $paths }
    }

    $fw = [Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()
    $gac = @(
        'WindowsBase, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35',
        'PresentationCore, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35',
        'PresentationFramework, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35',
        'System.Xaml, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089'
    ) | ForEach-Object { [Reflection.Assembly]::Load($_).Location }
    return @((Join-Path $fw 'mscorlib.dll'), (Join-Path $fw 'System.dll'), (Join-Path $fw 'System.Core.dll'), (Join-Path $fw 'System.Xml.dll')) + @($gac)
}

function Invoke-Csc {
    param([string]$Compiler, [string[]]$References, [string[]]$Sources, [string]$Out, [string]$Target, [string]$Main, [string]$Manifest)
    $dir = Split-Path -Parent $Out
    if (!(Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    $arguments = @('-noconfig', '-nologo', "-target:$Target", '-platform:anycpu', '-langversion:7.3',
        '-optimize+', '-deterministic+', '-warn:4', '-warnaserror+', '-codepage:65001', "-out:$Out")
    if ($Main) { $arguments += "-main:$Main" }
    if ($Manifest) { $arguments += "-win32manifest:$Manifest" }
    foreach ($r in $References) { $arguments += "-r:$r" }
    $arguments += $Sources
    & $Compiler @arguments
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed (exit code $LASTEXITCODE)." }
}

function Get-SampleFiles {
    # Expands the -SampleDir arguments (files or folders) into a flat list of drawings.
    $files = @()
    foreach ($d in $SampleDir) {
        if (Test-Path -LiteralPath $d -PathType Container) {
            $files += @(Get-ChildItem -LiteralPath $d -Filter '*.slddrw' -Recurse -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
        } elseif (Test-Path -LiteralPath $d) {
            $files += $d
        }
    }
    return $files
}

function Get-PluginFolders {
    $folders = @()
    $store = Join-Path $env:LOCALAPPDATA 'Packages\21090PaddyXu.QuickLook_egxr34yet59cg\LocalCache\Roaming\pooi.moe\QuickLook\QuickLook.Plugin'
    if (Test-Path -LiteralPath (Split-Path -Parent $store)) { $folders += $store }
    $roaming = Join-Path $env:APPDATA 'pooi.moe\QuickLook\QuickLook.Plugin'
    if (!(Test-Path -LiteralPath $roaming)) { New-Item -ItemType Directory -Path $roaming -Force | Out-Null }
    $folders += $roaming
    return $folders
}

function Stop-QuickLook {
    # Ask QuickLook to quit through its own named pipe first; only kill it if that fails.
    $running = @(Get-Process -Name 'QuickLook' -ErrorAction SilentlyContinue)
    if ($running.Count -eq 0) { return $false }
    try {
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $client = New-Object System.IO.Pipes.NamedPipeClientStream('.', "QuickLook.App.Pipe.$sid", [System.IO.Pipes.PipeDirection]::Out)
        $client.Connect(2000)
        $writer = New-Object System.IO.StreamWriter($client)
        $writer.Write("QuickLook.App.PipeMessages.Quit||`n")
        $writer.Flush()
        $client.Dispose()
    } catch { }
    try { $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue } catch { }
    $left = @(Get-Process -Name 'QuickLook' -ErrorAction SilentlyContinue)
    if ($left.Count -gt 0) {
        $left | Stop-Process -Force
        Start-Sleep -Milliseconds 500
    }
    return $true
}

# ------------------------------------------------------------------ compile

$csc = Find-Csc
$quickLookCommon = Find-QuickLookCommon
$references = @(Get-FrameworkReferences) + @($quickLookCommon)
$coreSources = @(Get-ChildItem -LiteralPath (Join-Path $pluginDir 'Core') -Filter '*.cs' | Sort-Object -Property Name | ForEach-Object { $_.FullName })
$uiSources = @(Get-ChildItem -LiteralPath $pluginDir -Filter '*.cs' -File | Sort-Object -Property Name | ForEach-Object { $_.FullName }) +
    @(Get-ChildItem -LiteralPath (Join-Path $pluginDir 'Properties') -Filter '*.cs' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })

Write-Host "[1/3] Compiling $pluginName.dll with $($csc)"
if (Test-Path -LiteralPath $binDir) { Remove-Item -LiteralPath $binDir -Recurse -Force }
$dll = Join-Path $binDir "$pluginName.dll"
Invoke-Csc -Compiler $csc -References $references -Sources ($uiSources + $coreSources) -Out $dll -Target 'library'
Copy-Item -LiteralPath (Join-Path $pluginDir 'QuickLook.Plugin.Metadata.config') -Destination $binDir -Force
Copy-Item -LiteralPath (Join-Path $pluginDir 'Translations.config') -Destination $binDir -Force

# ------------------------------------------------------------------ self test

if ($SelfTest) {
    Write-Host "[2/3] Building and running the self test"
    $exe = Join-Path $testBinDir 'selftest.exe'
    Invoke-Csc -Compiler $csc -References $references -Sources (@((Join-Path $PSScriptRoot 'tools\SelfTest.cs')) + $coreSources) -Out $exe -Target 'exe' -Main 'SelfTest'

    $testArguments = @('--synthetic', '--csv', (Join-Path $testBinDir 'selftest.tsv'))
    # Folders are handed to the self test as-is; it walks them itself, which keeps the command line short.
    $firstSample = $null
    foreach ($d in $SampleDir) {
        if (Test-Path -LiteralPath $d -PathType Container) {
            $testArguments += $d
            if (!$firstSample) {
                $firstSample = Get-ChildItem -LiteralPath $d -Filter '*.slddrw' -Recurse -ErrorAction SilentlyContinue |
                    Select-Object -First 1 | ForEach-Object { $_.FullName }
            }
        } elseif (Test-Path -LiteralPath $d) {
            $testArguments += $d
            if (!$firstSample) { $firstSample = $d }
        }
    }
    if ($firstSample) {
        Write-Host "      scanning $($SampleDir -join ', ')"
        # The self test also chops bytes off one real sample to make sure truncated files never crash.
        $env:QLSLD_SAMPLE = $firstSample
    } else {
        Write-Host '      no samples given (-SampleDir), running synthetic cases only'
    }

    $previousEncoding = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        & $exe @testArguments
        $code = $LASTEXITCODE
    } finally {
        [Console]::OutputEncoding = $previousEncoding
    }
    Remove-Item Env:\QLSLD_SAMPLE -ErrorAction SilentlyContinue
    if ($code -ne 0) { throw "Self test failed (exit code $code). See the FAIL lines above." }
} else {
    Write-Host '[2/3] Self test skipped (pass -SelfTest to run it)'
}

# ------------------------------------------------------------------ UI smoke test

if ($UiSmoke) {
    Write-Host "[2b/3] Building and running the UI smoke test"
    # The smoke test is compiled together with the plugin sources into one executable, so it can reach
    # the control's internal test hooks. Its manifest makes the process per-monitor DPI aware like QuickLook.
    $smokeExe = Join-Path $smokeBinDir 'uismoke.exe'
    Invoke-Csc -Compiler $csc -References $references `
        -Sources (@((Join-Path $PSScriptRoot 'tools\UiSmoke.cs')) + $uiSources + $coreSources) `
        -Out $smokeExe -Target 'winexe' -Main 'UiSmoke.Program' -Manifest (Join-Path $PSScriptRoot 'tools\uismoke.manifest')
    Copy-Item -LiteralPath (Join-Path $pluginDir 'Translations.config') -Destination $smokeBinDir -Force
    # The smoke test calls a few QuickLook.Common helpers (theme, DPI, translations), so it needs the assembly next to it.
    Copy-Item -LiteralPath $quickLookCommon -Destination $smokeBinDir -Force

    # A handful of drawings is enough: the first few, plus the last one (often a different folder)
    $smokeSamples = @(Get-SampleFiles)
    if ($smokeSamples.Count -gt 6) { $smokeSamples = @($smokeSamples[0..4]) + @($smokeSamples[-1]) }
    $smokeArguments = @((Join-Path $smokeBinDir 'shots')) + $smokeSamples

    # Both test programs print UTF-8; PowerShell 5.1 would otherwise decode their output with the ANSI code page.
    $previousEncoding = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        & $smokeExe @smokeArguments | ForEach-Object { Write-Host "      $_" }
        $code = $LASTEXITCODE
    } finally {
        [Console]::OutputEncoding = $previousEncoding
    }
    if ($code -ne 0) { throw "UI smoke test failed (exit code $code). See the FAIL lines above." }
} else {
    Write-Host '[2b/3] UI smoke test skipped (pass -UiSmoke to run it)'
}

# ------------------------------------------------------------------ package / install

if ($Package) {
    if (!(Test-Path -LiteralPath $distDir)) { New-Item -ItemType Directory -Path $distDir | Out-Null }
    $qlplugin = Join-Path $distDir "$pluginName.qlplugin"
    if (Test-Path -LiteralPath $qlplugin) { Remove-Item -LiteralPath $qlplugin -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($binDir, $qlplugin, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "[3/3] Packaged $qlplugin ($([math]::Round((Get-Item -LiteralPath $qlplugin).Length / 1KB, 1)) KB)"
} elseif ($Install) {
    $wasRunning = @(Get-Process -Name 'QuickLook' -ErrorAction SilentlyContinue).Count -gt 0
    $exePath = $null
    if ($wasRunning) {
        $exePath = @(Get-Process -Name 'QuickLook')[0].MainModule.FileName
    }
    [void](Stop-QuickLook)

    $files = @(Get-ChildItem -LiteralPath $binDir -File)
    foreach ($folder in @(Get-PluginFolders)) {
        $dest = Join-Path $folder $pluginName
        if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
        New-Item -ItemType Directory -Path $dest | Out-Null
        foreach ($f in $files) { Copy-Item -LiteralPath $f.FullName -Destination $dest -Force }
        Write-Host "[3/3] Installed to $dest"
    }

    if ($exePath -eq $null) { $exePath = Join-Path $env:LOCALAPPDATA 'Programs\QuickLook\QuickLook.exe' }
    if ($wasRunning -or $Launch) {
        Start-Process -FilePath $exePath
        Write-Host "      QuickLook started: $exePath"
    } else {
        Write-Host '      QuickLook is not running; start it (or pass -Launch) to load the new plugin.'
    }
} else {
    Write-Host "[3/3] Packaging and installation skipped (-Package / -Install)"
}

Write-Host "Build output: $binDir"
