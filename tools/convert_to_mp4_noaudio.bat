@echo off
chcp 936 >nul
setlocal enabledelayedexpansion

rem ============================================================
rem  只封装视频，不碰音轨。用来单独验证视频时间轴对不对。
rem
rem  帧率取 .info 里的 nominal（录制时锁定的帧率），没有才用 60。
rem  输出文件名加 _v 后缀，不会覆盖带你原来那个 .mp4。
rem
rem  用法：
rem    双击              转换本目录下所有 .h265 / .h264
rem    拖一个文件进来    只转这一个
rem ============================================================
set FPS=60
rem 脚本就放在录制目录里：默认转自己所在目录；被放回游戏根目录也能找到。
set "SRCDIR=%~dp0."
if not exist "%SRCDIR%\*.h265" if not exist "%SRCDIR%\*.h264" set "SRCDIR=%~dp0Saves\VrLive"

set FF=ffmpeg
where ffmpeg >nul 2>nul || set "FF=%LOCALAPPDATA%\Microsoft\WinGet\Links\ffmpeg.exe"
if not exist "%FF%" if /i not "%FF%"=="ffmpeg" (
  echo [错误] 找不到 ffmpeg
  pause & exit /b 1
)

if "%~1"=="" (
  if not exist "%SRCDIR%\*.h265" if not exist "%SRCDIR%\*.h264" (
    echo [提示] 目录里没有录制文件：%SRCDIR%
    pause & exit /b 1
  )
  for %%f in ("%SRCDIR%\*.h265") do call :conv "%%f"
  for %%f in ("%SRCDIR%\*.h264") do call :conv "%%f"
) else (
  call :conv "%~1"
)

echo.
pause
exit /b 0

:conv
set "IN=%~1"
if /i "%~x1"==".wav" (
  set "IN=%~dpn1.h265"
  if not exist "!IN!" set "IN=%~dpn1.h264"
)
if not exist "!IN!" (
  echo [跳过] 找不到视频文件：%~1
  exit /b 0
)

for %%i in ("!IN!") do set "BASE=%%~dpni"
for %%i in ("!IN!") do set "EXT=%%~xi"
set "OUT=!BASE!_v.mp4"
set "INFO=!BASE!.info"

rem nominal = 录制时锁定的帧率，视频时间轴就是「帧号 / nominal」。
rem 用 .info 里的 fps（帧数/墙钟）会把它摊成 3 倍多长，那是慢放。
set "RFPS=%FPS%"
set "NOTE=默认 %FPS%（没有 .info）"
set "NUM=0"
if exist "!INFO!" (
  for /f "usebackq tokens=1,2 delims==" %%a in ("!INFO!") do (
    if /i "%%a"=="nominal" set "RFPS=%%b"
    if /i "%%a"=="nominal" set "NUM=1"
    if /i "%%a"=="frames" set "FR=%%b"
    if /i "%%a"=="seconds" set "SEC=%%b"
  )
  if "!NUM!"=="1" set "NOTE=锁定帧率"
)
if not defined FR set "FR=?"
if not defined SEC set "SEC=?"

set "FMT=h264"
set "TAG="
if /i "!EXT!"==".h265" (set "FMT=hevc" & set "TAG=-tag:v hvc1")

echo.
echo [视频] !IN!
echo        帧率 !RFPS!（!NOTE!，无音轨）
echo        原始 !FR! 帧 / 墙钟 !SEC! s
echo.

if exist "!OUT!" del "!OUT!"
"%FF%" -hide_banner -loglevel warning -r !RFPS! -f !FMT! -i "!IN!" -map 0:v:0 -c:v copy !TAG! "!OUT!"
if errorlevel 1 (
  echo [失败] 上面是 ffmpeg 报的原因
) else (
  echo [完成] !OUT!
  echo        换算：!FR! 帧 / !RFPS! fps
)
exit /b 0
