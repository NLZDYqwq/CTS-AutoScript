param([string]$Key)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class Clk {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
"@

$cands = @(
    "E:\dsh文件\CTS-Studio\CtsStudio\bin\Release\.CtsStudioData\ui-probe.json",
    "$env:APPDATA\CtsStudio\ui-probe.json",
    "$env:LOCALAPPDATA\CtsStudio\ui-probe.json"
)
$f = $null; $newest = [DateTime]::MinValue
foreach ($c in $cands) { if (Test-Path $c) { $t = (Get-Item $c).LastWriteTime; if ($t -gt $newest) { $newest = $t; $f = $c } } }
if (-not $f) { Write-Host "no probe"; exit 1 }

$j = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
$el = $j.elements | Where-Object { $_.key -eq $Key } | Select-Object -First 1
if (-not $el) { Write-Host ("key not found: " + $Key); exit 1 }

$p = Get-Process CtsStudio -ErrorAction SilentlyContinue | Select-Object -First 1
if ($p) { [Clk]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Start-Sleep -Milliseconds 400 }

[Clk]::SetCursorPos([int]$el.cx, [int]$el.cy) | Out-Null
Start-Sleep -Milliseconds 200
[Clk]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
[Clk]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
Write-Host ("clicked " + $Key + " at " + $el.cx + "," + $el.cy)