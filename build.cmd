@echo off
setlocal
cd /d "%~dp0"
set "XBDMEV_FRAMEWORK=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%XBDMEV_FRAMEWORK%\csc.exe" set "XBDMEV_FRAMEWORK=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319"
if not exist ".build\" mkdir ".build" || exit /b 1
set "TEMP=%CD%\.build"
set "TMP=%TEMP%"
"%XBDMEV_FRAMEWORK%\csc.exe" /nologo /resource:catalog.json,catalog.json /resource:edit_catalog.json,edit_catalog.json /target:winexe /platform:anycpu /optimize+ /utf8output /codepage:65001 /out:XbdmEV.exe /resource:Window.xaml,Window.xaml /reference:System.Xaml.dll /reference:System.Web.Extensions.dll /reference:"%XBDMEV_FRAMEWORK%\WPF\WindowsBase.dll" /reference:"%XBDMEV_FRAMEWORK%\WPF\PresentationCore.dll" /reference:"%XBDMEV_FRAMEWORK%\WPF\PresentationFramework.dll" /reference:System.Windows.Forms.dll Desktop.cs Desktop.Transfers.cs Desktop.Browser.cs Desktop.Monitor.cs DownloadClient.cs NativeInspections.cs NativeFiles.cs NativeEdits.cs NativeDebug.cs Desktop.Debug.cs
if errorlevel 1 exit /b 1
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; [IO.File]::WriteAllText('XbdmEV.exe.sha256',(Get-FileHash -LiteralPath 'XbdmEV.exe' -Algorithm SHA256).Hash.ToLowerInvariant()+'  XbdmEV.exe'+[Environment]::NewLine,[Text.Encoding]::ASCII)"
exit /b %errorlevel%
