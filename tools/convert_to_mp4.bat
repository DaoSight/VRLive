@echo off
chcp 936 >nul
setlocal enabledelayedexpansion

rem ============================================================
rem  VRLive 录制文件 -> mp4（视频只封装不重编码，音频转 AAC）
rem
rem  用法：
rem    双击              转换 Saves\VrLive 下所有 .h265 / .h264
rem    拖一个文件进来    只转这一个
rem                      拖 .h265 或 .h264 都行，同名 .wav 自动混进去
rem                      拖 .wav 也行，会自动找同名的视频
rem
rem  帧率不用手填：原生层停止录制时会在旁边写一个同名 .info，
rem  里面是真实帧数 / 真实耗时 / 真实平均帧率，这里直接读它。
rem  没有 .info 才退回下面的 FPS。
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
rem 拖进来的可能是 .wav，换成同名视频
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
set "OUT=!BASE!.mp4"
set "WAV=!BASE!.wav"
set "INFO=!BASE!.info"

rem 帧率：优先用 .info 里的 nominal —— 录制时锁定的帧率。
rem   .info 里有两个数，别拿错：
rem     fps     = 帧数 / 墙钟（真实渲染速度）
rem     nominal = 录制时 Time.captureFramerate 锁定的值
rem   开了帧率锁定之后，动画是按 nominal 一帧一帧推的，视频时间轴也是
rem   「帧号 / nominal」。用 fps 会把 53 秒的动画摊成 187 秒 —— 3.5 倍慢放。
set "RFPS=%FPS%"
set "RFPS2="
set "SRCNOTE=默认 %FPS%（没有 .info）"
if exist "!INFO!" (
  for /f "usebackq tokens=1,2 delims==" %%a in ("!INFO!") do (
    if /i "%%a"=="fps" set "RFPS=%%b"
    if /i "%%a"=="nominal" set "RFPS2=%%b"
    if /i "%%a"=="seconds" set "RFSNOTE2=%%b"
  )
  if defined RFPS2 (
    set "RFPS=!RFPS2!"
    set "SRCNOTE=锁定帧率（.info nominal，墙钟 !RFSNOTE2! s）"
  ) else (
    set "SRCNOTE=真实平均帧率（.info，旧文件没有 nominal）"
  )
)

set "FMT=h264"
set "TAG="
if /i "!EXT!"==".h265" (set "FMT=hevc" & set "TAG=-tag:v hvc1")

echo.
echo [转换] !IN!
echo        帧率 !RFPS!  = !SRCNOTE!
if exist "!WAV!" (echo        音轨 !WAV!) else (echo        无音轨)
echo        格式 !FMT!
echo        （ffmpeg 提 "Timestamps are unset" 是无容器裸流的正常提示，不影响结果）

if exist "!OUT!" del "!OUT!"
if exist "!WAV!" (
  "%FF%" -hide_banner -loglevel warning -r !RFPS! -f !FMT! -i "!IN!" -i "!WAV!" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 192k !TAG! "!OUT!"
) else (
  "%FF%" -hide_banner -loglevel warning -r !RFPS! -f !FMT! -i "!IN!" -c copy !TAG! "!OUT!"
)
if errorlevel 1 (
  echo [失败] 上面是 ffmpeg 报的原因
) else (
  echo [完成] !OUT!
)
exit /b 0
