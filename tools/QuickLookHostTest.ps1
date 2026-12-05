# Real-host regression for QuickLook.Plugin.SldDrawingViewer: drives the INSTALLED plugin inside the real
# QuickLook through its own named pipe, UI Automation and (for the wheel, dragging and the "More" menu)
# real mouse input, and saves a screenshot of every step.
#
#   .\QuickLookHostTest.ps1 -OutDir <folder> -SampleList <file> [-More]
#
# Requirements: QuickLook running with this plugin installed (build.ps1 -Install). The list file holds one
# drawing path per line (UTF-8); paths contain Chinese characters and ';' would be mangled on the way
# through a command line, so they never travel there. The first entry gets the full interaction pass
# (it moves the cursor and restores it afterwards); add a broken file and a "~$..." lock file to the end
# of the list to cover the error panel and the hand-over to QuickLook's default viewer.
# -More also opens QuickLook's "More" menu with a real click and reads it (nothing in it is clicked);
# Escape, which closes it, also closes the preview (QuickLook's own behaviour).
# UI language of the test machine is expected to be zh-CN or en-US.
#
# ASCII only on purpose: PowerShell 5.1 misreads BOM-less UTF-8 source.
param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$SampleList = '',
    [switch]$More
)
$ErrorActionPreference = 'Stop'
$Samples = @()
if ($SampleList) {
    $Samples = @(Get-Content -LiteralPath $SampleList -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class QlNative {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    // Every visible top-level window of a process whose title starts with the given prefix.
    public static System.Collections.Generic.List<IntPtr> Find(uint pid, string prefix) {
        var list = new System.Collections.Generic.List<IntPtr>();
        EnumWindows((h, l) => {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, 512);
            if (sb.ToString().StartsWith(prefix)) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // One line per top-level window of the process, for diagnosis.
    public static System.Collections.Generic.List<string> Dump(uint pid) {
        var lines = new System.Collections.Generic.List<string>();
        EnumWindows((h, l) => {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, 512);
            RECT r;
            GetWindowRect(h, out r);
            lines.Add(string.Format("hwnd=0x{0:X} visible={1} rect={2},{3} {4}x{5} title=[{6}]",
                h.ToInt64(), IsWindowVisible(h), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, sb));
            return true;
        }, IntPtr.Zero);
        return lines;
    }
}
"@

[void][QlNative]::SetProcessDPIAware()
$A = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$TS = [System.Windows.Automation.TreeScope]

$report = New-Object System.Collections.Generic.List[string]
$script:failures = 0

function Note([string]$text) { $report.Add($text); Write-Host $text }
function Check([bool]$condition, [string]$label) {
    if ($condition) { Note "   PASS $label"; return $true }
    $script:failures++
    Note "   FAIL $label"
    return $false
}

function Invoke-Pipe([string]$message, [string]$path = '') {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $client = New-Object System.IO.Pipes.NamedPipeClientStream('.', "QuickLook.App.Pipe.$sid", [System.IO.Pipes.PipeDirection]::Out)
    $client.Connect(5000)
    try {
        $writer = New-Object System.IO.StreamWriter($client)
        $writer.Write("$message|$path|`n")
        $writer.Flush()
    } finally { $client.Dispose() }
}

function Get-QuickLookProcess {
    $p = @(Get-Process -Name QuickLook -ErrorAction SilentlyContinue)
    if ($p.Count -eq 0) { throw 'QuickLook is not running' }
    return $p[0]
}

function Wait-Viewer([int]$timeoutMs = 6000) {
    $deadline = (Get-Date).AddMilliseconds($timeoutMs)
    do {
        $windows = [QlNative]::Find((Get-QuickLookProcess).Id, 'QuickLook')
        if ($windows.Count -gt 0) {
            Start-Sleep -Milliseconds 900   # let View() run and the first frame render
            return $windows[0]
        }
        Start-Sleep -Milliseconds 150
    } while ((Get-Date) -lt $deadline)
    return [IntPtr]::Zero
}

function Get-Rect([IntPtr]$h) {
    $r = New-Object QlNative+RECT
    [void][QlNative]::GetWindowRect($h, [ref]$r)
    return $r
}

function Save-Window([IntPtr]$h, [string]$name, [switch]$FromScreen) {
    $r = Get-Rect $h
    $w = $r.Right - $r.Left
    $height = $r.Bottom - $r.Top
    $bmp = New-Object System.Drawing.Bitmap($w, $height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    if ($FromScreen) {
        $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
    } else {
        $hdc = $g.GetHdc()
        $ok = [QlNative]::PrintWindow($h, $hdc, 2)   # PW_RENDERFULLCONTENT
        $g.ReleaseHdc($hdc)
        if (!$ok) { $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size) }
    }
    $g.Dispose()
    $path = Join-Path $OutDir ($name + '.png')
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return "$($w)x$($height) px at $($r.Left),$($r.Top)"
}

function Find-Element($root, [string]$name) {
    if ($root -eq $null) { return $null }
    $cond = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)
    return $root.FindFirst($TS::Descendants, $cond)
}

function Get-Texts($root) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, $CT::Text)
    $all = $root.FindAll($TS::Descendants, $cond)
    $names = @()
    foreach ($e in $all) { $names += $e.Current.Name }
    return $names
}

