@echo off
rem Builds cupid-evo.exe with the C# compiler that ships with Windows, then runs its self-test.
cd /d "%~dp0"
set NET=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%NET%\csc.exe" /nologo /warnaserror /optimize /target:winexe /out:cupid-evo.exe /lib:"%NET%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:"%NET%\System.Xaml.dll" /resource:glass.hlsl /resource:picker.xaml /resource:categories.txt /resource:settings.xaml cupid-evo.cs
if errorlevel 1 goto failed
start "" /wait "%~dp0cupid-evo.exe" --test
if errorlevel 1 goto failed
echo Built cupid-evo.exe, self-test passed.
exit /b 0
:failed
echo Build or self-test FAILED.
if not "%1"=="nopause" pause
exit /b 1
