# SimplePlanes 2（简单飞机2）简体中文汉化

本项目目标是为 [SimplePlanes 2](https://store.steampowered.com/app/2840470/)（简单飞机2）提供完整的简体中文界面。

> **English:** Full Simplified Chinese localization for SimplePlanes 2 — runtime text replacement via BepInEx/Harmony, 10,910 curated dictionary rows (9,233 translated + 1,677 deliberately kept in English), dynamic 1024px multi-atlas CJK font with startup dictionary warmup (drop-in Chinese font fallback for other mods), native rebindable English/Chinese toggle hotkey (`F1`), bilingual Overload XML editor localization, a single-file installer with SHA256/RSA-2048 verification and one-click rollback, and in-game dictionary auto-updates.

游戏官方只提供英语界面，且无内置 i18n 框架。本插件通过 BepInEx/Harmony 在运行时替换显示文本，**不修改任何游戏原文件**。

- **插件版本**：1.9.5
- **兼容游戏版本**：SimplePlanes 2（0.7.10 / 0.7.11，当前适配 0.7.11.104）
- **词库条目**：10,910（9,233 条译文 + 1,677 条保留英文）
- **作者**：白杨木（[baiyangmuzz](https://github.com/baiyangmuzz)）
- **交流群**：QQ 1128992783
- **项目主页**：https://sp2chinese-10j3b3qz.maozi.io/
- **下载地址**：[GitHub Releases](https://github.com/baiyangmuzz/SP2Chinese/releases/latest) · [Gitee 国内镜像](https://gitee.com/baiyangmuzz/sp2-chinese/releases)
- **社区帖子**：[simpleplanes.com 论坛](https://www.simpleplanes.com/Forums/View/2313197)

## 功能亮点

- **游戏内中英文切换（`F1`）**：随时一键切换中文与原版英文（可在「控制设置 → 其他」改键）。
- **适配 SimplePlanes 2 0.7.11**：补齐机翼开孔与切割轮廓、整体桥与钢板弹簧车桥、聊天过滤、封禁及服务器限制提示等新界面文本，并校对绞盘滑杆术语和隐藏载具解锁提示。
- **Overload XML 编辑器中英对照**：属性名、元素树与枚举下拉菜单统一显示为「英文（中文）」。
- **第三方 Mod 隔离与中文字体支持**：按程序集自动跳过第三方 Mod 的界面文本替换，避免误译英文 Mod；同时保留全局中文字体回落与动态字形补充，其他 Mod 无需额外配置字体即可直接显示中文，避免缺字方框（□）。
- **可校验的自动更新**：词库更新经 RSA-2048 验签与 SHA256 校验后原子热重载（旧版留存 `.bak-auto`），插件大版本更新在游戏「新闻」面板提示；可在 `BepInEx\config\sp2.zh.cfg` 关闭自动检查。

### 词库修订（v1.9.5 热更新）

本次只发布词库、清单与签名，插件和安装包仍为 v1.9.5；已有 v1.9.5 可在游戏内自动更新词库，无需重装。

- **绞盘滑杆**：`Max Range` 译为「最大长度」，`Start Range` 译为「起始长度」。
- **隐藏载具解锁提示**：单行与带进度的两行提示改用命名占位符，正确保留动态载具名，例如 `You unlocked the Babushka!\n4/48 Hidden Crafts` → `已解锁 Babushka！\n隐藏载具 4/48`；普通英文句子不会被套用。
- **机翼开孔**：`Toggle Cutting Outlines` 统一为「切换切割轮廓」，说明为「显示或隐藏切割部件周围的轮廓。」；`Plume Tuning` 保留原译「尾焰调校」。
- **动态提示与术语校对（build `202612200821`）**：将 16 条含非数字参数的 `{0}` / `{1}` 及裸前缀提示改为命名占位符，按 `Game.dll` 枚举值补齐 27 条精确中文句子（相机模式、对称模式、尾桨模式、部件操作模式、隐藏方式、武器切换与快进/慢动作开关），统一「转/分」「钢板弹簧」「切割」等用词并移除孤立死词条 `{1}/{2} Hidden Crafts`。
- **词库规模**：10,910 条（9,233 条译文 + 1,677 条保留英文）。

## 下载与安装

1. 前往 [GitHub Releases](https://github.com/baiyangmuzz/SP2Chinese/releases/latest) 或 [Gitee 国内镜像](https://gitee.com/baiyangmuzz/sp2-chinese/releases) 下载 **`SP2Chinese-Setup-v<版本>.exe`**（不要下载 Source code）。
2. 退出游戏，双击运行安装器（管理员授权选「是」）。
3. 确认自动识别到的游戏目录后点**「开始安装」**，看到「安装完成」即可启动游戏。

单文件安装器基于 .NET Framework 4.8（Windows 10/11 自带），不修改已有 BepInEx 与其它模组。

### 安装器按钮说明

| 按钮 | 作用 |
|---|---|
| 开始安装 / 重新安装 | 自动定位 Steam 游戏目录，写入并逐文件校验 SHA256（失败自动回滚） |
| 检查更新 | 优先通过 Gitee 检查插件、词库与安装器更新，支持一键覆盖升级 |
| 回滚版本 | 从历史备份中任选一版恢复（保留最近 3 份安装、3 份卸载与 2 份回滚前备份） |
| 卸载汉化 | 将插件目录移至 `BepInEx\_mod_backups`，不删除文件，不影响其它模组 |

<details>
<summary>备选：命令行 / 压缩包批量部署（SP2Chinese-v&lt;版本&gt;-&lt;日期&gt;.zip）</summary>

解压压缩包后可直接运行 `SP2汉化.bat`，支持以下参数：

```bat
SP2汉化.bat -Silent -Yes        :: 无人值守安装（无弹窗，供脚本 / CI 使用）
SP2汉化.bat -Yes                :: 单次安装，不弹菜单
SP2汉化.bat -Uninstall          :: 无人值守卸载
SP2汉化.bat -NoGui              :: 回退到旧版数字菜单
SP2汉化.bat -TestUpdate         :: 仅诊断更新源连通性
```

</details>

## 翻译范围

以下内容刻意保留英文原文，完整清单见 [`dict/do-not-translate.txt`](dict/do-not-translate.txt)：

- 官方载具名（如 Adder、Dragon、Kicking Fish）
- 挑战与赛道名（如 The Big L、On Rails、Driftwood Air Race）
- 品牌名（如 Jundroo、SP Logo）、涂装调色盘主题名及载具说明中的作者名

## 常见问题

- **Windows 提示「已保护你的电脑」**：安装包尚未购买商业代码签名证书，点击「更多信息」→「仍要运行」即可。全部源码与打包脚本均在本仓库公开。
- **安装后进游戏仍是英文**：建议从 Steam 正常启动游戏，检查是否误按了 `F1`；若仍无效，请携带 `BepInEx\LogOutput.log` 与 `BepInEx\plugins\SP2Chinese\loaded-build.txt` 到 QQ 群或 Issue 反馈。
- **是否影响联机**：仅在本地替换 UI 显示文本，不改动游戏物理、联机协议或存档逻辑。

## 安全性与验证说明

- **CI 校验范围**：因版权原因，仓库与 GitHub Actions runner 不包含游戏本体 DLL，因此云端 CI 负责校验词库格式、离线翻译引擎回归测试、清单签名与安装器安全/事务逻辑；插件本体 `SP2Chinese.dll` 在本地引用实机游戏程序集构建。
- **源码公开与校验**：插件、安装器与打包脚本全部公开，每次发版均提供 `SP2Chinese-Setup-v<版本>.exe` 的字节大小与 SHA256 校验值，可自行编译比对。
- **自动更新边界**：游戏内自动更新仅拉取纯文本词库数据，经 RSA-2048 验签与 SHA256 校验后才替换重载，不会在游戏内下载或执行远程代码。
- **开发说明**：本项目由作者主导需求设计、实机测试与维护，开发过程中借助 AI 工具辅助编码与审查。

## 参与贡献与二次开发

想提交译文纠错、新增词条、Fork 制作其他语言分支，或查看构建流水线与底层实现原理，请先阅读：

**[开发者与贡献指南（CONTRIBUTING.md）](CONTRIBUTING.md)**

## 许可

- 插件代码：MIT
- 词库：CC BY-NC-SA 4.0
- 发行包随附的第三方运行时（BepInEx 5 / UnityDoorstop 为 LGPL-2.1，HarmonyX / MonoMod / Mono.Cecil 为 MIT）：见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 与 [LICENSE-LGPL-2.1.txt](LICENSE-LGPL-2.1.txt)

详见 [LICENSE](LICENSE)。SimplePlanes 2 及其原始文本、素材、载具版权归 Jundroo, LLC 所有。本项目不包含游戏原始资源，仅提供译文数据与运行时替换逻辑。
