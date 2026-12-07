@echo off
rem ============================================================
rem  build_plugins.bat - compiles every *Plugin.cs sitting next
rem  to this file into a Frosty Editor plugin, using the C#
rem  compiler built into Windows. No Visual Studio needed.
rem
rem  USAGE: put this .bat AND your *Plugin.cs files into your
rem  Frosty Editor folder (the one containing FrostyEditor.exe),
rem  then double-click it.
rem
rem  Each file builds into its own DLL, so XmlImportPlugin.cs ->
rem  Plugins\XmlImportPlugin.dll, XmlFolderExportPlugin.cs ->
rem  Plugins\XmlFolderExportPlugin.dll, and so on. Adding another
rem  plugin later needs no changes to this script.
rem ============================================================

cd /d "%~dp0"
setlocal enabledelayedexpansion

if not exist "FrostyCore.dll" (
    echo ERROR: FrostyCore.dll not found here.
    echo Put this .bat and your *Plugin.cs files into your Frosty Editor
    echo folder ^(the one with FrostyEditor.exe^) and run it again.
    pause
    exit /b 1
)

set FWDIR=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FWDIR%\csc.exe" set FWDIR=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
set CSC=%FWDIR%\csc.exe
if not exist "%CSC%" (
    echo ERROR: could not find the .NET Framework C# compiler.
    pause
    exit /b 1
)

if not exist "Plugins" mkdir "Plugins"

set FOUND=0
set FAILED=0

for %%F in (*Plugin.cs) do (
    set FOUND=1
    echo.
    echo --- building %%~nxF ---
    "%CSC%" /nologo /target:library /platform:anycpu ^
        /out:"Plugins\%%~nF.dll" ^
        /reference:"FrostyCore.dll" ^
        /reference:"FrostySdk.dll" ^
        /reference:"%FWDIR%\WPF\PresentationCore.dll" ^
        /reference:"%FWDIR%\WPF\PresentationFramework.dll" ^
        /reference:"%FWDIR%\WPF\WindowsBase.dll" ^
        /reference:"%FWDIR%\System.Xaml.dll" ^
        "%%F"
    if errorlevel 1 (
        set FAILED=1
        echo *** FAILED: %%~nxF
    ) else (
        echo     OK: Plugins\%%~nF.dll
    )
)

echo.
if "%FOUND%"=="0" (
    echo ERROR: no *Plugin.cs files found next to this .bat
    pause
    exit /b 1
)

if "%FAILED%"=="1" (
    echo ============================================================
    echo  ONE OR MORE PLUGINS FAILED - see the error text above
    echo  for the file and line that failed.
    echo ============================================================
    pause
    exit /b 1
)

echo ============================================================
echo  SUCCESS - all plugins built into the Plugins folder.
echo  Restart Frosty Editor.
echo ============================================================
pause
