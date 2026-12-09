@echo off
rem Builds RdcCredentialProvider.dll (x64). Needs Visual Studio 2022 (or Build Tools) with the C++ workload and the Windows SDK.
rem Output: agent\credprov\out\RdcCredentialProvider.dll. Never register it on a machine you depend on: see docs\runbooks\vm-vendor-lock-test.md.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VSDIR="
for /f "usebackq tokens=*" %%i in (`call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
if not defined VSDIR (echo Visual Studio C++ build tools not found & exit /b 1)
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist out mkdir out
cl /nologo /std:c++17 /W4 /WX /EHsc /O2 /GS /guard:cf /DUNICODE /D_UNICODE /LD RdcCredentialProvider.cpp ^
   /Fo:out\ /Fe:out\RdcCredentialProvider.dll /link /DEF:RdcCredentialProvider.def /DYNAMICBASE /NXCOMPAT /GUARD:CF || exit /b 1
echo Built out\RdcCredentialProvider.dll
