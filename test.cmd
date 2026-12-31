@echo off
setlocal
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /unsafe /warn:3 ^
  /out:ImageCanvasTests.exe /main:ImageCanvas.Tests /r:System.dll,System.Core.dll,System.Drawing.dll src\*.cs tests\*.cs
if errorlevel 1 exit /b 1
"%~dp0ImageCanvasTests.exe" %*
exit /b %errorlevel%
