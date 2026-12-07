@echo off
setlocal
cd /d "%~dp0"
title NetMonitor - compilation

rem Compilateur C# du .NET Framework 4 (deja present dans Windows 10/11)
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERREUR] Compilateur introuvable : .NET Framework 4 absent ?
    pause
    exit /b 1
)

rem Ferme une version deja lancee pour pouvoir remplacer l'exe
taskkill /im NetMonitor.exe /f >nul 2>&1
if not errorlevel 1 timeout /t 1 /nobreak >nul

echo Compilation de NetMonitor.exe ...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 ^
  /out:NetMonitor.exe /win32icon:NetMonitor.ico /resource:NetMonitor.ico,NetMonitor.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  NetMonitor.cs
if errorlevel 1 (
    echo.
    echo [ERREUR] La compilation a echoue. Copie le message ci-dessus a Claude.
    pause
    exit /b 1
)

echo OK : NetMonitor.exe cree dans "%~dp0"
start "" "%~dp0NetMonitor.exe"
endlocal
