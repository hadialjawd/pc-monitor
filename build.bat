@echo off
rem Builds PCMonitor.exe with the C# compiler that ships with Windows (.NET Framework 4).
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll /win32icon:icon.ico /resource:icon.ico,PCMonitor.icon.ico /out:PCMonitor.exe PCMonitor.cs
if %errorlevel%==0 echo Built PCMonitor.exe
