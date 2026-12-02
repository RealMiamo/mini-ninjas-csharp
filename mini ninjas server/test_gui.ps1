# Click the server window's buttons for real.
#
# A window that opens is not a window that works -- the lesson from the studio, where a dead button
# was a silent ReferenceError and looked exactly like a button. So this drives the actual form
# through UI Automation and, after every click, asks the SOCKET whether the thing the button claimed
# to do actually happened.
#
# The thing most worth proving is that the list holds SEVERAL servers and each row tells the truth
# about itself:
#
#   New server    -> a row appears, off
#   Change level  -> the row shows it, and it is what the server starts on
#   Start         -> that row turns on, and the port the row shows is the port that answers
#   Change port   -> the server moves, the new port answers and the old one goes quiet
#   a second one  -> two rows on at once, two ports answering, two entries in the registry
#   Stop one      -> that row goes off while the other stays on
#   Delete        -> the row is gone, the other is untouched
#   close         -> everything is off and the browser's list is empty
#
# Nothing here TYPES. UIA's SetValue writes the text a NumericUpDown is showing without the control
# ever parsing it, so the port read back as the old number, intermittently; SendKeys needs real
# foreground focus, which a test cannot rely on. So the port is driven by the spinner's own Up button
# and by letting a server pick a free one -- both real affordances, neither dependent on focus.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$dir   = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe   = Join-Path $dir "MiniNinjasServer.exe"
$reg   = Join-Path $env:LOCALAPPDATA "MiniNinjasMP\servers"
$fails = @()

# ⚠ NEVER TOUCH THE REAL SETTINGS FILE. This used to move server-settings.json aside and restore
# it, which collided with a window that was actually in use: the restore brought back a level that
# had been changed away from, the session went with it, and a player loaded into it and fell
# through the terrain. MNMP_SETTINGS points this run at a scratch file instead.
$cfg = Join-Path $env:TEMP ("mnmp-test-" + [guid]::NewGuid().ToString("N") + ".json")
$env:MNMP_SETTINGS = $cfg

# ⚠ SEED THE GAME FOLDER, don't let the run auto-detect it. With the scratch file empty the app
# falls back to Steam auto-detect, and on a machine with TWO Steam libraries that picked the other
# install -- which has one custom level instead of eight, so "the level list is filled" failed and
# then 'pooltest' was missing from the dropdown. Neither was a real defect; the test was just
# pointed at the wrong copy of the game. The real settings file is READ, never written, which keeps
# the rule above intact.
$realCfg = Join-Path $PSScriptRoot "server-settings.json"
if (Test-Path $realCfg) {
  try {
    $g = (Get-Content -Raw -LiteralPath $realCfg | ConvertFrom-Json).game
    if ($g -and (Test-Path (Join-Path $g "Scenes\Locations"))) {
      @{ game = $g } | ConvertTo-Json | Set-Content -LiteralPath $cfg -Encoding utf8
      Write-Host "  (game folder seeded from server-settings.json: $g)"
    }
  } catch { }
}

# ⚠ And refuse to run at all while a server window is open: this test starts and stops servers and
# clears registry entries, which would take someone's live session down mid-game.
$busy = @(Get-Process MiniNinjasServer -ErrorAction SilentlyContinue)
if ($busy.Count) {
  Write-Host ("  SKIP   a server window is already running (pid " + $busy[0].Id + ") -- close it " +
              "first; this test starts and stops servers and would interrupt a live session.")
  exit 2
}

function Check($label, $ok, $detail) {
  $tag = if ($ok) { "  PASS  " } else { "  FAIL  " }
  Write-Host ($tag + $label + $(if ($detail) { "   $detail" } else { "" }))
  if (-not $ok) { $script:fails += $label }
}

# ask a server over UDP, the way the game does
function Hello($port) {
  if (-not $port) { return $null }
  $c = New-Object System.Net.Sockets.UdpClient
  try {
    $c.Client.ReceiveTimeout = 1200
    $b = [Text.Encoding]::UTF8.GetBytes('{"t":"hello"}')
    [void]$c.Send($b, $b.Length, "127.0.0.1", [int]$port)
    $ep = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
    return [Text.Encoding]::UTF8.GetString($c.Receive([ref]$ep)) | ConvertFrom-Json
  } catch { return $null } finally { $c.Close() }
}
function Entries { (Get-ChildItem $reg -Filter *.json -ErrorAction SilentlyContinue | Measure-Object).Count }

