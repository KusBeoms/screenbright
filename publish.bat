@echo off
rem Tests, then packages ScreenBright as ONE exe (OpenCV natives inside; needs the .NET 8 desktop runtime): dist\ScreenBright.exe,
rem signs it and packs dist\ScreenBright_v<version>.zip. Attach that zip to a GitHub release tagged v<version>.
setlocal
cd /d "%~dp0"

dotnet test tests\ScreenBright.Tests -c Release || exit /b 1
if exist dist rmdir /s /q dist
dotnet publish src\ScreenBright -c Release -r win-x64 --self-contained false -o dist ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded || exit /b 1
pwsh -NoProfile -ExecutionPolicy Bypass -File tools\sign-release.ps1 || exit /b 1
