# Assert-based test of the pure maths of the live wall. Run: powershell -ExecutionPolicy Bypass -File src\tests\LiveLogic.Tests.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -Path "$PSScriptRoot\..\RBX Alt Manager\Classes\LiveLogic.cs" -ReferencedAssemblies System.Drawing

$L = [RBX_Alt_Manager.Classes.LiveLogic]
function Rect($x, $y, $w, $h) { New-Object System.Drawing.Rectangle $x, $y, $w, $h }
function Size($w, $h) { New-Object System.Drawing.Size $w, $h }
function Check($what, $got, $want) { if ("$got" -ne "$want") { throw "$what : expected $want, got $got" } }
function Clipped($source, $dest, $area) { $part = Rect 0 0 0 0; $v = $L::Clip($source, $dest, $area, [ref]$part); "$v $part" }

Check 'fit wide source'  ($L::Fit((Size 800 400), (Rect 10 20 200 200))) (Rect 10 70 200 100)
Check 'fit tall source'  ($L::Fit((Size 400 800), (Rect 0 0 200 200)))  (Rect 50 0 100 200)
Check 'fit zero source'  ($L::Fit((Size 0 0), (Rect 0 0 200 200)))      (Rect 0 0 0 0)
Check 'fit zero tile'    ($L::Fit((Size 800 400), (Rect 0 0 0 100)))    (Rect 0 0 0 0)

$dest = Rect 0 100 200 100; $src = Size 800 400; $view = Rect 0 36 1000 500; $none = "$(Rect 0 0 0 0) $(Rect 0 0 0 0)"
Check 'fully visible'  (Clipped $src $dest $view)              "$dest $(Rect 0 0 800 400)"
Check 'clipped top'    (Clipped $src (Rect 0 11 200 100) $view)   "$(Rect 0 36 200 75) $(Rect 0 100 800 300)"
Check 'clipped bottom' (Clipped $src (Rect 0 486 200 100) $view)  "$(Rect 0 486 200 50) $(Rect 0 0 800 200)"
Check 'fully above'    (Clipped $src (Rect 0 -100 200 100) $view) $none
Check 'fully below'    (Clipped $src (Rect 0 600 200 100) $view)  $none
Check 'empty clip'     (Clipped $src $dest (Rect 0 0 0 0))        $none
Check 'zero dest'      (Clipped $src (Rect 0 0 0 0) $view)        $none

Check 'slot placement' ($L::Outer((Rect 300 100 800 600), 7, 0, 7, 7)) (Rect 293 100 814 607)

$work = Rect 0 0 1920 1040
Check 'grow fits'            ($L::Grow((Rect 100 100 1000 600), 50, 80, $work))     (Rect 100 100 1050 680)
Check 'grow clamped'         ($L::Grow((Rect 0 0 1000 600), 5000, 5000, $work))     (Rect 0 0 1920 1040)
Check 'grow shifts left up'  ($L::Grow((Rect 800 400 1000 600), 300, 200, $work))   (Rect 620 240 1300 800)
Check 'grow one side only'   ($L::Grow((Rect 100 100 1000 600), -40, 80, $work))    (Rect 100 100 1000 680)
Check 'grow offset work'     ($L::Grow((Rect 3000 500 1000 600), 400, 100, (Rect 1920 40 1920 1040))) (Rect 2440 380 1400 700)

Check 'near fill'            ($L::Fit((Size 1072 603), (Rect 10 20 320 181)))       (Rect 10 20 320 181)
Check 'near fill 1% off'     ($L::Fit((Size 1600 900), (Rect 0 0 300 170)))         (Rect 0 0 300 170)
Check 'roblox min keeps bars' ($L::Fit((Size 800 599), (Rect 0 0 320 180)))         (Rect 40 0 240 180)

Check 'park centred'         ($L::Park((Rect 100 100 1360 840), 16, 39))            (Rect 236 199 1088 642)
Check 'park smallest shell'  ($L::Park((Rect 0 0 1120 680), 16, 39))                (Rect 16 19 1088 642)
Check 'park fallback'        ($L::Park((Rect 0 0 1120 680), 40, 90))                (Rect 152 21 816 638)

Check 'off screen'           ($L::OffScreen((Size 1088 642), (Rect -1920 0 3840 1080))) (Rect 1952 0 1088 642)

$screens = [System.Drawing.Rectangle[]]@((Rect 0 0 1920 1080), (Rect 1920 0 1920 1080))
Check 'rescue not needed'    ($L::Rescue((Rect 3830 0 800 600), $screens, $work))   (Rect 3830 0 800 600)
Check 'rescue off screen'    ($L::Rescue((Rect 3872 0 1088 642), $screens, $work))  (Rect 552 201 816 638)
Check 'rescue minimized'     ($L::Rescue((Rect -32000 -32000 160 28), $screens, $work)) (Rect 552 201 816 638)

'LiveLogic: all checks passed'
