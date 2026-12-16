# 开发者与贡献指南

本文档面向 **词库译者、Fork 分支维护者、以及需要自行编译打包的开发者**。

> [!IMPORTANT]
> 安装器工程 `dist/setup/SP2Chinese.Setup.csproj` 依赖 `python dist/build_setup.py` 生成并内嵌 `dist/setup/resources/` 下的打包资源，请勿单独直接编译该 `.csproj`。完整步骤见下方「本地构建与打包流水线」。

---

## 目录结构

```text
src/                     插件源码（C# / BepInEx 5 / Harmony）
dict/                    词库分批文件与禁译清单（base_zh_cn.tsv 为基线批次）
tools/                   词库合并、静态校验、签名、产物一致性检查与镜像同步脚本
dist/setup/              单文件 WPF 安装器源码（.NET Framework 4.8，由 build_setup.py 调用编译）
dist/build_dist.py       生成 root 字典、payload、zip 与 manifest.json
dist/build_setup.py      打包内嵌资源、编译安装器、执行 --selftest、回写 manifest 并签名
test/                    离线测试器（trtest，验证往返、格式模板、上下文与性能）
.github/workflows/ci.yml CI 检查（词库一致性、编译、格式回归、线上 Release 产物校验）
manifest.json            文件哈希、词库构建号与安装器更新元数据
```

---

## 本地构建与打包流水线

### 环境要求

- .NET SDK（编译插件与安装器）
- Python 3（运行词库与打包脚本）
- 本地安装一份 *SimplePlanes 2*（插件工程通过 `SP2Chinese.csproj` 中的 `GameDir` 引用游戏目录里的 BepInEx / Unity / TMPro DLL；路径非默认时可用 `dotnet build -p:GameDir=<路径>` 或环境变量 `SP2_GAME_DIR` 指定）

### 完整构建顺序

```bash
dotnet build SP2Chinese.csproj -c Release
python tools/verify_dict.py
python tools/check_dict.py
python dist/build_dist.py          # 合并 dict/ 批次、生成 payload、zip 与 manifest.json
python dist/build_setup.py         # 打包内嵌资源、编译 exe、跑 --selftest、回写 setup 段并签名
python tools/check_dist.py         # 发布前总核验：产物、版本、公钥与 manifest 完全一致
```

### 签名与测试包环境变量

- `build_setup.py` 默认使用本机 `_keys/manifest_private.pem` 签名（可用 `SP2_SIGN_KEY` 指定路径）；私钥不进仓库。
- Fork 分支或本地调试若没有私钥，可设置 `SP2_SKIP_SIGN=1` 跳过签名，或自行生成 RSA-2048 密钥对并替换程序内嵌公钥。
- `SP2_OUT_SUFFIX`：用于生成本地测试安装包后缀，不会覆盖正式 `manifest.json` 或签名。
- `SP2_FONT`：插件运行时字体路径覆盖（仅在游戏进程内生效，打包脚本不读取）。

### 离线测试器（`trtest`）

涉及匹配逻辑或格式模板修改时，需编译并运行与 CI 一致的测试命令：

```bash
dotnet build test/trtest.csproj -c Release
dotnet test/bin/Release/trtest.dll dictionary_zh_cn.tsv                    # 往返 + 占位符审计
dotnet test/bin/Release/trtest.dll dictionary_zh_cn.tsv --format           # 格式模板回归
dotnet test/bin/Release/trtest.dll dictionary_zh_cn.tsv --context          # 上下文覆写校验
dotnet test/bin/Release/trtest.dll dictionary_zh_cn.tsv --diag             # 内部索引状态
dotnet test/bin/Release/trtest.dll dictionary_zh_cn.tsv --manifest manifest.json
```

---

## 词库贡献流程

