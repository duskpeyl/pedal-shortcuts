<#
  Shows every key press/release with the device that sent it, so pedal keys can be told apart from keyboard typing.
  Usage: powershell -ExecutionPolicy Bypass -File Capture-RawKeys.ps1 -Seconds 60
#>
param([int]$Seconds = 60)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Path (Join-Path $PSScriptRoot 'RawKeys.cs')

function Short([string]$dev) {
    if ($dev -match 'VID_([0-9A-F]{4})&PID_([0-9A-F]{4})') { $id = "$($Matches[1]):$($Matches[2])" } else { $id = $dev }
    if ($id -eq '07B4:0294') { return 'PEDAL RS-31N' }
    if ($id -match '^05F3:') { return 'PEDAL Infinity' }
    if ($dev -match 'ATK3001') { return 'laptop keyboard' }
    if ($dev -eq '(injected/no device)') { return 'injected (software)' }
    return "other ($id)"
}

"=== Capturing keys for $Seconds s. Press each pedal one at a time (left, middle, right), ~2 s apart. ==="
$thread = [RawKeys]::Start($Seconds)
$item = $null
while ($thread.IsAlive -or [RawKeys]::Events.Count -gt 0) {
    while ([RawKeys]::Events.TryDequeue([ref]$item)) {
        $time, $dev, $vk, $dir = $item -split '\|', 4
        $name = [System.Windows.Forms.Keys]0
        try { $name = [Enum]::ToObject([System.Windows.Forms.Keys], [int]$vk) } catch { }
        $src = Short $dev
        # Privacy: for non-pedal devices only show modifier keys (Shift/Ctrl/Alt/Win), not what was typed.
        $isModifier = @(0x10,0x11,0x12,0x5B,0x5C,0xA0,0xA1,0xA2,0xA3,0xA4,0xA5) -contains [int]$vk
        if ($src -notlike 'PEDAL*' -and -not $isModifier) { continue }
        "{0}  {1,-22} {2,-5} vk=0x{3:X2} {4}" -f $time, $src, $dir, [int]$vk, $name
    }
    Start-Sleep -Milliseconds 20
}
"=== Done ==="
