@echo off
setlocal

REM ---------------------------------------------------------------
REM  Build VRLiveNative.dll in VRL_STANDALONE mode.
REM
REM  This is the only correct native build for VaM. build_proxy.bat
REM  (version.dll forwarding) was an earlier approach and is not used:
REM  nothing ever loaded that DLL.
REM
REM  Usage:
REM    build_bepinex.bat "D:\VaM"     build, then copy into that VaM
REM    build_bepinex.bat              build only (output stays in native\)
REM    set VAM=D:\VaM & build_bepinex.bat
REM
REM  Deploy target is <VaM>\BepInEx\VRLive\VRLiveNative.dll - NOT
REM  BepInEx\plugins\ (that directory only holds managed assemblies).
REM
REM  Toolchain is pinned below. Change MSVCVER / SDKVER / VSDIR if your
REM  Visual Studio Build Tools install differs.
REM
REM  ASCII only: cmd.exe reads .bat as GBK on a Chinese Windows.
REM ---------------------------------------------------------------

set VAM=%~1
if "%VAM%"=="" set VAM=%VAM_DIR%

set MSVCVER=14.44.35207
set SDKVER=10.0.26100.0
set VSDIR=C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools
set MSVCDIR=%VSDIR%\VC\Tools\MSVC\%MSVCVER%
set KITS=C:\Program Files (x86)\Windows Kits\10

if not exist "%MSVCDIR%\bin\Hostx64\x64\cl.exe" (
    echo [ERR] cl.exe not found - check MSVCVER / VSDIR
    exit /b 1
)
if not exist "%KITS%\Include\%SDKVER%\um\windows.h" (
    echo [ERR] Windows SDK %SDKVER% not found - check SDKVER
    exit /b 1
)

set PATH=%MSVCDIR%\bin\Hostx64\x64;%PATH%
set INCLUDE=%MSVCDIR%\include;%KITS%\Include\%SDKVER%\ucrt;%KITS%\Include\%SDKVER%\um;%KITS%\Include\%SDKVER%\shared
set LIB=%MSVCDIR%\lib\x64;%KITS%\Lib\%SDKVER%\ucrt\x64;%KITS%\Lib\%SDKVER%\um\x64

cd /d "%~dp0"

echo [1/3] compile (VRL_STANDALONE)...
REM  The rest of the import libs (winmm / iphlpapi / mfplat / mfuuid / ole32)
REM  come from #pragma comment(lib, ...) at the top of VRLiveNative.cpp.
cl /nologo /I. /O2 /EHsc /MT /LD /W3 /utf-8 /DVRL_STANDALONE VRLiveNative.cpp /Fe:VRLiveNative_standalone.dll /link d3d11.lib dxgi.lib ws2_32.lib
if errorlevel 1 (
    echo [ERR] compile failed
    exit /b 1
)

echo [2/3] check exports...
dumpbin /nologo /exports VRLiveNative_standalone.dll | findstr /i "vfw_"
if not errorlevel 1 (
    echo [ERR] version.dll forwarders leaked into the standalone build
    exit /b 1
)
echo   no vfw_* exports - OK

echo [3/3] output...
if "%VAM%"=="" (
    echo   VAM not given - skipping deploy. DLL is in %~dp0
    dir /b "%~dp0VRLiveNative_standalone.dll"
    endlocal
    exit /b 0
)

set DEST=%VAM%\BepInEx\VRLive
if not exist "%DEST%" mkdir "%DEST%"
copy /y VRLiveNative_standalone.dll "%DEST%\VRLiveNative.dll" >nul
if errorlevel 1 (
    echo [WARN] copy failed - is VaM running? close it and retry.
    exit /b 1
)
echo.
echo DONE
dir /b "%DEST%\VRLiveNative.dll"
endlocal