> [!TIP]
> **只想纠错或补充少数词条（推荐普通玩家）：**
> 无需 Fork 仓库或运行本地脚本，直接到 [GitHub Issues](https://github.com/baiyangmuzz/SP2Chinese/issues) 或 QQ 群 `1128992783` 提交「英文原文 + 建议译文（最好附带界面截图）」即可，由维护者统一合并。

插件运行时只读取仓库根目录的 `dictionary_zh_cn.tsv`，而非直接读取 `dict/` 下的分批文件。词条按精确字符串匹配，多一个空格或换行都会导致未命中（可参考游戏目录 `BepInEx\plugins\SP2Chinese\untranslated.txt` 抓取到的原文）。

### 提交流程（三步）

```bash
# 1. 新建或修改批次文件（UTF-8 无 BOM，LF 换行，英文<TAB>中文）
#    例如新增：dict/new44_你的主题_zh_cn.tsv

# 2. 合并进运行时字典并同步 manifest 哈希（关键一步，勿漏）
python tools/rebuild_dict.py

# 3. 校验（只改词库无需安装 .NET SDK）
python tools/verify_dict.py     # 必须输出 RESULT: in sync.
python tools/check_dict.py      # 必须输出 RESULT: OK
```

完成后提交 `dict/`、`dictionary_zh_cn.tsv`、`manifest.json` 并发起 Pull Request 到 `main`。

### 译稿发布机制

`rebuild_dict.py` 只更新词库内容哈希，不推进 `dictBuild`；维护者会在合并多批译稿后统一运行 `dist/build_dist.py` 推进 `dictBuild` 并发布 Release，避免单条译稿合并就触发全量在线玩家热重载。

### 词条格式规范

- **术语统一**：`Aircraft` 统一译「载具」，`Part` 统一译「部件」，保持简洁避免 UI 截断。
- **禁译清单**：`dict/do-not-translate.txt` 中的官方载具名、挑战名、品牌、XML 属性名不得翻译；若作为独立 key 出现，必须写成恒等行（`key<TAB>key`），CI 会强制检查。
- **可变数字与格式模板**：简单数字用 `{0}`；游戏内的非零索引、对齐说明符或命名槽位（如 `Lap {Lap}/{NumLaps}`）原样保留槽位，走格式模板正则路径。
- **动态拼接文本**：运行时拼接变量用 `{*}` 标记并在译文中原样保留。
- **快捷键提示**：原文方括号绑定名（如 `[SaveAircraft]`）必须原样保留。
- **刻意保留英文**：写成恒等行（`key<TAB>key`），不要写中文占位说明；既不参与翻译也不会再记入 `untranslated.txt`。
- **上下文消歧**：同一英文在不同界面需要不同译法时，在 `dict/zz_context_overrides.tsv` 使用 `@ctx:<面板token>::<原文>` 格式限定作用域。

---

## 实现原理简述

- **文本匹配与入口**：通过 Harmony 钩子拦截 `TMPro.TMP_Text`（`set_text` / `SetText`）、`TextMeshProUGUI.Awake`、`UnityEngine.UI.Text.OnEnable` 与 `TextWidget` 的读写；场景切换时执行一次 `ScanActiveScene()` 兜底预制体静态文本。
- **逻辑与显示分离**：`TextWidget` 的 getter 返回原始英文 `_text`，保证游戏内部按按钮文字做字符串比对（如「绑定输入」对话框、涂装分类等）不会因汉化失效，同时显示层正常渲染中文。
- **字体图集与防卡顿**：采用 `1024×1024` 动态多图集（`Dynamic` + `isMultiAtlasTexturesEnabled`），启动时仅同步预热当前词库实际用到的全部非 ASCII 字符，兼顾冷启动速度与运行期流畅度；同时关闭 CJK 字形的 `getFontFeatures` 扫描并在渲染前批量补字，避免运行时触发 OpenType `GSUB/GPOS` 扫描导致界面卡顿。
- **第三方 Mod 隔离与字体共享**：仅对游戏本体程序集（`Game`、`Assembly-CSharp`、`Jundroo.*`）的 `WidgetScript` 界面执行文本替换；第三方 Mod 自定义界面自动跳过文本翻译，但保留全局中文字体回落，方便其他 Mod 直接显示中文。
- **安全更新**：`manifest.json` 搭配 `manifest.json.sig`（RSA-2048 / SHA-256），插件与安装器均采用「先验签、后比对哈希、限制分发域名、失败自动回滚」的闭环校验。

---

## 问题反馈

在 QQ 群 `1128992783` 反馈或提交 GitHub Issue，请附带：

1. `BepInEx\plugins\SP2Chinese\loaded-build.txt` 内容
2. 问题界面截图
3. 若为漏译，附 `BepInEx\plugins\SP2Chinese\untranslated.txt` 中对应的行
