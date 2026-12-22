param([Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]+$')][string]$Tag,
      [ValidateRange(18,102)][int]$Duration=62,
      [ValidateSet('off','apply','compare')][string]$Mode='apply',[switch]$Survivor)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../../..").Path
$lab=(Resolve-Path "$root/Together/QA6/alpha652-guest-isolation/lab").Path
$source="$root/HybridHero/src/bin/Release/net10.0/win-x64/output/CellsTogether"
$target="$lab/Together/src/bin/Release/net10.0/win-x64/output/CellsTogether"
$id="a652-hh-$Tag"
if(Test-Path -LiteralPath "$lab/Together/QA6/$id"){throw "Run exists"}
if(Get-Process DeadCellsModding,deadcells,deadcells_gl -ErrorAction SilentlyContinue){throw "Game running"}
$backup=New-Item -ItemType Directory -Path "$root/HybridHero/lab/$Tag"
$files='CellsTogether.dll','CellsTogether.pdb','res.pak','modinfo.json'
foreach($name in $files){ Copy-Item -LiteralPath "$target/$name" -Destination $backup.FullName }
$env:QA651_BOSSES='Bridge'
$env:QA651_SETUP_ROUTE='1'
$env:QA651_PHASES='1'
$env:QA655_GUEST_FIRST='1'
$env:QA651_GROUND='1'
$env:QA651_GROUND_SURVIVOR=if($Survivor){'1'}else{'0'}
$env:QA651_BOSS_MS=($Duration*1000).ToString()
$env:CELLS_HYBRID_HERO=$Mode
try {
    foreach($name in $files){ Copy-Item -LiteralPath "$source/$name" -Destination $target -Force }
    (Get-FileHash -LiteralPath "$target/CellsTogether.dll").Hash | Set-Content "$($backup.FullName)/build.txt"
    & "$lab/Together/RunQA6.ps1" -Run $id -Scenario boss651 -Maps Bridge -Seconds ($Duration+110) -UserEntry -Strict -IsolatedCoreLogs
} finally {
    foreach($name in $files){ Copy-Item -LiteralPath "$($backup.FullName)/$name" -Destination $target -Force }
}
