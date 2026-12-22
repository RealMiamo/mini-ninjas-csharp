@echo off
REM Builds the in-game overlay and its starter: both are 32-bit NATIVE binaries compiled from C#
REM (new in-game code is C++: src\overlay\native, built by its own build.cmd and linked into the same dll),
REM plus tools\mn_dinput8.dll (src\proxy, plain C) -- the dll the GAME loads, which brings the
REM overlay in. mninject only starts the game now; see src\injector\Program.cs for why (Defender).
REM
REM ⚠ NativeAOT needs the MSVC x86 linker, which it finds with vswhere — and vswhere is not on the
REM default PATH, so without this line the build reaches the link step and dies with
REM "'vswhere.exe' is not recognized".
REM
REM ⚠ A RUNNING GAME LOCKS tools\MiniNinjasOverlay.dll (it is loaded from there), and `copy` then
REM fails -- which this script used to ignore and still print "staged", so a whole test ran on the
REM previous build (2026-11-20). Every copy is checked now.
set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"
pushd "%~dp0"
dotnet publish src\overlay\Overlay.csproj   -c Release || goto :fail
dotnet publish src\injector\Injector.csproj -c Release || goto :fail
call :proxy || goto :fail
copy /y "src\overlay\bin\Release\net10.0\win-x86\native\MiniNinjasOverlay.dll" "tools\" >nul || goto :locked
copy /y "src\injector\bin\Release\net10.0\win-x86\native\mninject.exe"         "tools\" >nul || goto :locked
copy /y "src\proxy\bin\mn_dinput8.dll"                                         "tools\" >nul || goto :locked
echo overlay + starter + dinput8 proxy staged in tools\
popd & exit /b 0
:locked
echo NOT STAGED: tools\ is in use -- close every game copy, then run this again
popd & exit /b 2
:fail
echo BUILD FAILED & popd & exit /b 1

REM -- the dinput8 proxy: MSVC x86, no C runtime (kernel32 only), so it needs nothing installed --
:proxy
REM Kept as it is while its source is the same: every compile gives other bytes (a time stamp), and to Windows
REM other bytes are a new, unknown file each release (Smart App Control, 2026-12-15). Delete it to force a build.
powershell -NoProfile -Command "$d = Get-Item 'src\proxy\bin\mn_dinput8.dll' -ErrorAction SilentlyContinue; if ($d -and -not (Get-ChildItem 'src\proxy' -File | Where-Object { $_.LastWriteTime -gt $d.LastWriteTime })) { exit 0 } else { exit 1 }"
if not errorlevel 1 (echo dinput8 proxy: source unchanged, kept & exit /b 0)
setlocal
set "VSDIR="
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%i"
if not defined VSDIR (echo no Visual Studio C++ tools found & endlocal & exit /b 1)
call "%VSDIR%\VC\Auxiliary\Build\vcvars32.bat" >nul || (endlocal & exit /b 1)
if not exist "src\proxy\bin" mkdir "src\proxy\bin"
rc /nologo /fo "src\proxy\bin\dinput8_proxy.res" "src\proxy\dinput8_proxy.rc" || (endlocal & exit /b 1)
cl /nologo /O1 /GS- /W3 /LD /Fo"src\proxy\bin\\" /Fe"src\proxy\bin\mn_dinput8.dll" "src\proxy\dinput8_proxy.c" "src\proxy\bin\dinput8_proxy.res" /link /NODEFAULTLIB /ENTRY:DllMain /DEF:"src\proxy\dinput8.def" kernel32.lib >"src\proxy\bin\build.log" 2>&1
if errorlevel 1 (type "src\proxy\bin\build.log" & endlocal & exit /b 1)
endlocal & exit /b 0
