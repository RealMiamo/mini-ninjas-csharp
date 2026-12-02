@echo off
REM Builds the in-game overlay and its injector: both are 32-bit NATIVE binaries compiled from C#.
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
copy /y "src\overlay\bin\Release\net10.0\win-x86\native\MiniNinjasOverlay.dll" "tools\" >nul || goto :locked
copy /y "src\injector\bin\Release\net10.0\win-x86\native\mninject.exe"         "tools\" >nul || goto :locked
echo overlay + injector staged in tools\
popd & exit /b 0
:locked
echo NOT STAGED: tools\ is in use -- close every game copy, then run this again
popd & exit /b 2
:fail
echo BUILD FAILED & popd & exit /b 1
