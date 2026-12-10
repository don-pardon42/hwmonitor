@echo off
rem Сборка HWMonitor.exe и HWReceiver.exe встроенным в Windows компилятором .NET Framework (ничего ставить не нужно).
setlocal
chcp 65001 >nul
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo Не найден csc.exe из .NET Framework 4.x
    exit /b 1
)
if not exist dist mkdir dist
set "REFS=/r:System.Windows.Forms.dll /r:System.Drawing.dll"

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /win32icon:src\Monitor\app.ico ^
  %REFS% /r:System.IO.Compression.dll /resource:src\Monitor\monitor.ps1,monitor.ps1 ^
  /out:dist\HWMonitor.exe src\Version.cs src\Shared\*.cs src\Monitor\*.cs
if errorlevel 1 exit /b 1

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /win32icon:src\Receiver\receiver.ico ^
  %REFS% /out:dist\HWReceiver.exe src\Version.cs src\Shared\*.cs src\Receiver\*.cs
if errorlevel 1 exit /b 1

echo Готово: dist\HWMonitor.exe, dist\HWReceiver.exe
