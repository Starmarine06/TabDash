# Builds dist\TabDash.exe with the C# compiler that ships with Windows. No SDK needed.
$ErrorActionPreference = 'Stop'
$root = Split-Path $MyInvocation.MyCommand.Path
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
New-Item -ItemType Directory -Force "$root\dist" | Out-Null

# default skins travel inside the exe
$resources = @("/resource:$root\layout.json,layout.json")
$resources += Get-ChildItem "$root\skins" -Directory | ForEach-Object { "/resource:$($_.FullName)\skin.json,skin.$($_.Name).json" }

# Windows' own metadata, for reading notifications
$net = Split-Path $csc
$winrt = "System.Runtime.dll", "System.Runtime.InteropServices.WindowsRuntime.dll" | ForEach-Object { "/r:$net\$_" }
$winrt += "ApplicationModel", "Foundation", "UI" | ForEach-Object { "/r:$env:WINDIR\System32\WinMetadata\Windows.$_.winmd" }

& $csc /nologo /nowarn:649 /codepage:65001 /target:winexe /optimize /platform:anycpu `
    "/out:$root\dist\TabDash.exe" "/win32icon:$root\assets\icon.ico" `
    /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Security.dll /r:System.Xml.dll `
    $winrt $resources `
    (Get-ChildItem "$root\src\*.cs" | ForEach-Object FullName)

if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
"Built $root\dist\TabDash.exe"
