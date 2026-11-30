@echo off
setlocal
chcp 936 >nul 2>nul
title VRLive - 安装原生层 DLL
color 0B

rem ============================================================
rem  这个脚本由 VRLive 插件导出到 Custom\PluginData\VRLive\
rem  和两份 dll 放在同一目录。它只做一件事：
rem  把 dll 复制到 BepInEx 里正确的位置。
rem
rem  注意：**不检查 BepInEx 装没装就先复制**。目录不存在就新建。
rem  这样用户先跑脚本、后装 BepInEx，装完直接启动 VaM 就能用，
rem  不需要回头再跑一次。（BepInEx 的 zip 不含 plugins 目录，
rem  解压覆盖不会删掉我们先放进去的文件。）
rem ============================================================

rem VaM 根目录 = 本脚本所在目录往上三级（Custom\PluginData\VRLive）
pushd "%~dp0..\..\.." 2>nul
set "ROOT=%CD%"
popd
set "SRC=%~dp0"
set "BEP=%ROOT%\BepInEx"
set "RC=0"

echo.
echo   VaM     : %ROOT%
echo   BepInEx : %BEP%
echo.

if not exist "%BEP%\plugins" mkdir "%BEP%\plugins" >nul 2>nul
if not exist "%BEP%\VRLive" mkdir "%BEP%\VRLive" >nul 2>nul

if not exist "%SRC%VRLiveBootstrap.dll" goto SKIP1
echo   [1/2] VRLiveBootstrap.dll  ^-^>  BepInEx\plugins
copy /y "%SRC%VRLiveBootstrap.dll" "%BEP%\plugins\VRLiveBootstrap.dll" >nul
if errorlevel 1 (echo         失败 & set RC=1) else (echo         完成)
:SKIP1

if not exist "%SRC%VRLiveNative.dll" goto SKIP2
echo   [2/2] VRLiveNative.dll     ^-^>  BepInEx\VRLive
copy /y "%SRC%VRLiveNative.dll" "%BEP%\VRLive\VRLiveNative.dll" >nul
if errorlevel 1 (echo         失败 & set RC=1) else (echo         完成)
:SKIP2

if not "%RC%"=="0" goto FAIL

if not exist "%BEP%\core\BepInEx.Preloader.dll" goto NOBEP

echo.
echo   完成。请完全退出 VaM 再重新启动，原生层才会被加载。
echo.
pause
exit /b 0

:NOBEP
echo.
echo   文件已经放到位了，但 BepInEx 还没装。
echo.
echo   把 BepInEx 5.4.23（x64 / Mono）解压到 %ROOT%
echo   之后直接启动 VaM 即可，不用再运行本脚本。
echo.
pause
exit /b 0

:FAIL
echo.
echo   有文件没能复制。最常见的原因是 VaM 还开着，DLL 被占用。
echo   请完全退出 VaM，再运行一次本脚本。
echo.
pause
exit /b 1
