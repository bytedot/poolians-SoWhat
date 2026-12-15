@echo off
rem 使用 Windows 自带的 .NET Framework 4 编译器生成 PoolOverlay.exe（32 位，与游戏一致）
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x86 /unsafe+ /optimize+ /codepage:65001 ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:PoolOverlay.exe PoolOverlay.cs AutoShot.cs
if errorlevel 1 (echo 编译失败 & pause & exit /b 1)
echo 编译完成: %~dp0PoolOverlay.exe
