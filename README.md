# SimplePlanes 2（简单飞机2）简体中文汉化 · v1.0.0（原型纪念存档）

> **历史存档分支，请勿用于正常游玩。**
> 请切换回 [`main`](../../tree/main) 分支或前往 [Releases 最新版](../../releases/latest) 下载稳定版。

本分支保存的是 2026 年 10 月 2 日项目起步时的**第一版原型复刻（v1.0.0）**，用于记录早期架构与演进起点。

## 当时实现了什么

- **最小化插件结构**：仅包含 `Plugin.cs`、`Translator.cs`、`FontLoader.cs`、`Patches.cs` 四个源码文件。
- **初版词库**：共 `6,566` 条（其中 `4,858` 条中文译文），尚未收录部件分类、部件名称与悬停说明。
- **基础拦截入口**：仅挂钩 `TMP_Text.text` 与 `UI.Text.text` 的 setter，保留场景扫描、词库热重载与 `untranslated.txt` 未译记录。
- **早期字体方案**：按系统字体名称枚举创建动态 TMP fallback 字体（部分环境下会匹配失败并显示方框；后续版本已改为按绝对路径加载字体文件并统一粗体渲染）。

## 目录说明

- `Plugin.cs` / `Patches.cs` / `Translator.cs` / `FontLoader.cs`：首版插件源码
- `SP2Chinese.csproj`：插件工程文件（编译需指定游戏目录 `GameDir`）
- `dictionary_zh_cn.tsv`：初版 6,566 条词库
