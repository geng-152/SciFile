@echo off
setlocal
set "OUT=%~f1"
set "COMPILE_FLAGS=/Od /Zi /MD"
set "LINK_FLAGS=/DEBUG"
if /i "%~2"=="Release" (
    set "COMPILE_FLAGS=/O2 /MT /DNDEBUG"
    set "LINK_FLAGS=/INCREMENTAL:NO /OPT:REF /OPT:ICF"
)
set "VSROOT="
if not exist "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" goto unavailable
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT goto unavailable
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
if not exist "%OUT%" mkdir "%OUT%"
pushd "%OUT%" || exit /b 1
cl /nologo /std:c++17 /EHsc /utf-8 /W4 %COMPILE_FLAGS% /LD /DUNICODE /D_UNICODE "%~dp0Workspace.cpp" /FeGraphSwap.dll /link %LINK_FLAGS% user32.lib d3d11.lib dxgi.lib d3dcompiler.lib d2d1.lib dwrite.lib
set "result=%errorlevel%"
popd
exit /b %result%
:unavailable
if /i "%~2"=="Release" (
    echo Release requires MSVC x64 to build GraphSwap.dll. 1>&2
    exit /b 1
)
echo MSVC x64 not installed. Graphs will use software rendering.
exit /b 0
