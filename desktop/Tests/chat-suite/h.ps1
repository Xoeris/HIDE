Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public class HW { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x,int y,int cx,int cy,uint f);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint f,int x,int y,uint d,int e);
[DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, int e); }
"@
[HW]::SetProcessDPIAware() | Out-Null
$Sp = "C:\Users\Acelbyte\AppData\Local\Temp\claude\D--Home-Projects-Users-Acelbyte-Categories-Programmings\fa344233-fb15-4074-bd5c-41c5da9eff0a\scratchpad\"
$Exe = "D:\Home\Projects\Users\Acelbyte\Categories\Programmings\projects\applications\HIDE\cross-platform-avalonia-cs\bin\Debug\net10.0\HIDE.exe"
function Launch($arg) {
  Get-Process HIDE -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Sleep 1
  if ($arg) { $p = Start-Process $Exe -ArgumentList "`"$arg`"" -PassThru } else { $p = Start-Process $Exe -PassThru }
  Start-Sleep 10
  $p.Refresh(); $h = $p.MainWindowHandle
  [HW]::SetWindowPos($h,[IntPtr](-1),0,0,1400,900,0x40) | Out-Null
  [HW]::SetForegroundWindow($h) | Out-Null
  Start-Sleep 1
  return $p
}
function MMove($x,$y){ [HW]::SetCursorPos($x,$y) | Out-Null; Start-Sleep -m 120 }
function Click($x,$y){ MMove $x $y; [HW]::mouse_event(2,0,0,0,0); Start-Sleep -m 60; [HW]::mouse_event(4,0,0,0,0); Start-Sleep -m 700 }
function RClick($x,$y){ MMove $x $y; [HW]::mouse_event(8,0,0,0,0); Start-Sleep -m 60; [HW]::mouse_event(16,0,0,0,0); Start-Sleep -m 700 }
function DClick($x,$y){ MMove $x $y; [HW]::mouse_event(2,0,0,0,0); [HW]::mouse_event(4,0,0,0,0); Start-Sleep -m 90; [HW]::mouse_event(2,0,0,0,0); [HW]::mouse_event(4,0,0,0,0); Start-Sleep -m 800 }
function KeyDown($vk){ [HW]::keybd_event($vk,0,0,0) }
function KeyUp($vk){ [HW]::keybd_event($vk,0,2,0) }
function CtrlClick($x,$y){ KeyDown 0x11; Click $x $y; KeyUp 0x11 }
function ShiftClick($x,$y){ KeyDown 0x10; Click $x $y; KeyUp 0x10 }
function Drag($x1,$y1,$x2,$y2,[switch]$Ctrl){
  MMove $x1 $y1; [HW]::mouse_event(2,0,0,0,0); Start-Sleep -m 150
  $steps = 12
  for ($i=1; $i -le $steps; $i++) { MMove ($x1 + ($x2-$x1)*$i/$steps) ($y1 + ($y2-$y1)*$i/$steps); Start-Sleep -m 40 }
  Start-Sleep -m 300
  if ($Ctrl) { KeyDown 0x11 }
  [HW]::mouse_event(4,0,0,0,0); Start-Sleep -m 100
  if ($Ctrl) { KeyUp 0x11 }
  Start-Sleep -m 900
}
function Shot($n){ $b = New-Object System.Drawing.Bitmap 1400,900; $g=[System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0,0,0,0,$b.Size); $b.Save($Sp+$n); $g.Dispose(); $b.Dispose() }
function Keys($s){ [System.Windows.Forms.SendKeys]::SendWait($s); Start-Sleep -m 500 }
