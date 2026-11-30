# -*- coding: utf-8 -*-
"""VaM cslist 脚本的静态禁令检查（比 cs_lexcheck 更靠近「编译期会怎么死」）。

两件事都是真机事故换来的：

1. **禁命名空间 / 禁类型**（HARD_RULES 59）
   ⚠ 禁令表**不在源码里**。DynamicCSharp.cs 里只有 System.IO / System.Reflection
   两条默认值，实际生效的是 VaM_Data/resources.assets 里序列化的
   DynamicCSharp_Settings（2026-11-30 从资产里扒出来的，见下面 BANNED_NS）。
   漏掉一条的代价就是：编译过了、加载时抛
     System.Security.SecurityException: Security Check Failed (NamespaceRestriction)
   已经踩过两次：System.IO（File.Exists）、MVR.FileManagement
   （RegisterPluginSecureWritePath）。

   判定是 **TypeRef 的 Namespace 精确相等**（`string.Compare(...) == 0`），不是前缀：
     System.IO.File            → Namespace = System.IO            → 死
     MVR.FileManagement.FileManager → Namespace = MVR.FileManagement → 死
     MVR.FileManagementSecure.FileManagerSecure → 不同于上一条 → 活
     System.IO.Pipes.*         → Namespace = System.IO.Pipes      → 活（但没用）

2. **不自建嵌套类型**（HARD_RULES 58）
   cslist 走 Mono 2.x TypeBuilder，容器引用嵌套类型时 mono_class_from_typeref 踩空，
   整只 VaM 段错误，连编译错误都不报。类型一律放命名空间层（深度 <= 1）。

3. **文件编码**：BOM + CRLF。无 BOM 时 mcs 按系统代码页解码，中文注释会被解错。

4. **日志只能走壳子**（HARD_RULES 60）
   - 裸 `Debug.Log(` → CS104：VRLive.cs 有 `using System.Diagnostics`，
     `Debug` 同时命中 System.Diagnostics.Debug 与 UnityEngine.Debug。
   - 直接 `UnityEngine.Debug.Log(` → 绕过 DEBUG_LOG，发行版仍会写日志。
   唯一允许的形式是 `if (DEBUG_LOG) UnityEngine.Debug.Log(...)`（Perf.cs 壳内部）。

用法：
    python tools/cs_banscan.py "F:/.../Custom/Scripts/VRLive/src"
"""
import os
import re
import sys

# namespaceRestrictions（TypeRef.Namespace 精确相等）
BANNED_NS = [
    'System.IO',
    'System.Reflection',
    'MVR.FileManagement',
    'DynamicCSharp',
    'System.Configuration',
    'System.Data',
    'System.Deployment',
    'System.Dynamic',
    'System.Management',
    'System.Resources',
    'System.Security',
    'System.Runtime',
    'System.Runtime.InteropServices',
    'System.Net.Mail',
]

# namespaceRestrictions 里的 typeExceptions：这几个类型名放行
NS_ALLOW = {
    'System.IO': {'System.IO.Stream', 'System.IO.IOException'},
    'System.Runtime': {'System.Runtime.InteropServices.GuidAttribute',
                       'System.Runtime.InteropServices.ComVisibleAttribute'},
}

# typeRestrictions（TypeRef.FullName 精确相等，比 namespace 更狠）
BANNED_TYPES = [
    'System.AppContext',
    'System.AppDomain',
    'System.AppDomainManager',
    'System.Environment',
    'System.Diagnostics.Process',
    'UnityEngine.PlayerPrefs',
    'UnityEngine.Networking.DownloadHandlerFile',
    'UnityEngine.Networking.UploadHandlerFile',
    'System.Xml.XmlReader',
    'System.Xml.XmlWriter',
    'System.Xml.XmlTextReader',
    'System.Xml.XmlTextWriter',
    'System.Xml.XPathDocument',
    'System.Net.WebRequest',
    'System.Net.WebClient',
    'Valve.VR.SteamVR_Input_ActionFile',
    'OBJExporter',
]