# ⚠ WAIT for the count, do not sample it once. Writing and removing a registry entry is
# asynchronous: the socket thread does it, not the click. Checking with
#     Check "..." ((Entries) -eq ($before + 2)) "$(Entries) entr(y/ies)"
# calls Entries TWICE -- once for the verdict and again for the message -- so an entry that landed
# between the two reads made the check fail while printing the number it wanted ("2 entr(y/ies)" on
# a check that expected 2). That looked like a server bug for three checks in a row and was a race
# in the test. Returns the final count either way, so the message always reports what was really
# there at the moment of the verdict.
function WaitEntries([int]$want, [double]$seconds = 6) {
  $deadline = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $deadline) {
    if ((Entries) -eq $want) { break }
    Start-Sleep -Milliseconds 150
  }
  return (Entries)
}

# Join a server the way the game does, and keep the socket so positions can be sent from it.
function JoinAs($port, $who) {
  $c = New-Object System.Net.Sockets.UdpClient
  $c.Client.ReceiveTimeout = 1500
  $b = [Text.Encoding]::UTF8.GetBytes((@{ t = "join"; name = $who } | ConvertTo-Json -Compress))
  [void]$c.Send($b, $b.Length, "127.0.0.1", [int]$port)
  $ep = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
  try {
    $r = [Text.Encoding]::UTF8.GetString($c.Receive([ref]$ep)) | ConvertFrom-Json
    return @{ sock = $c; pid = $r.pid; key = $r.key }
  } catch { $c.Close(); return $null }
}
function SendPos($j, $port, $x, $y, $z) {
  $msg = @{ t = "pos"; pid = $j.pid; key = $j.key; p = @($x, $y, $z); h = 1.25; speed = 42.5 }
  $b = [Text.Encoding]::UTF8.GetBytes(($msg | ConvertTo-Json -Compress))
  [void]$j.sock.Send($b, $b.Length, "127.0.0.1", [int]$port)
  Start-Sleep -Milliseconds 250
}
# a ListView by its accessible name -- there are two in this window now
function NamedRows($root, $name) {
  $lv = Find $root ([Windows.Automation.ControlType]::Table) $name
  if (-not $lv) { $lv = Find $root ([Windows.Automation.ControlType]::List) $name }
  if (-not $lv) { return @() }
  $out = @()
  foreach ($it in $lv.FindAll([Windows.Automation.TreeScope]::Descendants,
      (New-Object Windows.Automation.PropertyCondition(
        [Windows.Automation.AutomationElement]::ControlTypeProperty,
        [Windows.Automation.ControlType]::ListItem)))) {
    $cells = @()
    foreach ($k in $it.FindAll([Windows.Automation.TreeScope]::Children,
                               [Windows.Automation.Condition]::TrueCondition)) { $cells += $k.Current.Name }
    $out += [pscustomobject]@{ El = $it; Cells = $cells; Text = ($cells -join " | ") }
  }
  return $out
}
function BoxText($root, $name) {
  $e = Find $root ([Windows.Automation.ControlType]::Edit) $name
  if (-not $e) { return "" }
  try { return $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return "" }
}

function ByType($root, $type) {
  $root.FindAll([Windows.Automation.TreeScope]::Descendants,
    (New-Object Windows.Automation.PropertyCondition(
      [Windows.Automation.AutomationElement]::ControlTypeProperty, $type)))
}
function Find($root, $type, $name) {
  $root.FindFirst([Windows.Automation.TreeScope]::Descendants,
    (New-Object Windows.Automation.AndCondition(
      (New-Object Windows.Automation.PropertyCondition(
        [Windows.Automation.AutomationElement]::ControlTypeProperty, $type)),
      (New-Object Windows.Automation.PropertyCondition(
        [Windows.Automation.AutomationElement]::NameProperty, $name)))))
}
# ⚠ Match a button by the START of its name. WinForms turns "&&" into a single "&" in the name it
# reports, so an exact match on the label in the source is not the same string at all.
function ClickLike($root, $prefix) {
  foreach ($b in ByType $root ([Windows.Automation.ControlType]::Button)) {
    if ($b.Current.Name.StartsWith($prefix)) {
      $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
      Start-Sleep -Milliseconds 900
      return
    }
  }
  throw "no button whose name starts with '$prefix'"
}
function Click($root, $name) {
  $b = Find $root ([Windows.Automation.ControlType]::Button) $name
  if (-not $b) { throw "no button named '$name'" }
  $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 900
}

