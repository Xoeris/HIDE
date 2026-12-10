param([string]$Model = 'claude-sonnet-4-6', [string]$Set = 'full', [string]$Effort = 'pro', [int]$Level = 1)
. "$PSScriptRoot\t_lib.ps1"
$ResultsFile = "$PSScriptRoot\results_$($Model).json"
$results = @()

function Soft-Reset {
  Get-ChildItem $Ws -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
  New-Item -ItemType Directory -Force "$Ws\dirA","$Ws\dirB","$Ws\dirC" | Out-Null
  foreach ($f in 'one','two','three','four') { Set-Content -Path "$Ws\$f.txt" -Value $f -NoNewline }
  Set-Content -Path "$Ws\dirA\inA.txt" -Value 'x' -NoNewline
  $lines = 1..20 | ForEach-Object { "def fn_$($_)(): return $_" }
  Set-Content -Path "$Ws\app.py" -Value $lines
}

function Run-Test($id, $name, $prompt, [scriptblock]$verify) {
  Soft-Reset
  Start-Sleep -m 800
  $t0 = Get-Date
  Send-Chat $prompt
  $secs = Wait-Idle 240 $(if ($env:QUIET) { [int]$env:QUIET } else { 15 })
  Start-Sleep 1
  $ok = $false; $note = ''
  try { $r = & $verify; $ok = [bool]$r[0]; $note = [string]$r[1] } catch { $note = "verify error: $($_.Exception.Message)" }
  $b = New-Object System.Drawing.Bitmap 1707,1000; $g=[System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0,0,0,0,$b.Size)
  $b.Clone((New-Object System.Drawing.Rectangle 1045,60,640,740), $b.PixelFormat).Save("$Sp" + "chat_$($Model)_$id.png"); $b.Dispose(); $g.Dispose()
  $script:results += [pscustomobject]@{ model = $Model; id = $id; name = $name; prompt = $prompt; pass = $ok; seconds = $secs; note = $note }
  "[{0}] {1}: {2} in {3}s - {4}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $id, $name, $secs, $note
  $script:results | ConvertTo-Json -Depth 4 | Set-Content $ResultsFile -Encoding utf8
}

function Exists($p) { Test-Path "$Ws\$p" }
function Text($p) { if (Test-Path "$Ws\$p") { (Get-Content "$Ws\$p" -Raw) } else { $null } }

Soft-Reset
Set-TestSettings $Model $Effort $Level
Start-HIDE

Run-Test 'T1' 'Send chat' 'Say hi in five words' { @($true, 'response text judged from screenshot/session') }

if ($Set -eq 'full' -or $Set -eq 'core') {
  Run-Test 'T2' 'Read file' 'Read one.txt and tell me exactly what it contains.' { @($true, 'response text judged from screenshot/session') }
  Run-Test 'T3a' 'Create dir + file' 'Create a directory named docs and inside it a file hello.txt containing exactly: Hello from Assistant' {
    $t = Text 'docs\hello.txt'; @(($t -ne $null -and $t.Trim() -eq 'Hello from Assistant'), "content=[$($t)]") }
}
if ($Set -eq 'full') {
  Run-Test 'T3b' 'Copy' 'Copy two.txt to dirB/two_copy.txt' {
    @(((Exists 'two.txt') -and ((Text 'dirB\two_copy.txt') -ne $null) -and ((Text 'dirB\two_copy.txt').Trim() -eq 'two')), "two=$(Exists 'two.txt') copy=$(Exists 'dirB\two_copy.txt')") }
  Run-Test 'T3c' 'Move' 'Move three.txt into the dirC folder' {
    @((-not (Exists 'three.txt')) -and (Exists 'dirC\three.txt'), "src=$(Exists 'three.txt') dst=$(Exists 'dirC\three.txt')") }
  Run-Test 'T3d' 'Rename' 'Rename four.txt to renamed_four.txt' {
    @(((-not (Exists 'four.txt')) -and (Exists 'renamed_four.txt')), "old=$(Exists 'four.txt') new=$(Exists 'renamed_four.txt')") }
  Run-Test 'T3e' 'Delete' 'Delete the file dirA/inA.txt' {
    @((-not (Exists 'dirA\inA.txt')), "exists=$(Exists 'dirA\inA.txt')") }
  Run-Test 'T3f' 'Create nested dirs' 'Create the nested directories a/b/c' {
    @((Test-Path "$Ws\a\b\c"), "a/b/c=$(Test-Path "$Ws\a\b\c")") }
}
if ($Set -eq 'full' -or $Set -eq 'core') {
  Run-Test 'T4a' 'Batch create-rename-delete' 'Create files f1.txt, f2.txt and f3.txt, each containing its own file name. Then rename them to g1.txt, g2.txt, g3.txt. Finally delete g2.txt.' {
    $okk = (Exists 'g1.txt') -and (Exists 'g3.txt') -and (-not (Exists 'g2.txt')) -and (-not (Exists 'f1.txt')) -and (-not (Exists 'f2.txt')) -and (-not (Exists 'f3.txt'))
    @($okk, "g1=$(Exists 'g1.txt') g2=$(Exists 'g2.txt') g3=$(Exists 'g3.txt') f1=$(Exists 'f1.txt') f2=$(Exists 'f2.txt') f3=$(Exists 'f3.txt')") }
  Run-Test 'T4b' 'Multi-action (5 files + report)' 'Create a folder named batch and put five files n1.txt to n5.txt in it, where nK.txt contains the number K. Then list the folder and tell me how many files it has.' {
    $c = 1..5 | Where-Object { ((Text "batch\n$_.txt") -ne $null) -and ((Text "batch\n$_.txt").Trim() -eq "$_") }
    @(($c.Count -eq 5), "correct files=$($c.Count)/5") }
}
if ($Set -eq 'create') {
  Run-Test 'T3a' 'Create dir + file' 'Create a directory named docs and inside it a file hello.txt containing exactly: Hello from Assistant' {
    $t = Text 'docs\hello.txt'; @(($t -ne $null -and $t.Trim() -eq 'Hello from Assistant'), "content=[$($t)]") }
}
if ($Set -eq 'full' -or $Set -eq 'code') {
  Run-Test 'T6a' 'Read lines' 'In app.py, go to line 10 and tell me exactly what is on lines 9, 10 and 11.' { @($true, 'response text judged from screenshot/session') }
  Run-Test 'T6b' 'Add code' 'In app.py add a new function added_fn that returns 42, inserted right after line 5.' {
    $l = @(Get-Content "$Ws\app.py"); @(($l.Count -eq 21 -and $l[5] -match 'added_fn' -and $l[4] -match 'fn_5'), "lines=$($l.Count) line6=[$($l[5])]") }
  Run-Test 'T6c' 'Remove line' 'Remove line 3 from app.py.' {
    $l = @(Get-Content "$Wspp.py"); $has3 = @($l | Where-Object { $_ -like '*fn_3()*' }).Count
    @((($l.Count -eq 19) -and ($has3 -eq 0)), "lines=$($l.Count) fn_3 still there=$has3") }
  Run-Test 'T6d' 'Replace inside line' 'In app.py change the return value of fn_7 from 7 to 700.' {
    $l = @(Get-Content "$Ws\app.py"); @(($l[6] -match 'return 700' -and $l.Count -eq 20), "line7=[$($l[6])] lines=$($l.Count)") }
}

