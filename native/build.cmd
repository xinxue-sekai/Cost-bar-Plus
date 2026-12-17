@echo off
setlocal EnableExtensions DisableDelayedExpansion
if "%~1"=="" exit /b 2
set "out=%~f1"
if /i "%VSCMD_ARG_TGT_ARCH%"=="x64" goto :compile
set "locator=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%locator%" goto :needtools
for /f "usebackq tokens=*" %%v in (`"%locator%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "vsdir=%%v"
if not defined vsdir goto :needtools
call "%vsdir%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
:compile
pushd "%out%" || exit /b 1
cl /nologo /EHsc /std:c++17 /utf-8 /O2 /MT /LD "%~dp0FastRec.cpp" /link /OUT:FastRec.dll
set "status=%errorlevel%"
popd
exit /b %status%
:needtools
echo Install Visual Studio C++ x64 build tools or run in an x64 Native Tools prompt. 1>&2
exit /b 1