# Pick the level from the dropdown rather than typing it, and search the COMBO for the item: the
# server rows are ListItems too, so a window-wide search finds those as well.
function PickLevel($combo, $name) {
  $exp = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
  # ⚠ RETRY, don't sleep once. A dropdown's ListItems are created by the control when it drops
  # down, so a single fixed wait is a race: this threw "no level 'pooltest' in the dropdown" on a
  # run where the level list itself had already been checked as holding all eight. Re-expanding
  # each round matters too -- an expand that did not take leaves nothing to find.
  $cond = New-Object Windows.Automation.AndCondition(
    (New-Object Windows.Automation.PropertyCondition(
      [Windows.Automation.AutomationElement]::ControlTypeProperty,
      [Windows.Automation.ControlType]::ListItem)),
    (New-Object Windows.Automation.PropertyCondition(
      [Windows.Automation.AutomationElement]::NameProperty, $name)))
  $item = $null
  $deadline = (Get-Date).AddSeconds(6)
  while (-not $item -and (Get-Date) -lt $deadline) {
    try { $exp.Expand() } catch {}
    Start-Sleep -Milliseconds 300
    $item = $combo.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
  }
  if (-not $item) { try { $exp.Collapse() } catch {}; throw "no level '$name' in the dropdown" }
  $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 400
  try { $exp.Collapse() } catch {}
  Start-Sleep -Milliseconds 300
}

# the Up button belonging to the PORT spinner, not the player-count one
function PortUp($root) {
  $spin = Find $root ([Windows.Automation.ControlType]::Spinner) "Port"
  $up = Find $spin ([Windows.Automation.ControlType]::Button) "Up"
  if (-not $up) { throw "the port spinner has no Up button" }
  $up.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 400
}

# a row is a ListItem whose child Text elements are the cells: name | port | players | level | on/off
# Callers wrap this in @(): PowerShell unwraps a one-element array and .Count on the bare object is
# $null, which made every "exactly one row" check fail while the row itself was correct.
function Rows($root) {
  $out = @()
  foreach ($it in ByType $root ([Windows.Automation.ControlType]::ListItem)) {
    $cells = @()
    foreach ($k in $it.FindAll([Windows.Automation.TreeScope]::Children,
                               [Windows.Automation.Condition]::TrueCondition)) {
      $cells += $k.Current.Name
    }
    $out += [pscustomobject]@{ El = $it; Cells = $cells; Text = ($cells -join " | ") }
  }
  return $out
}
function SelectRow($root, $i) {
  $r = @(Rows $root)
  $r[$i].El.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 400
}
function StatusText($root) {
  foreach ($t in ByType $root ([Windows.Automation.ControlType]::Text)) {
    if ($t.Current.Name -match 'server\(s\)|no servers yet') { return $t.Current.Name }
  }
  return ""
}