# memberRestrictions（未做自动检查，改到这些调用时人工看一眼）：
#   UnityEngine.Application::OpenURL
#   System.Xml.XmlDocument::Load / ::Save
#   System.Delegate::CreateDelegate

IO_TYPE_NAMES = ['File', 'FileInfo', 'FileStream', 'FileMode', 'FileAccess', 'FileShare',
                 'Path', 'Directory', 'DirectoryInfo', 'StreamReader', 'StreamWriter',
                 'BinaryReader', 'BinaryWriter', 'MemoryStream', 'BufferedStream',
                 'TextReader', 'TextWriter', 'FileSystemWatcher', 'DriveInfo']

TYPE_DECL = re.compile(r'\b(class|struct|enum|interface)\s+([A-Za-z_]\w*)')

# 日志出口检查：只允许 `if (DEBUG_LOG) UnityEngine.Debug.Log(...)` 这一种形态
LOG_BARE = re.compile(r'(?<![\w.])Debug\s*\.\s*(Log|LogError|LogWarning|LogException)\s*\(')
LOG_FULL = re.compile(r'UnityEngine\s*\.\s*Debug\s*\.\s*(Log|LogError|LogWarning|LogException)\s*\(')
LOG_GATED = re.compile(r'if\s*\(\s*DEBUG_LOG\s*\)\s*\{?\s*UnityEngine\s*\.\s*Debug\s*\.')


def strip_code(text):
    """把注释和字符串常量替换成空格，保留换行和长度 —— 逐字符状态机。

    返回 (clean, line_of_index)。这样括号计数、类型声明定位都不会被
    注释里的花括号或字符串里的 `System.IO` 骗到。
    """
    out = []
    i = 0
    n = len(text)
    line = 1
    lines = [1] * (n + 1)          # lines[idx] = 该字符所在行
    while i < n:
        c = text[i]
        lines[i] = line
        if c == '\n':
            line += 1
        # 行注释
        if c == '/' and i + 1 < n and text[i + 1] == '/':
            while i < n and text[i] != '\n':
                lines[i] = line
                out.append(' ')
                i += 1
            continue
        # 块注释
        if c == '/' and i + 1 < n and text[i + 1] == '*':
            while i < n:
                if text[i] == '\n':
                    line += 1
                    out.append('\n')
                    lines[i] = line - 1
                    i += 1
                    continue
                if text[i] == '*' and i + 1 < n and text[i + 1] == '/':
                    out.append('  ')
                    i += 2
                    break
                lines[i] = line
                out.append(' ')
                i += 1
            continue
        # 逐字字符串 @"..."
        if c == '@' and i + 1 < n and text[i + 1] == '"':
            out.append(' ')
            lines[i] = line
            i += 2
            while i < n:
                if text[i] == '\n':
                    line += 1
                    out.append('\n')
                    lines[i] = line - 1
                    i += 1
                    continue
                if text[i] == '"':
                    if i + 1 < n and text[i + 1] == '"':
                        out.append('  ')
                        i += 2
                        continue
                    out.append(' ')
                    i += 1
                    break
                lines[i] = line
                out.append(' ')
                i += 1
            continue
        # 普通字符串 / 字符常量
        if c == '"' or c == "'":
            quote = c
            out.append(' ')
            lines[i] = line
            i += 1
            while i < n:
                if text[i] == '\\':
                    out.append('  ')
                    i += 2
                    continue
                if text[i] == quote:
                    out.append(' ')
                    i += 1
                    break
                if text[i] == '\n':
                    line += 1
                    out.append('\n')
                    lines[i] = line - 1
                    i += 1
                    continue
                lines[i] = line
                out.append(' ')
                i += 1
            continue
        lines[i] = line
        out.append(c)
        i += 1
    return ''.join(out), lines


