@echo off
echo Building TimelapseTemplateEditor wrapper...

REM Accept configuration as parameter (Debug or Release), default to Release
if "%~1"=="" (
    set CONFIG=Release
) else (
    set CONFIG=%~1
)

REM Set output directory to main Timelapse build folder
set OUTPUT_DIR=..\Timelapse\bin\%CONFIG%\net10.0-windows\win-x64

REM Initialize the Visual Studio C++ environment, unless the caller already has one.
REM vswhere finds the newest installation that has the C++ tools, whatever its version or edition.
where cl.exe >NUL 2>&1
if %ERRORLEVEL% EQU 0 goto :HaveCompiler
set "VSINSTALL="
REM Run vswhere from its own folder: its path contains parentheses, which a for /f command cannot quote safely.
pushd "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer" 2>NUL || goto :NoVisualStudio
for /f "usebackq delims=" %%i in (`.\vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSINSTALL=%%i"
popd
:NoVisualStudio
if not defined VSINSTALL (
    echo Could not find a Visual Studio installation that includes the C++ build tools
    exit /b 1
)
call "%VSINSTALL%\Common7\Tools\VsDevCmd.bat"
:HaveCompiler

REM Compile resource file
echo Compiling resource file...
rc TimelapseTemplateEditor.rc
if %ERRORLEVEL% NEQ 0 (
    echo Failed to compile resource file
    exit /b 1
)

REM Compile the wrapper executable
echo Compiling TimelapseTemplateEditor.exe...
cl.exe /Fe:"%OUTPUT_DIR%\TimelapseTemplateEditor.exe" TimelapseTemplateEditor.cpp TimelapseTemplateEditor.res /link /SUBSYSTEM:WINDOWS
if %ERRORLEVEL% NEQ 0 (
    echo Failed to compile executable
    exit /b 1
)

REM Clean up temporary files
del *.obj *.res >NUL 2>&1

echo TimelapseTemplateEditor.exe built successfully!
echo Configuration: %CONFIG%
echo Output: %OUTPUT_DIR%\TimelapseTemplateEditor.exe
