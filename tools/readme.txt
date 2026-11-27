直接把.bat文件copy到<VAM>/saves/VrLive/ 目录下运行。bat文件里有使用说明，摘录如下：

rem  VRLive 录制文件 -> mp4（视频只封装不重编码，音频转 AAC）
rem
rem  用法：
rem    双击                       转换 Saves\VrLive 下所有 .h265 / .h264
rem    拖一个文件进来    只转这一个
rem                      拖 .h265 或 .h264 都行，同名 .wav 自动混进去
rem                      拖 .wav 也行，会自动找同名的视频
rem
rem  帧率不用手填：原生层停止录制时会在旁边写一个同名 .info，
rem  里面是真实帧数 / 真实耗时 / 真实平均帧率，这里直接读它。
rem  没有 .info 才退回下面的 FPS。
rem 