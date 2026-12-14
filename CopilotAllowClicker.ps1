<#
.SYNOPSIS
    Watches VS Code for GitHub Copilot permission prompts, alerts you, and (optionally)
    presses "Allow Once" after a short delay. Plain PowerShell script: no .exe, nothing compiled.

.DESCRIPTION
    Uses Windows UI Automation (the accessibility API built into Windows) to look at VS Code's
    windows about once a second. When Copilot shows a permission prompt in the Chat panel it:
      - plays a sound and shows a Windows notification,
      - checks the prompt's text against a list of risky patterns (rm, del, git push, curl, ...);
        if one matches it only alerts, and reminds you every 30 seconds,
      - otherwise waits DelaySeconds and presses the "Allow Once" button (unless -AlertOnly or paused).
    It never presses "Always Allow", "In this Session" or "Allow all".

    Controls while running:
      Tray icon (shield)  right-click for the menu, double-click to pause/resume
      In this console     P = pause/resume, A = switch auto-click / alert-only, S = scan, Q = quit

    Log: %LOCALAPPDATA%\CopilotAllowClicker\log.txt

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\CopilotAllowClicker.ps1 -AlertOnly

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\CopilotAllowClicker.ps1 -DelaySeconds 6
#>
[CmdletBinding()]
param(
    # Never press anything; only alert.
    [switch]$AlertOnly,
    # Start paused (alerts only until you resume).
    [switch]$Paused,
    # Seconds between the alert and the click. Overrides config.json.
    [int]$DelaySeconds = -1,
    # Optional settings file. Defaults to config.json next to this script, if it exists.
    [string]$ConfigPath,
    # Write a diagnostic scan of VS Code's buttons to the log, then exit.
    [switch]$ScanOnce,
    # For CI: load everything, run one scan and one check, then exit.
    [switch]$SmokeTest,
    # For tests: define the functions and settings, then return without running.
    [switch]$NoRun
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# ----------------------------------------------------------------------------------------------
# Settings (defaults; config.json can override any of them)
# ----------------------------------------------------------------------------------------------

$script:Settings = [ordered]@{
    Mode                        = 'AutoClick'   # or 'AlertOnly'
    ProcessNames                = @('Code', 'Code - Insiders')
    ClickLabels                 = @('Allow Once', 'Allow', 'Continue')
    NeverClickLabels            = @('Always Allow', 'In this Session', 'Allow in this Session', 'Allow Outside Sandbox', 'Allow all', 'Always Allow Fetching')
    RequireAncestorNameContains = @('Chat')
    ContextLevelsUp             = 3
    DenyPatterns                = @(
        '\brm\b', '\brmdir\b', '\bdel\b', '\berase\b', 'Remove-Item', '\brd\b',
        '\bformat\b', '\bdiskpart\b', '\bmkfs\b',
        'git\s+push', '--force', 'git\s+reset\s+--hard', 'git\s+clean', 'git\s+checkout\s+--\s',
        'drop\s+(table|database)', 'truncate\s+table', '\bdelete\s+from\b',
        '\bshutdown\b', 'Stop-Computer', 'Restart-Computer',
        '\bcurl\b', '\bwget\b', 'Invoke-WebRequest', 'Invoke-RestMethod', '\biwr\b', '\birm\b',
        'npm\s+publish', 'dotnet\s+nuget\s+push',
        '\bkill\b', 'Stop-Process', 'taskkill',
        '\breg\s+(add|delete)\b', 'Set-ExecutionPolicy', '\bsudo\b', '\bchmod\b', '\bchown\b',
        'Invoke-Expression', '\biex\b'
    )
    ClickDelaySeconds           = 4
    PollIntervalMs              = 1000
    PlaySound                   = $true
    ShowNotification            = $true
    RemindEverySeconds          = 30
}

function Import-Settings {
    param([string]$Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return }
    # Allow whole-line // comments, like config.example.json has.
    $lines = Get-Content -LiteralPath $Path | Where-Object { $_ -notmatch '^\s*//' }
    $json = ($lines -join "`n") | ConvertFrom-Json
    foreach ($p in $json.PSObject.Properties) {
        if ($script:Settings.Contains($p.Name)) { $script:Settings[$p.Name] = $p.Value }
    }
}

if (-not $ConfigPath -and $PSScriptRoot) { $ConfigPath = Join-Path $PSScriptRoot 'config.json' }
Import-Settings -Path $ConfigPath
if ($AlertOnly) { $script:Settings.Mode = 'AlertOnly' }
if ($DelaySeconds -ge 0) { $script:Settings.ClickDelaySeconds = $DelaySeconds }

# ----------------------------------------------------------------------------------------------
# Pure decision rules (no Windows APIs; tested in tests/Test-Rules.ps1)
# ----------------------------------------------------------------------------------------------

function Test-ClickLabel {
    param([string]$Name)
    if ([string]::IsNullOrWhiteSpace($Name)) { return $false }
    $n = $Name.Trim()
    foreach ($l in @($script:Settings.NeverClickLabels)) { if ($n -ieq "$l".Trim()) { return $false } }
    foreach ($l in @($script:Settings.ClickLabels)) { if ($n -ieq "$l".Trim()) { return $true } }
    return $false
}

function Test-InsideAllowedArea {
    param([string[]]$AncestorNames)
    $words = @($script:Settings.RequireAncestorNameContains)
    if ($words.Count -eq 0) { return $true }
    foreach ($a in @($AncestorNames)) {
        if ([string]::IsNullOrEmpty($a)) { continue }
        foreach ($w in $words) {
            if ($a.IndexOf("$w", [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
        }
    }
    return $false
}

# Returns the first risky pattern found in the prompt's text, or $null.
function Get-DenyMatch {
    param([string]$Text)
    if ($null -eq $Text) { $Text = '' }
    $opts = [System.Text.RegularExpressions.RegexOptions]'IgnoreCase, CultureInvariant'
    foreach ($p in @($script:Settings.DenyPatterns)) {
        try {
            if ([regex]::IsMatch($Text, $p, $opts, [TimeSpan]::FromMilliseconds(200))) { return $p }
        }
        catch {
            # A broken or slow pattern must never let a prompt through.
            return "$p (invalid or slow regex, treated as a match)"
        }
    }
    return $null
}

function Get-Summary {
    param([string]$Text, [int]$Max = 180)
    $c = (($Text -split '\s+') | Where-Object { $_ }) -join ' '
    if ($c.Length -le $Max) { return $c }
    return $c.Substring(0, $Max) + '...'
}

if ($NoRun) { return }

# ----------------------------------------------------------------------------------------------
# Logging
# ----------------------------------------------------------------------------------------------

$script:LogDir = Join-Path $env:LOCALAPPDATA 'CopilotAllowClicker'
New-Item -ItemType Directory -Force -Path $script:LogDir | Out-Null
$script:LogPath = Join-Path $script:LogDir 'log.txt'

function Write-Log {
    param([string]$Line, [ConsoleColor]$Color = [ConsoleColor]::Gray)
    $stamped = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Line
    Write-Host $stamped -ForegroundColor $Color
    try {
        if ((Test-Path $script:LogPath) -and (Get-Item $script:LogPath).Length -gt 5MB) {
            Move-Item $script:LogPath "$($script:LogPath).old" -Force
        }
        Add-Content -LiteralPath $script:LogPath -Value $stamped
    }
    catch { }
}

# ----------------------------------------------------------------------------------------------
# UI Automation
# ----------------------------------------------------------------------------------------------

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$AE = [System.Windows.Automation.AutomationElement]
$Walker = [System.Windows.Automation.TreeWalker]::RawViewWalker

function New-OrCondition {
    param([System.Windows.Automation.Condition[]]$Conditions)
    if ($Conditions.Count -eq 1) { return $Conditions[0] }
    return New-Object System.Windows.Automation.OrCondition -ArgumentList (, $Conditions)
}

function Get-VsCodeWindows {
    $pids = @()
    foreach ($n in @($script:Settings.ProcessNames)) {
        $pids += @(Get-Process -Name $n -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    }
    if ($pids.Count -eq 0) { return @() }
    $conds = foreach ($id in $pids) {
        New-Object System.Windows.Automation.PropertyCondition -ArgumentList $AE::ProcessIdProperty, $id
    }
    $root = $AE::RootElement
    return @($root.FindAll([System.Windows.Automation.TreeScope]::Children, (New-OrCondition @($conds))))
}

function Get-LabelCondition {
    $flags = [System.Windows.Automation.PropertyConditionFlags]::IgnoreCase
    $conds = foreach ($l in (@($script:Settings.ClickLabels) + @($script:Settings.NeverClickLabels))) {
        if (-not [string]::IsNullOrWhiteSpace($l)) {
            New-Object System.Windows.Automation.PropertyCondition -ArgumentList $AE::NameProperty, "$l".Trim(), $flags
        }
    }
    return New-OrCondition @($conds)
}

function Get-AncestorNames {
    param($Element)
    $names = New-Object System.Collections.Generic.List[string]
    $cur = $Element
    for ($i = 0; $i -lt 60; $i++) {
        try { $cur = $Walker.GetParent($cur) } catch { break }
        if ($null -eq $cur) { break }
        try { $names.Add($cur.Current.Name) } catch { $names.Add('') }
    }
    return $names.ToArray()
}

function Get-ContextText {
    param($Element, [int]$LevelsUp)
    $root = $Element
    for ($i = 0; $i -lt [Math]::Max(1, $LevelsUp); $i++) {
        try { $p = $Walker.GetParent($root) } catch { break }
        if ($null -eq $p) { break }
        $root = $p
    }
    $sb = New-Object System.Text.StringBuilder
    try {
        $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $count = 0
        foreach ($d in $all) {
            $count++
            if ($count -gt 400 -or $sb.Length -gt 8000) { break }
            try {
                $n = $d.Current.Name
                if (-not [string]::IsNullOrWhiteSpace($n)) { [void]$sb.Append($n).Append(' ') }
                $vp = $null
                if ($d.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) {
                    $v = $vp.Current.Value
                    if (-not [string]::IsNullOrWhiteSpace($v)) { [void]$sb.Append($v).Append(' ') }
                }
            }
            catch { }
        }
    }
    catch { }
    return $sb.ToString()
}

function Invoke-Press {
    param($Element)
    $ip = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$ip)) {
        $ip.Invoke()
        return $true
    }
    return $false
}

# ----------------------------------------------------------------------------------------------
# Tray icon and alerts
# ----------------------------------------------------------------------------------------------

$script:IsPaused = [bool]$Paused
$script:Quit = $false
$script:ScanRequested = [bool]$ScanOnce
$script:Prompts = @{}
$script:Tray = $null

function Show-Alert {
    param([string]$Title, [string]$Body)
    Write-Log "ALERT: $Title | $Body" Yellow
    if ($script:Settings.PlaySound) { [System.Media.SystemSounds]::Exclamation.Play() }
    if ($script:Settings.ShowNotification -and $script:Tray) {
        if ($Title.Length -gt 63) { $Title = $Title.Substring(0, 60) + '...' }
        if ([string]::IsNullOrWhiteSpace($Body)) { $Body = ' ' }
        if ($Body.Length -gt 255) { $Body = $Body.Substring(0, 252) + '...' }
        $script:Tray.BalloonTipTitle = $Title
        $script:Tray.BalloonTipText = $Body
        $script:Tray.ShowBalloonTip(5000)
    }
}

function Get-StateText {
    if ($script:IsPaused) { return 'Paused' }
    if ($script:Settings.Mode -eq 'AutoClick') { return 'Auto-clicking' }
    return 'Alert only'
}

function Update-Tray {
    if (-not $script:Tray) { return }
    $s = 'Copilot Allow Clicker: ' + (Get-StateText)
    $script:Tray.Text = $s
    $script:MenuStatus.Text = $s
    if ($script:IsPaused) { $script:MenuPause.Text = 'Resume' } else { $script:MenuPause.Text = 'Pause' }
    $script:MenuAuto.Checked = ($script:Settings.Mode -eq 'AutoClick')
    $script:MenuAlert.Checked = ($script:Settings.Mode -ne 'AutoClick')
}

function Switch-Pause {
    $script:IsPaused = -not $script:IsPaused
    if ($script:IsPaused) { Write-Log 'Paused: alerts only until you resume.' Cyan } else { Write-Log 'Resumed.' Cyan }
    Update-Tray
}

function Set-Mode {
    param([string]$Mode)
    $script:Settings.Mode = $Mode
    Write-Log "Mode set to $Mode." Cyan
    Update-Tray
}

function New-Tray {
    $menu = New-Object System.Windows.Forms.ContextMenuStrip
    $script:MenuStatus = New-Object System.Windows.Forms.ToolStripMenuItem
    $script:MenuStatus.Enabled = $false
    $script:MenuPause = New-Object System.Windows.Forms.ToolStripMenuItem
    $script:MenuPause.Add_Click({ Switch-Pause })
    $script:MenuAuto = New-Object System.Windows.Forms.ToolStripMenuItem -ArgumentList 'Mode: auto-click (with delay)'
    $script:MenuAuto.Add_Click({ Set-Mode 'AutoClick' })
    $script:MenuAlert = New-Object System.Windows.Forms.ToolStripMenuItem -ArgumentList 'Mode: alert only'
    $script:MenuAlert.Add_Click({ Set-Mode 'AlertOnly' })
    $scan = New-Object System.Windows.Forms.ToolStripMenuItem -ArgumentList 'Scan VS Code now (writes to log)'
    $scan.Add_Click({ $script:ScanRequested = $true })
    $openLog = New-Object System.Windows.Forms.ToolStripMenuItem -ArgumentList 'Open log'
    $openLog.Add_Click({ Start-Process notepad.exe -ArgumentList "`"$($script:LogPath)`"" })
    $exit = New-Object System.Windows.Forms.ToolStripMenuItem -ArgumentList 'Exit'
    $exit.Add_Click({ $script:Quit = $true })
    [void]$menu.Items.Add($script:MenuStatus)
    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
    [void]$menu.Items.Add($script:MenuPause)
    [void]$menu.Items.Add($script:MenuAuto)
    [void]$menu.Items.Add($script:MenuAlert)
    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
    [void]$menu.Items.Add($scan)
    [void]$menu.Items.Add($openLog)
    [void]$menu.Items.Add($exit)

    $script:Tray = New-Object System.Windows.Forms.NotifyIcon
    $script:Tray.Icon = [System.Drawing.SystemIcons]::Shield
    $script:Tray.ContextMenuStrip = $menu
    $script:Tray.Add_DoubleClick({ Switch-Pause })
    $script:Tray.Visible = $true
    Update-Tray
}

# ----------------------------------------------------------------------------------------------
# Watching
# ----------------------------------------------------------------------------------------------

function Invoke-PromptAlert {
    param($State)
    $State.LastAlert = Get-Date
    if ($State.DenyReason) {
        Show-Alert 'Copilot needs you: not auto-approving' ("Risky pattern ($($State.DenyReason)). " + $State.Summary)
    }
    elseif ($script:Settings.Mode -ne 'AutoClick' -or $script:IsPaused) {
        Show-Alert 'Copilot is waiting for permission' $State.Summary
    }
    else {
        Show-Alert "Approving in $($script:Settings.ClickDelaySeconds)s (P or tray to pause)" $State.Summary
    }
}

function Invoke-Candidate {
    param($El, [datetime]$Now, $Seen)
    $cur = $El.Current
    $ct = $cur.ControlType
    if ($ct -ne [System.Windows.Automation.ControlType]::Button -and $ct -ne [System.Windows.Automation.ControlType]::SplitButton) { return }
    if ($cur.IsOffscreen -or -not $cur.IsEnabled) { return }
    $label = "$($cur.Name)".Trim()
    if (-not (Test-ClickLabel $label)) { return }   # e.g. "Always Allow": never pressed

    $key = ($El.GetRuntimeId() -join '.')
    if (-not $key) { $key = "$label@$($cur.BoundingRectangle)" }
    [void]$Seen.Add($key)

    if (-not $script:Prompts.ContainsKey($key)) {
        $ancestors = Get-AncestorNames $El
        $context = Get-ContextText $El ([int]$script:Settings.ContextLevelsUp)
        $state = [pscustomobject]@{
            Label      = $label
            Summary    = Get-Summary $context
            FirstSeen  = $Now
            LastAlert  = [datetime]::MinValue
            OutsideChat = -not (Test-InsideAllowedArea $ancestors)
            DenyReason = Get-DenyMatch $context
            Clicked    = $false
        }
        $script:Prompts[$key] = $state
        if ($state.OutsideChat) {
            $chain = ($ancestors | Where-Object { $_ } | Select-Object -First 8) -join ' > '
            Write-Log "Ignored a '$label' button that is not inside the Chat panel. Ancestors: $chain" DarkGray
            return
        }
        $msg = "Prompt seen: '$label'. Text: $($state.Summary)"
        if ($state.DenyReason) { $msg += " | risky pattern: $($state.DenyReason)" }
        Write-Log $msg White
        Invoke-PromptAlert $state
        return
    }

    $state = $script:Prompts[$key]
    if ($state.OutsideChat -or $state.Clicked) { return }

    $willClick = ($script:Settings.Mode -eq 'AutoClick') -and (-not $script:IsPaused) -and (-not $state.DenyReason)
    if ($willClick -and (($Now - $state.FirstSeen).TotalSeconds -ge [double]$script:Settings.ClickDelaySeconds)) {
        if (Invoke-Press $El) {
            $state.Clicked = $true
            Write-Log "CLICKED '$label'. Text: $($state.Summary)" Green
        }
        else {
            $state.DenyReason = 'could not press the button'
            Write-Log "Could not press '$label' (no Invoke support). Alerting instead." Red
            Invoke-PromptAlert $state
        }
        return
    }

    $remind = [double]$script:Settings.RemindEverySeconds
    if (-not $willClick -and $remind -gt 0 -and (($Now - $state.LastAlert).TotalSeconds -ge $remind)) {
        Invoke-PromptAlert $state
    }
}

function Invoke-Tick {
    $now = Get-Date
    $seen = New-Object 'System.Collections.Generic.HashSet[string]'
    $cond = Get-LabelCondition
    foreach ($w in (Get-VsCodeWindows)) {
        try { $found = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond) } catch { continue }
        foreach ($el in $found) {
            try { Invoke-Candidate $el $now $seen }
            catch { Write-Log "Skipped a button that changed while reading it: $($_.Exception.Message)" DarkGray }
        }
    }
    foreach ($k in @($script:Prompts.Keys)) {
        if (-not $seen.Contains($k)) { $script:Prompts.Remove($k) }
    }
}

function Invoke-Scan {
    Write-Log '=== Scan start ===' Cyan
    $windows = @(Get-VsCodeWindows)
    Write-Log ("VS Code windows found: {0} (process names: {1})" -f $windows.Count, (@($script:Settings.ProcessNames) -join ', ')) Cyan
    foreach ($w in $windows) {
        try { $all = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) }
        catch { Write-Log "  Could not read window: $($_.Exception.Message)" Red; continue }
        Write-Log ("Window '{0}': {1} accessible elements." -f $w.Current.Name, $all.Count) Cyan
        if ($all.Count -lt 50) {
            Write-Log '  Very few elements: VS Code is probably not exposing its accessibility tree. See README (start VS Code with --force-renderer-accessibility).' Yellow
        }
        foreach ($el in $all) {
            try { $name = "$($el.Current.Name)" } catch { continue }
            if (-not ($name -match 'Allow|Continue|Skip' -or $name -ieq 'Run')) { continue }
            $anc = Get-AncestorNames $el
            $chain = ($anc | Where-Object { $_ } | Select-Object -First 10) -join ' > '
            $ip = $null
            $canInvoke = $el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$ip)
            Write-Log ("  [{0}] '{1}' enabled={2} invoke={3} clickLabel={4} insideChat={5} ancestors: {6}" -f `
                    $el.Current.ControlType.ProgrammaticName, $name, $el.Current.IsEnabled, $canInvoke, `
                    (Test-ClickLabel $name), (Test-InsideAllowedArea $anc), $chain) Cyan
        }
    }
    Write-Log '=== Scan end ===' Cyan
}

function Read-ConsoleKeys {
    try {
        while ([Console]::KeyAvailable) {
            $k = [Console]::ReadKey($true).Key
            switch ($k) {
                'P' { Switch-Pause }
                'A' { if ($script:Settings.Mode -eq 'AutoClick') { Set-Mode 'AlertOnly' } else { Set-Mode 'AutoClick' } }
                'S' { $script:ScanRequested = $true }
                'Q' { $script:Quit = $true }
            }
        }
    }
    catch { }  # no console (e.g. hidden window): use the tray menu
}

# ----------------------------------------------------------------------------------------------
# Main
# ----------------------------------------------------------------------------------------------

try {
    if ($SmokeTest) {
        Write-Log 'Smoke test: assemblies loaded.' Cyan
        New-Tray
        Invoke-Scan
        Invoke-Tick
        Write-Log 'Smoke test passed.' Green
        return
    }
    if ($ScanOnce) {
        Invoke-Scan
        Write-Log "Scan written to $($script:LogPath)" Cyan
        return
    }

    New-Tray
    Write-Log ("Started. Mode={0}, paused={1}, delay={2}s, labels=[{3}]. Keys: P pause, A mode, S scan, Q quit." -f `
            $script:Settings.Mode, $script:IsPaused, $script:Settings.ClickDelaySeconds, (@($script:Settings.ClickLabels) -join ', ')) Cyan
    Write-Log "Log file: $($script:LogPath)" Cyan
    if ($script:Settings.Mode -eq 'AutoClick') {
        Show-Alert 'Copilot Allow Clicker is running' "Clicks Copilot's Allow Once after $($script:Settings.ClickDelaySeconds)s. Press P in the console or use the tray to pause."
    }
    else {
        Show-Alert 'Copilot Allow Clicker is running' 'Alert only: it will tell you when Copilot is waiting.'
    }

    $lastPoll = [datetime]::MinValue
    while (-not $script:Quit) {
        if ($script:ScanRequested) {
            $script:ScanRequested = $false
            try { Invoke-Scan } catch { Write-Log "Scan error: $($_.Exception.Message)" Red }
            Start-Process notepad.exe -ArgumentList "`"$($script:LogPath)`""
        }
        $now = Get-Date
        if (($now - $lastPoll).TotalMilliseconds -ge [Math]::Max(250, [int]$script:Settings.PollIntervalMs)) {
            try { Invoke-Tick } catch { Write-Log "Watcher error (will keep going): $($_.Exception.Message)" Red }
            $lastPoll = Get-Date
        }
        Read-ConsoleKeys
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 100
    }
    Write-Log 'Exiting.' Cyan
}
finally {
    if ($script:Tray) { $script:Tray.Visible = $false; $script:Tray.Dispose() }
}
