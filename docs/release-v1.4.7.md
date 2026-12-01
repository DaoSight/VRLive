# v1.4.7 — 分成两个包：var 只带脚本，原生层单独发布

**发布原因：v1.4.6 被 VaM Hub 驳回。** 原文：

> Improper VAR. Insecure installation method. You are not allowed to circumvent VaM's
> sandbox or to include executable instructions inside the VAR. If you want to resubmit
> this application, please attach a proper VAR with no installation files, and a separate
> ZIP containing only the DLLs and installation.

v1.4.6 的 var 里带了 `dist/`（两个 dll + `install.bat`），而且插件在运行时会把这个
`install.bat` 写进 `Custom/PluginData/VRLive/` 让用户双击。审核把这两件事视为同一个
问题：插件包/插件本身往磁盘投放可执行文件，等于绕过沙箱。这条没有申辩空间，整条链
拆掉。

## 包结构

| 文件 | 内容 |
|---|---|
| `DaoSight.VRLive.11.var` | 只有 `Custom/Scripts/VRLive/**`，零可执行内容 |
| `VRLive-Native-v1.4.7.zip` | 只有两个 dll + `README.txt`，目录按 **BepInEx 布局**排好（`plugins\` / `VRLive\`），无安装脚本 |
| `v1.4.7.zip` | 一次到位：解压到 VaM 根就装好（含两个 dll，按 BepInEx 布局放好） |

var 体积 396,750 B → 258,622 B。`make_var.py` 现在有硬护栏：任何 `.dll / .exe /
.bat / .cmd / .ps1` 进包直接报错退出。

## 插件行为变化

**对磁盘零写入。** 删掉了 `WriteInstaller()`、内嵌的 99 行 `install.bat` 常量、
`Custom/PluginData/VRLive/` 这个落地点。插件现在只做两件事：读 VaM 根目录的日志、
连 127.0.0.1:8899。

面板第三行的提示跟着改，不再说「去跑 .bat」，也不再列两个长路径 —— 原生 zip 内部
已经按 BepInEx 布局排好，用户只需要把两个文件夹放进一个地方：

```
解压 VRLive-Native.zip，把 plugins\ 和 VRLive\ 复制到：
BepInEx\
```

诊断能力一点没减：BepInEx 崩溃识别、preloader 日志解析、native 日志时间戳比对、
8899 端口被占的判据，全部保留。

## 没有变的东西

- 二进制未重编：`VRLiveNative.dll` `96f9d644…`、`VRLiveBootstrap.dll` `05d48bcc…`
- 立体模式、角分辨率、半面、Timeline 联动、双语界面，一概没动
- 状态表还是 v1.4.6 定稿的那三行十二档

## 升级

已经装过 v1.4.6 的：

1. 把 `DaoSight.VRLive.11.var` 丢进 `AddonPackages`，删掉旧的
   `DaoSight.VRLive.10.var`（同包多版本会打架）
2. 原生层不用重装 —— 两个 dll 没变
3. `Custom/PluginData/VRLive/install.bat` 可以删掉，新版不会再生成也不会再用它

## 为什么不是「把 bat 改成 .cmd」或者「拆成几段让用户自己拼」

因为驳回意见针对的是**行为**，不是扩展名。插件向磁盘写任何用户会去执行的东西，都是
同一件事。v1.4.7 的取舍是干脆不做，代价是首次安装多一步手动复制。

进一步，原生 zip 里那个 `install.bat` 也去掉了。理由同上：交给用户一个双击就搬文件的
脚本，在审核眼里离「安装文件」只有一步。改成包内目录直接相对 BepInEx 根 ——
`plugins\` 和 `VRLive\` 解压出来整个拖进 `BepInEx\` 就位，VaM 根目录不新增任何东西，
也没有脚本可跑。少一个 `.bat`，也就少一次解释。
