<#
  Lists USB HID devices and prints what readable ones send.
  Usage:
    powershell -ExecutionPolicy Bypass -File Capture-Pedals.ps1            # list devices only
    powershell -ExecutionPolicy Bypass -File Capture-Pedals.ps1 -Seconds 30 # list, then capture for 30 s
#>
param([int]$Seconds = 0)

$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'PedalHid.cs')

$devices = [PedalHid]::ListDevices()
"=== HID devices ($($devices.Count)) ==="
$devices | ForEach-Object { $_.ToString() }

if ($Seconds -le 0) { return }

$readable = @($devices | Where-Object { $_.CanRead -and $_.InputReportLength -gt 0 })
if ($readable.Count -eq 0) { "No readable HID devices."; return }

"`n=== Capturing for $Seconds s from $($readable.Count) device(s). Press each pedal, one at a time. ==="
$queue = [PedalHid]::Captured
$stop = New-Object System.Threading.ManualResetEvent $false
$last = @{}
$lastKeys = ''
foreach ($d in $readable) {
    try { [PedalHid]::StartCapture($d, $stop) } catch { "skip $($d.Id): $_" }
}

$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    $item = $null
    while ($queue.TryDequeue([ref]$item)) {
        $id, $name, $hex = $item -split '\|', 3
        if ($last[$id] -ne $hex) {   # only show changes
            "{0:HH:mm:ss.fff}  {1}  {2,-30}  {3}" -f (Get-Date), $id, $name, $hex
            $last[$id] = $hex
        }
    }
    $keys = [PedalHid]::KeysDown()
    if ($keys -ne $lastKeys) {
        "{0:HH:mm:ss.fff}  KEYBOARD   keys down: {1}" -f (Get-Date), $(if ($keys) { $keys } else { '(none)' })
        $lastKeys = $keys
    }
    Start-Sleep -Milliseconds 20
}
$stop.Set() | Out-Null
"=== Done ==="
