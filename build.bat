@echo off
setlocal
cd /d "%~dp0"
title ServerHub - build

findstr /r /c:"IsProduction *= *true" ApiConfig.cs >nul
if errorlevel 1 (
    echo *** LOCAL BUILD: IsProduction = false in ApiConfig.cs ***
    echo This installer only talks to http://jtkms. Do NOT install it on the servers.
    choice /m "Build a LOCAL test installer"
    if errorlevel 2 exit /b 1
) else echo PRODUCTION BUILD

echo [1/2] Building ServerHub.exe...
if exist publish rmdir /s /q publish
dotnet publish ServerHub.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
if errorlevel 1 goto :failed

echo [2/2] Building the installer...
set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=%LocalAppData%\Programs\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" (
    echo Inno Setup 6 was not found.
    goto :failed
)
"%ISCC%" /Q installer.iss
if errorlevel 1 goto :failed

echo.
echo DONE. Upload this file in JTKMS, Server Hub, New Version:
dir /b /o-d installer\*.exe
exit /b 0

:failed
echo.
echo BUILD FAILED. Read the message above.
exit /b 1
