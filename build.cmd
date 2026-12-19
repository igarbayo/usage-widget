@echo off
rem Compila T3UsageTray.exe con el compilador de C# que trae .NET Framework 4.x
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /out:T3UsageTray.exe /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Net.Http.dll T3UsageTray.cs
