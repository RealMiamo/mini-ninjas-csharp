@echo off
REM Builds the C++ part of the in-game console: native\bin\mn_native.lib (32-bit), which is linked into MiniNinjasOverlay.dll.
REM Started by Native.targets when a file here has changed; needs the same Visual Studio C++ tools the rest of the overlay
REM needs, and the Windows SDK's fxc for the shader. Nothing of this is needed on a player's PC.
setlocal
set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"
cd /d "%~dp0" || exit /b 1
set "VSDIR="
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
if not defined VSDIR (echo native: error: no Visual Studio C++ tools found & exit /b 1)
call "%VSDIR%\VC\Auxiliary\Build\vcvars32.bat" >nul || exit /b 1
if not exist bin mkdir bin
fxc /nologo /O3 /Qstrip_debug /T vs_2_0 /E vs /Vn puff_vs /Fh bin\puff_vs.h puff.hlsl >bin\fxc.log 2>&1 || (type bin\fxc.log & exit /b 1)
fxc /nologo /O3 /Qstrip_debug /T ps_2_0 /E ps /Vn puff_ps /Fh bin\puff_ps.h puff.hlsl >bin\fxc.log 2>&1 || (type bin\fxc.log & exit /b 1)
REM /MT: the C runtime is linked in, as the rest of the dll has it; /Zl: which one is the C# linker's choice
cl /nologo /c /std:c++17 /O2 /MT /Zl /W4 /WX /GR- /utf-8 /DNDEBUG /Ibin /Fobin\ base.cpp hit_sound.cpp chase.cpp dizzy.cpp aim_view.cpp pickup.cpp puff.cpp look.cpp float.cpp screenshot.cpp drink.cpp flask.cpp pages.cpp picture.cpp kinds.cpp shop.cpp || exit /b 1
lib /nologo /OUT:bin\mn_native.lib bin\base.obj bin\hit_sound.obj bin\chase.obj bin\dizzy.obj bin\aim_view.obj bin\pickup.obj bin\puff.obj bin\look.obj bin\float.obj bin\screenshot.obj bin\drink.obj bin\flask.obj bin\pages.obj bin\picture.obj bin\kinds.obj bin\shop.obj || exit /b 1
exit /b 0
