#!/usr/bin/env bash
# Builds PedalShortcuts.exe with the .NET Framework compiler that ships with Windows, installs it to
# %LOCALAPPDATA%\PedalShortcuts, runs the self-test, and (with --start) launches it.
# An existing installed config is never overwritten; the repo copy is only used for a first install.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
csc=/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe
win_local="$(powershell.exe -NoProfile -Command '$env:LOCALAPPDATA' | tr -d '\r')"
dest="$(wslpath -u "$win_local")/PedalShortcuts"
mkdir -p "$dest" "$dest/backgrounds"

# Stop a running copy so the exe can be replaced.
powershell.exe -NoProfile -Command 'Get-Process PedalShortcuts -ErrorAction SilentlyContinue | Stop-Process; Start-Sleep -Milliseconds 300' >/dev/null

rm -f "$dest"/*.cs
cp "$here"/PedalShortcuts.cs "$here"/ConfigDoc.cs "$here"/Menu.cs "$here"/Discovery.cs "$dest/"
wpf='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
(cd "$dest" && "$csc" /nologo /target:winexe /optimize+ /out:PedalShortcuts.exe \
    /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll \
    "/r:$wpf\UIAutomationClient.dll" "/r:$wpf\UIAutomationTypes.dll" "/r:$wpf\WindowsBase.dll" \
    PedalShortcuts.cs ConfigDoc.cs Menu.cs Discovery.cs | tr -d '\r')
[ -f "$dest/PedalShortcuts.exe" ] && [ "$dest/PedalShortcuts.exe" -nt "$dest/PedalShortcuts.cs" ] || { echo "build failed"; exit 1; }
[ -f "$dest/pedal-shortcuts.json" ] || cp "$here/pedal-shortcuts.json" "$dest/"
cp "$here/pedal-shortcuts.json" "$dest/pedal-shortcuts.default.json"

# Self-test runs against the repo's default layout, not the user's possibly edited copy.
exe_win="$(wslpath -w "$dest/PedalShortcuts.exe")"
cfg_win="$(wslpath -w "$dest/pedal-shortcuts.default.json")"
powershell.exe -NoProfile -Command "\$p = Start-Process -FilePath '$exe_win' -ArgumentList '--selftest','--config','\"$cfg_win\"' -Wait -PassThru; exit \$p.ExitCode" \
    && status=0 || status=$?
tr -d '\r' < "$dest/selftest.txt"
[ "$status" -eq 0 ] || { echo "self-test failed (exit $status)"; exit "$status"; }

if [ "${1:-}" = "--start" ]; then
    powershell.exe -NoProfile -Command "Start-Process -FilePath '$exe_win'" >/dev/null
    echo "started: $exe_win"
fi
echo "installed: $(wslpath -w "$dest")"
