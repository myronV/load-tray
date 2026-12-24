# Builds LoadTray.exe with the C# compiler that ships with Windows. Nothing to install.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
Push-Location $PSScriptRoot
try {
    & $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:LoadTray.exe `
        /win32manifest:app.manifest /resource:collector.py,collector.py `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll Sources.cs App.cs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally { Pop-Location }
