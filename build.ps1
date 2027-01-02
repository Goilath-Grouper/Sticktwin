# Builds StickTwin.exe and latest.json on Windows with Visual Studio's compiler.
$ErrorActionPreference = 'Stop'
$csc = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -find 'MSBuild\**\Roslyn\csc.exe' | Select-Object -First 1
$ref = '4.7.2', '4.8', '4.8.1' | ForEach-Object { "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v$_" } | Where-Object { Test-Path "$_\mscorlib.dll" } | Select-Object -First 1
if (!$csc -or !$ref) { throw 'Needs Visual Studio with the .NET Framework 4.7.2 or 4.8 targeting pack.' }
$common = @('/nologo', '/noconfig', '/nostdlib', '/utf8output', '/codepage:65001', '/langversion:7.3', '/optimize+', '/deterministic')
$common += 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Xml', 'System.IO.Compression', 'System.IO.Compression.FileSystem', 'System.Runtime.Serialization' | ForEach-Object { "/r:$ref\$_.dll" }
New-Item -ItemType Directory -Force out | Out-Null
& $csc @common /target:winexe /out:out\StickTwin.exe /win32icon:src\app.ico /win32manifest:src\app.manifest (Get-Item src\*.cs)
if ($LASTEXITCODE) { throw 'StickTwin did not build.' }
& $csc @common /target:exe /main:Tests /out:out\Tests.exe (Get-Item src\*.cs) test\Tests.cs
if ($LASTEXITCODE) { throw 'The tests did not build.' }
$v = [Reflection.AssemblyName]::GetAssemblyName("$PWD\out\StickTwin.exe").Version.ToString(3)
$json = [ordered]@{ version = $v; size = (Get-Item out\StickTwin.exe).Length; sha256 = (Get-FileHash out\StickTwin.exe).Hash.ToLower(); notes = (Get-Content NOTES.txt -Raw).Trim() } | ConvertTo-Json
[IO.File]::WriteAllText("$PWD\out\latest.json", $json)
Copy-Item README.txt out\README.txt
Compress-Archive -Force out\StickTwin.exe, out\README.txt out\StickTwin-Portable.zip
$nsis = "${env:ProgramFiles(x86)}\NSIS\makensis.exe"
if (!(Test-Path $nsis)) { choco install nsis -y --no-progress | Out-Null }
& $nsis /V2 "/DVERSION=$v" installer.nsi
if ($LASTEXITCODE) { throw 'The installer did not build.' }
Write-Host "Built StickTwin $v"