def check_file(path):
    problems = []
    raw = open(path, 'rb').read()

    if not raw.startswith(b'\xef\xbb\xbf'):
        problems.append((0, 'ENCODING', '没有 UTF-8 BOM'))
    if b'\r\n' not in raw:
        problems.append((0, 'ENCODING', '不是 CRLF'))
    else:
        lone = raw.replace(b'\r\n', b'').count(b'\n')
        if lone:
            problems.append((0, 'ENCODING', '有 %d 行是裸 LF' % lone))

    text = raw.decode('utf-8-sig', 'replace')
    clean, line_of = strip_code(text)
    lines = clean.split('\n')

    # ---- 1. 禁命名空间 ----
    # 匹配 `Name` 或 `Name.` 的位置；后接 `.Xxx` 时连着吃掉一段，
    # 用来和 typeExceptions 比对（System.IO.Stream 是放行的）。
    for name in BANNED_NS:
        pat = re.compile(r'(?<![\w.])' + re.escape(name) + r'(?:\.[A-Za-z_]\w*)?(?![\w])')
        allow = NS_ALLOW.get(name, ())
        for m in pat.finditer(clean):
            tok = m.group(0)
            if tok in allow:
                continue
            ln = line_of[m.start()]
            problems.append((ln, 'BANNED-NS',
                             '%s → %s' % (name, lines[ln - 1].strip()[:80])))

    # ---- 2. 禁类型 ----
    for name in BANNED_TYPES:
        pat = re.compile(r'(?<![\w.])' + re.escape(name) + r'(?![\w])')
        for m in pat.finditer(clean):
            ln = line_of[m.start()]
            problems.append((ln, 'BANNED-TYPE',
                             '%s → %s' % (name, lines[ln - 1].strip()[:80])))

    # ---- 3. using System.IO 下的裸类型（补充，命中的其实已在第 1 步报过） ----
    has_using_io = re.search(r'\busing\s+System\.IO\s*;', clean) is not None
    if has_using_io:
        for name in IO_TYPE_NAMES:
            for m in re.finditer(r'(?<![\w.])' + name + r'\s*\.', clean):
                ln = line_of[m.start()]
                problems.append((ln, 'IO-TYPE',
                                 'using System.IO 下裸用 %s.：%s' % (name, lines[ln - 1].strip()[:70])))

    # ---- 4. 嵌套类型：花括号深度 >= 2 的类型声明 ----
    depth = 0
    for no, line in enumerate(lines, 1):
        # 先看这一行在进入时的深度（声明所在层的深度）
        decl_depth = None
        for m in TYPE_DECL.finditer(line):
            if decl_depth is None:
                decl_depth = depth
        for ch in line:
            if ch == '{':
                depth += 1
            elif ch == '}':
                depth -= 1
        if decl_depth is not None and decl_depth >= 2:
            problems.append((no, 'NESTED-TYPE',
                             '深度 %d 的类型声明（应放命名空间层）：%s'
                             % (decl_depth, line.strip()[:70])))

    # ---- 5. 日志出口：裸 Debug / 绕过 DEBUG_LOG 的全名调用 ----
    gated = [(m.start(), m.end()) for m in LOG_GATED.finditer(clean)]

    def in_gated(pos):
        return any(a <= pos < b for a, b in gated)

    for m in LOG_FULL.finditer(clean):
        if in_gated(m.start()):
            continue
        ln = line_of[m.start()]
        problems.append((ln, 'UNGATED-LOG',
                         '直接 UnityEngine.Debug.%s，绕过了 DEBUG_LOG（应改走 DebugLog）：%s'
                         % (m.group(1), lines[ln - 1].strip()[:60])))

    for m in LOG_BARE.finditer(clean):
        ln = line_of[m.start()]
        problems.append((ln, 'BARE-DEBUG',
                         '裸 Debug.%s，有 System.Diagnostics 时 CS104 歧义（应改走 DebugLog）：%s'
                         % (m.group(1), lines[ln - 1].strip()[:60])))

    return problems


def main():
    src = sys.argv[1] if len(sys.argv) > 1 else '.'
    files = sorted(f for f in os.listdir(src) if f.endswith('.cs'))
    total = 0
    for f in files:
        for no, kind, msg in check_file(os.path.join(src, f)):
            print('%-24s %4s  %-12s %s' % (f, no or '-', kind, msg))
            total += 1
    print('---')
    print('扫 %d 个文件，%d 个问题' % (len(files), total))
    return 1 if total else 0


if __name__ == '__main__':
    sys.exit(main())
