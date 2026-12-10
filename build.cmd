@echo off
rem Сборка HWMonitor.exe встроенным в Windows компилятором .NET Framework (ничего ставить не нужно).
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
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /win32icon:src\app.ico ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.dll ^
  /resource:src\monitor.ps1,monitor.ps1 /out:dist\HWMonitor.exe src\*.cs
if errorlevel 1 exit /b 1
echo Готово: dist\HWMonitor.exe