function Get-Buttons($root) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, $CT::Button)
    return $root.FindAll($TS::Descendants, $cond)
}

function Get-MenuItems([int]$quickLookPid) {
    # The menu opens in its own top-level popup window, so the desktop is searched, not the viewer window.
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, $CT::MenuItem)),
        (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $quickLookPid)))
    return $A::RootElement.FindAll($TS::Descendants, $cond)
}

function Save-Screen([string]$name, [int]$x, [int]$y, [int]$w, [int]$h) {
    # For windows that PrintWindow cannot capture (popups): copy the screen area instead.
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($x, $y, 0, 0, $bmp.Size)
    $g.Dispose()
    $bmp.Save((Join-Path $OutDir ($name + '.png')), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

function Press($element) {
    if ($element -eq $null) { return $false }
    $pattern = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
        return $true
    }
    if ($element.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
        $pattern.Toggle()
        return $true
    }
    return $false
}

function Get-ToggleState($element) {
    if ($element -eq $null) { return 'missing' }
    $pattern = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
        return $pattern.Current.ToggleState.ToString()
    }
    return 'no-toggle-pattern'
}

function Get-ZoomText($root) {
    foreach ($t in (Get-Texts $root)) { if ($t -match '^\d+%$') { return $t } }
    return $null
}

# ------------------------------------------------------------------ start

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
Note ("samples=" + $Samples.Count + ": " + ($Samples -join ' | '))
$process = Get-QuickLookProcess
Note "QuickLook pid=$($process.Id) path=$($process.MainModule.FileName)"

# A plugin that failed to load makes QuickLook pop a message box at start-up.
$failed = [QlNative]::Find($process.Id, 'Some Plugins Failed to Load')
if ($failed.Count -gt 0) {
    Check $false 'plugin loaded without a start-up error dialog'
    [void][QlNative]::PostMessage($failed[0], 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)   # WM_CLOSE
} else {
    Check $true 'plugin loaded without a start-up error dialog'
}

$originalCursor = New-Object QlNative+POINT
[void][QlNative]::GetCursorPos([ref]$originalCursor)

