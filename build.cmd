@echo off
setlocal
cd /d "%~dp0"
set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo The Windows .NET Framework C# compiler was not found.
  exit /b 1
)
"%CSC%" /nologo /target:winexe /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /out:DecoProBatteryTray.exe DecoBatteryTray.cs
exit /b %errorlevel%
