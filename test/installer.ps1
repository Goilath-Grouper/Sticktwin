# Installs, updates and removes StickTwin on a real Windows machine, both ways.
$ErrorActionPreference = 'Stop'
$script:bad = 0
function Ok($b, $n) { if ($b) { Write-Host "PASS $n" } else { Write-Host "FAIL $n"; $script:bad++ } }
function Setup($a) { $p = Start-Process out\StickTwin-Setup.exe $a -PassThru; if (!$p.WaitForExit(60000)) { $p.Kill(); throw 'Setup got stuck.' }; $p.ExitCode }
function Title($p) { for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; $p.Refresh(); if ($p.MainWindowTitle) { return $p.MainWindowTitle } }; '' }
function Shut($p) { [void]$p.CloseMainWindow(); if (!$p.WaitForExit(15000)) { $p.Kill() } }
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\StickTwin'
$ver = (Get-Content out\latest.json -Raw | ConvertFrom-Json).version
$dir = "$env:ProgramFiles\StickTwin"
$menu = "$([Environment]::GetFolderPath('CommonPrograms'))\StickTwin.lnk"; $desk = "$([Environment]::GetFolderPath('CommonDesktopDirectory'))\StickTwin.lnk"

$port = "$env:TEMP\My Tools\StickTwin"
Ok ((Setup "/S /PORTABLE /D=$port") -eq 0) 'portable: setup finishes'
Ok ((Get-ChildItem $port | ForEach-Object Name | Sort-Object) -join ',' -eq 'README.txt,StickTwin.exe') 'portable: only the app and its readme'
Ok (!(Test-Path $key) -and !(Test-Path $menu) -and !(Test-Path $desk)) 'portable: nothing added to Windows'
$p = Start-Process "$port\StickTwin.exe" -PassThru; Ok ((Title $p) -like 'StickTwin*') 'portable: opens'
Ok ((Setup '/S') -eq 3 -and !(Test-Path $dir)) 'setup refuses while the app is open'
Shut $p
Ok (!(Test-Path $key)) 'portable: still nothing in Windows after running'

Ok ((Setup '/S') -eq 0) 'install: setup finishes'
Ok ((Test-Path "$dir\StickTwin.exe") -and (Test-Path $menu) -and (Test-Path $desk)) 'install: app and shortcuts are there'
Ok ((Get-ItemProperty $key).DisplayVersion -eq $ver -and (Get-ItemProperty $key).InstallLocation -eq $dir) 'install: listed in Windows'
Ok ((New-Object -ComObject WScript.Shell).CreateShortcut($desk).TargetPath -eq "$dir\StickTwin.exe") 'install: shortcut points at the app'
Set-ItemProperty $key DisplayVersion '0.0.1'
Ok ($null -eq (Get-ItemProperty $key).Stix) 'install: the helper is only added when asked for'
$p = Start-Process "$dir\StickTwin.exe" -PassThru; Ok ((Title $p) -like 'StickTwin*') 'install: opens'
Ok ((Get-ItemProperty $key).DisplayVersion -eq $ver) 'install: listed version follows updates'
Shut $p
Ok ((Setup '/S /STIX') -eq 0 -and (Get-ItemProperty $key).Stix -eq 1) 'install: running setup again works, and adds the helper'
Set-Content "$dir\my backup.img" 'mine'
Start-Process "$dir\Uninstall.exe" '/S' -Wait
for ($i = 0; $i -lt 40 -and (Test-Path $key); $i++) { Start-Sleep -Milliseconds 500 }
Ok (!(Test-Path $key) -and !(Test-Path $menu) -and !(Test-Path $desk) -and !(Test-Path "$dir\StickTwin.exe")) 'uninstall: app, shortcuts and listing are gone'
Ok ((Get-Content "$dir\my backup.img") -eq 'mine') "uninstall: your own files in that folder are kept"
Ok (Test-Path "$port\StickTwin.exe") 'uninstall: portable copy is untouched'
if ($script:bad) { throw "$script:bad installer checks failed." }
Write-Host 'ALL INSTALLER CHECKS PASS'