$step = 0
try {
foreach ($sample in $Samples) {
    $step++
    $name = [IO.Path]::GetFileNameWithoutExtension($sample)
    Note ""
    Note "== [$step] $name"

    Invoke-Pipe 'QuickLook.App.PipeMessages.Invoke' $sample
    $h = Wait-Viewer
    if ($h -is [Array]) { Note "   (Wait-Viewer returned an array of $($h.Count); taking the first)"; $h = $h[0] }
    if (!(Check ($h -ne [IntPtr]::Zero) "${name}: preview window appeared")) {
        [QlNative]::Dump($process.Id) | Where-Object { $_ -like '*visible=True*' } | ForEach-Object { Note "   $_" }
        continue
    }

    $info = Save-Window $h ("{0:D2}_{1}_open" -f $step, $name)
    $root = $A::FromHandle($h)
    Note "   window '$($root.Current.Name)'  $info"

    $isDrawing = $name -notlike '~$*' -and $name -ne 'broken'
    if ($isDrawing) {
        # Every drawing opens with its window sized to the image: that is 100%, on any monitor.
        $zoom0 = Get-ZoomText $root
        Note "   status on open: $zoom0"
        Check ($zoom0 -eq '100%') "${name}: opens at exactly 100% (got '$zoom0')"
    }

    if ($step -eq 1) {
        # The first sample gets the full interaction pass.
        Check ($root.Current.Name -like "*$name*") "${name}: title contains the file name"
        $buttons = Get-Buttons $root
        $descriptions = @()
        foreach ($b in $buttons) {
            $codes = (@($b.Current.Name.ToCharArray() | ForEach-Object { '{0:X4}' -f [int]$_ }) -join ' ')
            $patterns = (@($b.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName -replace 'PatternIdentifiers\.Pattern', '' }) -join ',')
            $descriptions += "[$codes|$patterns]"
        }
        Note ("   buttons: " + ($descriptions -join ' '))

        $fitText = [string][char]0x9002 + [char]0x5E94          # zh-CN: fit
        $invertText = [string][char]0x53CD + [char]0x8272       # zh-CN: invert
        $propertiesText = [string][char]0x5C5E + [char]0x6027   # zh-CN: properties
        $fitButton = Find-Element $root $fitText
        if ($fitButton -eq $null) { $fitButton = Find-Element $root 'Fit' }
        $actualButton = Find-Element $root '1:1'
        Check ($actualButton -ne $null) "${name}: toolbar button 1:1 exists"

        [void](Press $actualButton)
        Start-Sleep -Milliseconds 600
        $zoomActual = Get-ZoomText $root
        Note "   status after 1:1: $zoomActual"
        Check ($zoomActual -eq '100%') "${name}: 1:1 shows 100% (got '$zoomActual')"
        Check ((Get-ToggleState $actualButton) -eq 'On') "${name}: the 1:1 button is selected after pressing it"
        [void](Save-Window $h ("{0:D2}_{1}_actual" -f $step, $name))

        # Four wheel notches at the centre of the window: 1.2^4 = 207%.
        $r = Get-Rect $h
        $cx = $r.Left + [int](($r.Right - $r.Left) * 0.5)
        $cy = $r.Top + [int](($r.Bottom - $r.Top) * 0.45)
        [void][QlNative]::SetCursorPos($cx, $cy)
        Start-Sleep -Milliseconds 200
        for ($i = 0; $i -lt 4; $i++) {
            [void][QlNative]::mouse_event(0x0800, 0, 0, 120, [UIntPtr]::Zero)   # MOUSEEVENTF_WHEEL, one notch up
            Start-Sleep -Milliseconds 150
        }
        Start-Sleep -Milliseconds 400
        $zoomWheel = Get-ZoomText $root
        Note "   status after 4 wheel notches up: $zoomWheel"
        Check ($zoomWheel -eq '207%') "${name}: four wheel notches go to 207% (got '$zoomWheel')"
        Check ((Get-ToggleState $actualButton) -eq 'Off') "${name}: the 1:1 button is no longer selected after wheel zooming"
        [void](Save-Window $h ("{0:D2}_{1}_wheel" -f $step, $name))

        # Drag the drawing: left button down, move, release.
        [void][QlNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # LEFTDOWN
        for ($i = 1; $i -le 12; $i++) {
            [void][QlNative]::SetCursorPos($cx - $i * 25, $cy + $i * 12)
            Start-Sleep -Milliseconds 25
        }
        [void][QlNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # LEFTUP
        Start-Sleep -Milliseconds 400
        $zoomDrag = Get-ZoomText $root
        Check ($zoomDrag -eq $zoomWheel) "${name}: dragging pans without changing the zoom ($zoomDrag)"
        [void](Save-Window $h ("{0:D2}_{1}_drag" -f $step, $name))

        # Back to fit through the button.
        [void](Press $fitButton)
        Start-Sleep -Milliseconds 600
        $zoomFit = Get-ZoomText $root
        Check ($zoomFit -eq '100%') "${name}: the fit button brings the drawing back to 100% (got '$zoomFit')"
        Check ((Get-ToggleState $fitButton) -eq 'On') "${name}: the fit button is selected afterwards"

        $invertButton = Find-Element $root $invertText
        if ($invertButton -eq $null) { $invertButton = Find-Element $root 'Invert' }
        Check ($invertButton -ne $null) "${name}: toolbar button Invert exists"
        [void](Press $invertButton)
        Start-Sleep -Milliseconds 600
        Check ((Get-ToggleState $invertButton) -eq 'On') "${name}: Invert switches on"
        [void](Save-Window $h ("{0:D2}_{1}_inverted" -f $step, $name))
        [void](Press $invertButton)
        Start-Sleep -Milliseconds 400
        Check ((Get-ToggleState $invertButton) -eq 'Off') "${name}: Invert switches off again"

        $propertiesButton = Find-Element $root $propertiesText
        if ($propertiesButton -eq $null) { $propertiesButton = Find-Element $root 'Properties' }
        Check ($propertiesButton -ne $null) "${name}: toolbar button Properties exists"
        [void](Press $propertiesButton)
        Start-Sleep -Milliseconds 700
        Check ((Get-ToggleState $propertiesButton) -eq 'On') "${name}: Properties opens"
        # The window was sized to the drawing, so the panel leaves less room: fit mode shrinks the drawing
        # to keep all of it visible. It must never blow it up past 100%.
        $zoomProps = Get-ZoomText $root
        Check ($zoomProps -match '^\d+%$' -and [int]$zoomProps.TrimEnd('%') -le 100) "${name}: still in fit range with the properties panel open (got '$zoomProps')"
        [void](Save-Window $h ("{0:D2}_{1}_properties" -f $step, $name))
        [void](Press $propertiesButton)
        Start-Sleep -Milliseconds 400
        Check ((Get-ToggleState $propertiesButton) -eq 'Off') "${name}: Properties closes again"
        [void](Save-Window $h ("{0:D2}_{1}_final" -f $step, $name))

        if ($More) {
            # Title-bar buttons are named after Segoe MDL2 glyphs; E712 is QuickLook's "More" button (its
            # UIA help text says so). UI Automation's Invoke does not open the menu, so it gets a real click.
            # The menu is only read here; nothing in it is clicked.
            $moreButton = Find-Element $root ([string][char]0xE712)
            if (Check ($moreButton -ne $null) "${name}: the More button exists in the title bar (help text '$($moreButton.Current.HelpText)')") {
                $mb = $moreButton.Current.BoundingRectangle
                $mcx = [int]($mb.X + $mb.Width / 2)
                $mcy = [int]($mb.Y + $mb.Height / 2)
                $menuBefore = @(Get-MenuItems $process.Id)
                [void][QlNative]::SetCursorPos($mcx, $mcy)
                Start-Sleep -Milliseconds 300
                [void][QlNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # LEFTDOWN
                Start-Sleep -Milliseconds 80
                [void][QlNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # LEFTUP
                Start-Sleep -Milliseconds 900
                $menuAfter = @(Get-MenuItems $process.Id)
                $names = @($menuAfter | ForEach-Object { $_.Current.Name })
                $coded = @($names | ForEach-Object { (@($_.ToCharArray() | ForEach-Object { '{0:X4}' -f [int]$_ }) -join ' ') })
                Note ("   more menu items (code points): " + ($coded -join ' | '))
                $copyName = [string][char]0x590D + [char]0x5236 + [char]0x56FE + [char]0x50CF          # copy image
                $exportName = [string][char]0x5BFC + [char]0x51FA + [char]0x4E3A + ' PNG' + [char]0x2026   # export as PNG...
                Check (@($names | Where-Object { $_ -eq $copyName }).Count -eq 1) "${name}: the More menu offers 'Copy image' ($copyName)"
                Check (@($names | Where-Object { $_ -eq $exportName }).Count -eq 1) "${name}: the More menu offers 'Export as PNG...' ($exportName)"
                Check ($names.Count -ge 2 -and $names[0] -eq $copyName -and $names[1] -eq $exportName) "${name}: they are the first two entries"
                $popup = @([QlNative]::Find($process.Id, '') | Where-Object { $_ -ne $h })
                Check ($popup.Count -eq 1) "${name}: the More menu opened as its own popup window ($($popup.Count) extra QuickLook windows)"
                if ($menuAfter.Count -gt 0) {
                    $mr = $menuAfter[0].Current.BoundingRectangle
                    Save-Screen ("{0:D2}_{1}_more" -f $step, $name) ([int]($mr.X - 200)) ([int]($mr.Y - 50)) ([int]($mr.Width + 220)) ([int]($mr.Height * $menuAfter.Count + 80))
                }
                # Escape (real key input, it goes to the foreground popup). QuickLook also closes the preview on it.
                [void][QlNative]::keybd_event(0x1B, 0, 0, [UIntPtr]::Zero)
                [void][QlNative]::keybd_event(0x1B, 0, 2, [UIntPtr]::Zero)
                Start-Sleep -Milliseconds 700
                Check (@(Get-MenuItems $process.Id).Count -eq 0) "${name}: the More menu closes with Escape"
                Note "   (Escape closed the preview as well, which is QuickLook's own behaviour)"
            }
        }
    }

    Invoke-Pipe 'QuickLook.App.PipeMessages.Close'
    Start-Sleep -Milliseconds 700
    $left = [QlNative]::Find($process.Id, 'QuickLook')
    Check ($left.Count -eq 0) "${name}: preview closes through the pipe"
}

} finally {
    [void][QlNative]::SetCursorPos($originalCursor.X, $originalCursor.Y)
}

Note ""
Note "QLTEST " + $(if ($script:failures -eq 0) { 'PASS' } else { 'FAIL' }) + " failures=$($script:failures)"
[IO.File]::WriteAllLines((Join-Path $OutDir 'report.txt'), $report, (New-Object System.Text.UTF8Encoding($false)))
if ($script:failures -ne 0) { exit 1 }