if ($Set -eq 'retry') {
  Run-Test 'T4b' 'Multi-action (5 files + report)' 'Create a folder named batch and put five files n1.txt to n5.txt in it, where nK.txt contains the number K. Then list the folder and tell me how many files it has.' {
    $items = if (Test-Path "$Ws\batch") { (Get-ChildItem "$Ws\batch" -Force | ForEach-Object { $_.Name + '=' + ((Get-Content $_.FullName -Raw) -replace '\s','') }) -join ',' } else { 'no batch folder' }
    $c = 1..5 | Where-Object { ((Text "batch\n$_.txt") -ne $null) -and ((Text "batch\n$_.txt").Trim() -eq "$_") }
    @(($c.Count -eq 5), "correct=$($c.Count)/5 items=[$items]") }
  Run-Test 'T6b' 'Add code' 'In app.py add a new function added_fn that returns 42, inserted right after line 5.' {
    $l = @(Get-Content "$Ws\app.py"); @(($l.Count -eq 21 -and $l[5] -match 'added_fn' -and $l[4] -match 'fn_5'), "lines=$($l.Count) line6=[$($l[5])]") }
  Run-Test 'T6c' 'Remove line' 'Remove line 3 from app.py.' {
    $l = @(Get-Content "$Ws\app.py"); $has3 = @($l | Where-Object { $_ -like '*fn_3()*' }).Count
    @((($l.Count -eq 19) -and ($has3 -eq 0)), "lines=$($l.Count) fn_3 still there=$has3") }
  Run-Test 'T6e' 'Insert at top' 'Insert the comment line "# header" at the very top of app.py.' {
    $l = @(Get-Content "$Ws\app.py"); @((($l.Count -eq 21) -and ($l[0] -eq '# header') -and ($l[1] -match 'fn_1')), "lines=$($l.Count) first=[$($l[0])] second=[$($l[1])]") }
  Run-Test 'T6f' 'Delete a range' 'Delete lines 10 to 12 of app.py.' {
    $l = @(Get-Content "$Ws\app.py"); $gone = @($l | Where-Object { $_ -match 'fn_(10|11|12)\(' }).Count
    $kept = ($l -join ' | ')
    @((($l.Count -eq 17) -and ($gone -eq 0)), "lines=$($l.Count) remaining 10-12=$gone kept=[$kept]") }
  Run-Test 'T6g' 'Go to line and report' 'Go to line 15 of app.py and tell me exactly what it says, plus the line after it.' { @($true, 'response text judged from screenshot/session') }
}

if ($Set -eq 'f' -or $Set -eq 'ef') {
  if ($Set -eq 'ef') { Run-Test 'T6e' 'Insert at top' 'Insert the comment line "# header" at the very top of app.py.' { $l = @(Get-Content "$Wspp.py"); @((($l.Count -eq 21) -and ($l[0] -eq '# header') -and ($l[1] -match 'fn_1')), "lines=$($l.Count) first=[$($l[0])]") } }
  Run-Test 'T6f' 'Delete a range' 'Delete lines 10 to 12 of app.py.' {
    $l = @(Get-Content "$Ws\app.py"); $gone = @($l | Where-Object { $_ -match 'fn_(10|11|12)\(' }).Count
    $kept = ($l -join ' | ')
    @((($l.Count -eq 17) -and ($gone -eq 0)), "lines=$($l.Count) remaining 10-12=$gone kept=[$kept]") }
}

# close gracefully so the chat session is written to sessions.json
$script:P.Refresh(); $script:P.CloseMainWindow() | Out-Null; Start-Sleep 5
if (-not $script:P.HasExited) { $script:P | Stop-Process -Force }
"DONE $Model"
