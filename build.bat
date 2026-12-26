@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title Finny Launcher - Build

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
set "REF=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8.1"

if not exist "%CSC%" (
    echo ERROR: C# compiler was not found.
    pause
    exit /b 1
)
if not exist "%REF%\mscorlib.dll" (
    echo ERROR: .NET Framework 4.8.1 reference assemblies were not found.
    echo Expected: "%REF%"
    pause
    exit /b 1
)
if not exist "%~dp0Program.cs" (
    echo ERROR: Program.cs was not found beside build.bat.
    pause
    exit /b 1
)

set "ICON_FILE="
if exist "%~dp0icon.ico" set "ICON_FILE=%~dp0icon.ico"
if "%ICON_FILE%"=="" if exist "%~dp0dirt.ico" set "ICON_FILE=%~dp0dirt.ico"

set "ICON_ARG="
if not "%ICON_FILE%"=="" set "ICON_ARG=/win32icon:"%ICON_FILE%""

echo Building FinnyLauncher...
"%CSC%" /nologo /noconfig /nostdlib /target:winexe /optimize+ %ICON_ARG% /out:"%~dp0FinnyLauncher.exe" ^
 /r:"%REF%\mscorlib.dll" ^
 /r:"%REF%\System.dll" ^
 /r:"%REF%\System.Core.dll" ^
 /r:"%REF%\System.Drawing.dll" ^
 /r:"%REF%\System.Windows.Forms.dll" ^
 /r:"%REF%\System.Web.Extensions.dll" ^
 /r:"%REF%\System.Management.dll" ^
 /r:"%REF%\System.IO.Compression.dll" ^
 /r:"%REF%\System.IO.Compression.FileSystem.dll" ^
 /r:"%REF%\WindowsBase.dll" ^
 /r:"%REF%\PresentationCore.dll" ^
 /r:"%REF%\PresentationFramework.dll" ^
 /r:"%REF%\System.Xaml.dll" ^
 "%~dp0Program.cs" > "%~dp0build.log" 2>&1

if errorlevel 1 (
    echo BUILD FAILED:
    type "%~dp0build.log"
    echo Full output saved to build.log
    pause
    exit /b 1
)
if not exist "%~dp0FinnyLauncher.exe" (
    echo ERROR: FinnyLauncher.exe was not created.
    type "%~dp0build.log"
    pause
    exit /b 1
)
echo.
echo BUILD SUCCESSFUL!
echo Created: "%~dp0FinnyLauncher.exe"
pause