# The scratch settings file does not exist yet, so the list starts empty by construction.
#
# ⚠ CLEAR EVERY ENTRY, not just the ones that stopped beating. This used to spare any entry younger
# than 12s so a live server's row could never be deleted -- but the check above has ALREADY proved
# no MiniNinjasServer process is running, so every entry here is orphaned by definition and the
# exception protected nothing. What it did instead: run this test twice in a row and the previous
# run's entry is still only seconds old, so it was spared, counted into $before as 1, and then aged
# out DURING the run. Every later count came out one lower than expected and three checks failed
# ("both are on the browser's list", "Stop -> it leaves the browser's list", "closing the window
# clears the browser's list") while the server was behaving perfectly -- 2 running, 1 after Stop,
# 0 after close were all exactly right.
Get-ChildItem $reg -Filter *.json -ErrorAction SilentlyContinue |
  ForEach-Object { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
$before = (Entries)
if ($before -ne 0) {
  Write-Host "  NOTE   $before registry entr(y/ies) could not be cleared; counts are relative to that"
}

$p = Start-Process -FilePath $exe -PassThru
try {
  $root = $null
  $deadline = (Get-Date).AddSeconds(30)
  while ((Get-Date) -lt $deadline -and -not $root) {
    Start-Sleep -Milliseconds 500
    $p.Refresh()
    if ($p.MainWindowHandle -ne 0) {
      $root = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    }
  }
  Check "the window opens" ($null -ne $root) ""
  if (-not $root) { exit 1 }

  $levelBox = Find $root ([Windows.Automation.ControlType]::ComboBox) "Level"
  $logBox   = $root.FindFirst([Windows.Automation.TreeScope]::Descendants,
    (New-Object Windows.Automation.PropertyCondition(
      [Windows.Automation.AutomationElement]::ControlTypeProperty,
      [Windows.Automation.ControlType]::Edit)))
  Check "the window has a level box" ($null -ne $levelBox) ""

  # the level list must already be filled from the game folder, with nothing clicked
  $logText = ""
  try { $logText = $logBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch {}
  $listed = 0
  if ($logText -match "(\d+) custom level") { $listed = [int]$Matches[1] }
  Check "the level list is filled from the game folder, unprompted" ($listed -ge 5) "$listed level(s) found"
  Check "the list starts empty" ((@(Rows $root)).Count -eq 0) (StatusText $root)

  # ---- one server
  Click $root "New server"
  $rows = @(Rows $root)
  Check "New server -> one row appears, off" (($rows.Count -eq 1) -and ($rows[0].Cells[4] -eq "off")) $rows[0].Text

  PickLevel $levelBox "pooltest"
  Click $root "Change level"
  $rows = @(Rows $root)
  Check "Change level on a stopped row -> the row shows what it will start on" ($rows[0].Cells[3] -eq "pooltest") $rows[0].Text

  Click $root "Start"
  $rows = @(Rows $root)
  $portA = $rows[0].Cells[1] -as [int]
  $info = Hello $portA
  Check "Start -> the row says on, with a real port" (($rows[0].Cells[4] -eq "on") -and ($portA -gt 0)) $rows[0].Text
  Check "Start -> the port the row shows is the port that answers" ($null -ne $info -and $info.t -eq "info") $(if ($info) { "port $portA, level '$($info.level)'" } else { "port ${portA}: no answer" })
  Check "Start -> it started on the level the row showed" ($info.level -eq "pooltest") "level '$($info.level)'"
  # ⚠ NEVER CLICKED here: it starts real game copies. Its STATE is what the test checks --
  # copies join a session, so the button must be dead until there is one to join.
  $lc = Find $root ([Windows.Automation.ControlType]::Button) "Launch copies"
  Check "Launch copies is there and live" (($null -ne $lc) -and $lc.Current.IsEnabled) ""
  $n = WaitEntries ($before + 1)
  Check "Start -> one entry on the browser's list" ($n -eq ($before + 1)) "$n entr(y/ies)"

  # ---- Change port, with the spinner rather than the keyboard
  PortUp $root
  Click $root "Change port"
  $rows = @(Rows $root)
  $portB = $rows[0].Cells[1] -as [int]
  $new = Hello $portB
  $old = Hello $portA
  Check "Change port -> the row moves to the next port" ($portB -eq ($portA + 1)) "$portA -> $portB"
  Check "Change port -> the new port answers" ($null -ne $new -and $new.t -eq "info") $(if ($new) { "ok" } else { "no answer" })
  Check "Change port -> the old port goes quiet" ($null -eq $old) $(if ($old) { "STILL ANSWERING" } else { "silent" })
  Check "Change port -> the level survived the move" ($new.level -eq "pooltest") "level '$($new.level)'"

  # ---- the update rate: the setting the author asked for, checked on the wire
  # The spinner Up button is used for the same reason as the port: nothing here types.
  $ts = Find $root ([Windows.Automation.ControlType]::Spinner) "Updates/s"
  $tu = Find $ts ([Windows.Automation.ControlType]::Button) "Up"
  Check "there is an updates/s setting" (($null -ne $ts) -and ($null -ne $tu)) ""
  if ($tu) {
    # ⚠ NOT $before -- that name already holds the registry-entry baseline set near the top.
    # Reusing it here overwrote 0 with a TICK RATE (20), so the three later registry checks
    # expected 22, 21 and 20 entries and could never pass, however correctly the server behaved.
    $tickBefore = (Hello $portB).tick
    $tu.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 300
    ClickLike $root "Change rate"
    $after = (Hello $portB).tick
    Check "the server reports the rate it was asked for" ($after -eq ($tickBefore + 1))       "$tickBefore -> $after"
    # and it is really ticking at it: count snapshots over a second
    $j0 = JoinAs $portB "ratecheck"
    if ($j0) {
      SendPos $j0 $portB 1 1 1
      $n = 0
      $j0.sock.Client.ReceiveTimeout = 1500
      $deadline = (Get-Date).AddSeconds(1)
      $epr = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
      while ((Get-Date) -lt $deadline) {
        try { [void]$j0.sock.Receive([ref]$epr); $n++ } catch { break }
      }
      Check "and it really sends about that many snapshots a second" ($n -ge ($after - 6))             "$n in a second, asked for $after"
      $j0.sock.Close()
    }
  }

  # ---- a SECOND server, at the same time
  Click $root "New server"
  $rows = @(Rows $root)
  Check "New server again -> two rows" ($rows.Count -eq 2) ($rows.Text -join "   //   ")
  Check "the first is still on while the second is off" (($rows[0].Cells[4] -eq "on") -and ($rows[1].Cells[4] -eq "off")) ($rows.Text -join "   //   ")

  Click $root "Start"
  $rows = @(Rows $root)
  $port2 = $rows[1].Cells[1] -as [int]
  $a = Hello $portB
  $b = Hello $port2
  Check "two servers are on at once" (($rows[0].Cells[4] -eq "on") -and ($rows[1].Cells[4] -eq "on")) ($rows.Text -join "   //   ")
  Check "both ports answer" (($null -ne $a) -and ($null -ne $b)) "$portB=$(if($a){'ok'}else{'silent'}) $port2=$(if($b){'ok'}else{'silent'})"
  Check "they are two different servers, not one listed twice" (($a.id) -and ($b.id) -and ($a.id -ne $b.id)) "ids $($a.id) / $($b.id)"
  Check "each keeps its own level" (($a.level -eq "pooltest") -and ($b.level -ne "pooltest")) "'$($a.level)' / '$($b.level)'"
  $n = WaitEntries ($before + 2)
  Check "both are on the browser's list" ($n -eq ($before + 2)) "$n entr(y/ies)"
  Check "the status line counts them" ((StatusText $root) -match "2 server\(s\), 2 on") (StatusText $root)

  # ---- stop ONE of them
  SelectRow $root 0
  Click $root "Stop"
  $rows = @(Rows $root)
  $a = Hello $portB
  $b = Hello $port2
  Check "Stop -> only that row goes off" (($rows[0].Cells[4] -eq "off") -and ($rows[1].Cells[4] -eq "on")) ($rows.Text -join "   //   ")
  Check "Stop -> its port falls silent" ($null -eq $a) $(if ($a) { "STILL ANSWERING" } else { "silent" })
  Check "Stop -> the other one is untouched" ($null -ne $b) $(if ($b) { "still ok" } else { "ALSO WENT DOWN" })
  # ⚠ STILL LIVE with the server off: launching copies is not tied to a session. They join one
  # if a running server is picked, and otherwise just open with the in-game browser.
  $lc = Find $root ([Windows.Automation.ControlType]::Button) "Launch copies"
  Check "Launch copies stays live when the picked server is off" `
        (($null -ne $lc) -and $lc.Current.IsEnabled) ""
  $n = WaitEntries ($before + 1)
  Check "Stop -> it leaves the browser's list" ($n -eq ($before + 1)) "$n entr(y/ies)"

  # ---- delete the stopped one
  SelectRow $root 0
  Click $root "Delete"
  $rows = @(Rows $root)
  $b = Hello $port2
  Check "Delete -> the row is gone" ($rows.Count -eq 1) ($rows.Text -join "   //   ")
  Check "Delete -> what is left is the other one, still on" ((($rows[0].Cells[1] -as [int]) -eq $port2) -and ($rows[0].Cells[4] -eq "on")) $rows[0].Text
  Check "Delete -> the other one never noticed" ($null -ne $b) $(if ($b) { "still ok" } else { "WENT DOWN" })

  # ---- the OTHER view: who is in this server, and what it is saying
  #
  # The author: "a way too see every message the server sends and recievs ... only per server" and "a
  # button too view between manually updating server settings and vieweing server player
  # information". So: join for real, then check the window shows that player and those packets.
  $join = JoinAs $port2 "harness"
  Check "a player can join the watched server" ($null -ne $join -and $join.pid -ge 1) `
        $(if ($join) { "player $($join.pid)" } else { "join refused" })
  SendPos $join $port2 111 222 333

  ClickLike $root "Players"
  Start-Sleep -Milliseconds 900
  $settingsGone = $null -eq (Find $root ([Windows.Automation.ControlType]::Button) "Rescan levels")
  Check "the button swaps the settings away for the player view" $settingsGone ""

  $pr = @(NamedRows $root "players")
  Check "the player is listed, with the position it sent" `
        (($pr.Count -eq 1) -and ($pr[0].Cells[3] -eq "111, 222, 333")) `
        $(if ($pr.Count) { $pr[0].Text } else { "no rows" })
  Check "the player's name and slot are shown" `
        (($pr[0].Cells[0] -eq [string]$join.pid) -and ($pr[0].Cells[1] -eq "harness")) $pr[0].Text

  # ⚠ Ask something AFTER opening the view. The tap only records while someone is watching -- that
  # is what makes it free the rest of the time -- so the join above, which happened before the
  # view was open, is deliberately not in the box.
  $probe = Hello $port2
  Start-Sleep -Milliseconds 800
  $tr = BoxText $root "traffic"
  Check "the traffic box shows what came IN" ($tr -match '"t":"hello"') `
        $(($tr -split "`r?`n" | Where-Object { $_ -match "hello" } | Select-Object -Last 1))
  Check "and what went OUT in reply" (($tr -match 'OUT') -and ($tr -match '"t":"info"')) `
        $(($tr -split "`r?`n" | Where-Object { $_ -match "info" } | Select-Object -Last 1))
  Check "the 20/s flood is NOT shown until asked for" ($tr -notmatch '"t":"snap"') ""

  # tick the flood on and the position packets appear
  $fl = Find $root ([Windows.Automation.ControlType]::CheckBox) "show the 20/s position + snapshot packets"
  Check "the flood switch is there" ($null -ne $fl) ""
  if ($fl) {
    $fl.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Start-Sleep -Milliseconds 500
    SendPos $join $port2 1 2 3
    Start-Sleep -Milliseconds 900
    $tr2 = BoxText $root "traffic"
    Check "with it on, the position packets show up" ($tr2 -match '"t":"pos"') `
          $(($tr2 -split "`r?`n" | Where-Object { $_ -match "pos" } | Select-Object -Last 1))
  }

  # ⚠ one server only: the other server's traffic must never appear in this view
  $other = @(Rows $root)
  Check "the view is this server alone, not every server at once" `
        ((BoxText $root "traffic") -notmatch ":$portB") "watching $port2, not $portB"

  ClickLike $root "<< Server"
  Start-Sleep -Milliseconds 700
  Check "the button swaps back to the settings" `
        ($null -ne (Find $root ([Windows.Automation.ControlType]::Button) "Rescan levels")) ""
  if ($join) { $join.sock.Close() }

  # ---- closing the window must take the running one down with it
  [void]$p.CloseMainWindow()
  Start-Sleep -Milliseconds 1500
  $b = Hello $port2
  Check "closing the window stops what was running" ($null -eq $b) $(if ($b) { "STILL ANSWERING" } else { "silent" })
  $n = WaitEntries $before
  Check "closing the window clears the browser's list" ($n -eq $before) "$n entr(y/ies)"
}
finally {
  $p.Refresh()
  if (-not $p.HasExited) {
    [void]$p.CloseMainWindow(); Start-Sleep -Milliseconds 1200
    $p.Refresh(); if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
  }
  Remove-Item $cfg -Force -ErrorAction SilentlyContinue
  Remove-Item env:MNMP_SETTINGS -ErrorAction SilentlyContinue
}
Write-Host ""
Write-Host ("{0} check(s) failed" -f $fails.Count)
if ($fails.Count) { exit 1 } else { exit 0 }
