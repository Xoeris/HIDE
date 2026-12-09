. "$PSScriptRoot\h.ps1"
$Ws = "$PSScriptRoot\ws"
$Settings = "$env:APPDATA\HIDE\settings.json"
$Sessions = "$env:APPDATA\HIDE\chats\sessions.json"

function Set-TestSettings($model, $effort = 'pro', $level = 1) {
  $d = Get-Content $Settings -Raw | ConvertFrom-Json
  $d | Add-Member -NotePropertyName 'assistant.model' -NotePropertyValue "$model" -Force
  $d | Add-Member -NotePropertyName 'assistant.approval' -NotePropertyValue 'Full' -Force
  $d | Add-Member -NotePropertyName 'assistant.effort' -NotePropertyValue $effort -Force
  $d | Add-Member -NotePropertyName 'assistant.effortLevel' -NotePropertyValue $level -Force
  $d | ConvertTo-Json -Depth 8 | Set-Content $Settings -Encoding utf8
}

function Start-HIDE {
  Get-Process HIDE -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Sleep 1
  $script:P = Start-Process $Exe -ArgumentList "`"$Ws`"" -PassThru
  Start-Sleep 10
  $script:P.Refresh(); $h = $script:P.MainWindowHandle
  [HW]::SetWindowPos($h,[IntPtr](-1),0,0,1700,900,0x40) | Out-Null
  [HW]::SetForegroundWindow($h) | Out-Null
  Start-Sleep 2
}

function Shot2($n) { $b = New-Object System.Drawing.Bitmap 1707,1000; $g=[System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0,0,0,0,$b.Size); $b.Save($Sp+$n); $g.Dispose(); $b.Dispose() }

function Sess-Count { if (Test-Path $Sessions) { try { (Get-Content $Sessions -Raw | ConvertFrom-Json).Count } catch { -1 } } else { 0 } }

# pastes the prompt into the chat box and presses Enter
function Send-Chat($text) {
  Click 1300 745 | Out-Null
  Set-Clipboard -Value $text
  Keys "^a"; Keys "^v"; Start-Sleep -m 400
  Keys "{ENTER}"
}

# waits until the chat stops working: the send button (green arrow) is back, i.e. the stop square is gone. Falls back to a timeout.
function Wait-Idle($maxSec = 120, $quietSec = 8) {
  $t0 = Get-Date; $last = ''; $same = 0
  while (((Get-Date) - $t0).TotalSeconds -lt $maxSec) {
    Start-Sleep 3
    $b = New-Object System.Drawing.Bitmap 1707,1000; $g=[System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0,0,0,0,$b.Size)
    # hash the chat message area so "no change for N seconds" means done
    $r = New-Object System.Drawing.Rectangle 1050,100,620,640
    $c = $b.Clone($r, $b.PixelFormat); $ms = New-Object System.IO.MemoryStream; $c.Save($ms,[System.Drawing.Imaging.ImageFormat]::Png)
    $hash = [BitConverter]::ToString((New-Object System.Security.Cryptography.SHA1Managed).ComputeHash($ms.ToArray()))
    $b.Dispose(); $c.Dispose(); $g.Dispose()
    if ($hash -eq $last) { $same += 3 } else { $same = 0; $last = $hash }
    if ($same -ge $quietSec) { break }
  }
  [math]::Round(((Get-Date) - $t0).TotalSeconds - $same, 0)
}

function Reset-Ws {
  bash "$PSScriptRoot\reset_ws.sh" | Out-Null
}
