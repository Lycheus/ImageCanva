@echo off
rem Builds ImageCanvas.exe with the C# compiler that is part of Windows. Nothing needs to be installed.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /unsafe /warn:3 ^
  /out:ImageCanvas.exe /win32manifest:src\app.manifest /win32icon:src\app.ico /r:System.dll,System.Core.dll,System.Drawing.dll src\*.cs
if errorlevel 1 (echo Build failed. & exit /b 1)
echo Built ImageCanvas.exe
