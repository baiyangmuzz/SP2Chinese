# 简体中文术语与验收

## 界面用语

按钮以动作开头，例如「添加分段」「编辑机翼外形」。教程引用按钮、分类和属性时沿用面板上的名称。优先省略人称，确需称呼时用“你”。保留载具名称、作者署名和官方活动名称。

| 原文 | 使用场景 | 中文 |
| --- | --- | --- |
| Pitch / Roll / Yaw | 操纵轴 | 俯仰 / 滚转 / 偏航 |
| Pitch Range | 陀螺仪 / 螺旋桨 | 俯仰范围 / 桨距范围 |
| Collective / Cyclic | 旋翼操纵 | 总距 / 周期变距杆 |
| Cyclic Pitch / Cyclic Roll | 旋翼操纵通道 | 纵向周期变距 / 横向周期变距 |
| Trim | 飞行操纵 / 仪表外观 | 配平 / 饰边样式 |
| IAS / TAS / GS | 速度指示 | 指示空速 / 真空速 / 地速 |
| Gear | 飞行界面 / 传动系统 | 起落架 / 挡位 |
| Wheel | 飞机起落架 / 地面车辆及通用分类 | 机轮 / 车轮 |
| Suspension / Travel | 车辆 | 悬架 / 行程 |
| Gearbox / Transmission / Gear Ratio | 动力传动 | 齿轮箱 / 变速箱 / 传动比 |
| Speed | 绞盘 / 活塞 / 旋转器 | 收放速度 / 伸缩速度 / 旋转速度 |
| Power | 电磁铁 / 发动机 | 磁力 / 发动机功率 |
| Gun / Cannon / Wing Gun | 通用武器 / 描述明确为机炮的机翼武器 | 机枪 / 机炮 / 机翼机炮 |
| Master Arm / SAR Missile | 武器控制与制导 | 武器总开关 / 半主动雷达制导导弹 |
| Float | 排气效果 / 变量类型 | 烟羽浮升 / 浮点数 |
| Floor / Log | 计算函数 | 向下取整 / 对数 |

## 表达式与原文保护

- 自定义输入示例 `Pitch + Trim * 0.5` 中只有配平输入减半。示例 `Activate1 ? Pitch : 0` 在激活组 1 关闭时输出 0。公式按原样复制，翻译示例说明与链接标题。
- 自动补全保留可输入的英文符号，再以括号显示解释。Overload 属性名、变量名、格式槽位、链接地址和快捷键标识符保持原样。
- 界面中的同名词使用 `@ctx:作用域::原文` 分流。部件属性作用域来自游戏的 `PartProperties_类型名`，例如 `PartProperties_GyroscopeData`。只在能确认面板来源时指定窄义译文。
- 载具说明按当前资源完整收录，核对 AG 编号、开关默认状态、正负方向、数值和单位。禁止用模糊相似度把新版操纵说明匹配到旧译文。

## 游戏更新后的核对

本地检查需要 Python 3.11、UnityPy、PowerShell 7、.NET 10，以及游戏目录内 BepInEx 提供的 Mono.Cecil。以 PowerShell 执行以下命令。将环境变量 `SP2_GAME_DIR` 指向游戏根目录。

```powershell
python -m pip install UnityPy==1.25.3
dotnet build test/trtest.csproj -c Release
python -B -X utf8 tools/audit_game.py
```

需要跟踪版本差异时，首次核验通过后保存本机快照。游戏升级后先对比，检查变更并同步词库，复核通过再更新快照。不要提交本机快照或玩家日志。

```powershell
$baseline = Join-Path $env:LOCALAPPDATA 'SP2Chinese-game-text.json'
python -B -X utf8 tools/audit_game.py --baseline $baseline --save-baseline
python -B -X utf8 tools/audit_game.py --baseline $baseline
```

工具提取 resources.assets 的界面 XML、部件和载具说明，以及 Game.dll 的属性注解。按类别和原文去重，同一原文在不同作用域分别回放。界面样式与激活组使用代表值展开。返回中文、应保留、纯变量、异常分开统计。快照按场景记录摘要，改写显示为旧文本移除和新文本增加。载具说明另按完整原文比对。漏译、保护词误译、失效载具说明或整类资源缺失均返回非零。

## 实机验收

### 自动回归

在 Windows 上安装与当前源码一致的汉化候选包，退出游戏，保持 Steam 已登录。需要 PowerShell 7、项目使用的 .NET SDK 和 Python 3.10 或更新版本。使用其他游戏目录时设置 `SP2_GAME_DIR`。

```powershell
python -m pip install UnityPy==1.25.3 Pillow
python -B -X utf8 tools/qa.py
```

命令编译翻译器、汉化插件和独立 QA 插件，核对已安装的 DLL 和词库摘要。仅部署 `BepInEx/plugins/SP2Chinese.QA`，不替换正式插件。启动前生成五分钟有效的一次性请求，正常启动游戏时没有这一请求，QA 不会遍历界面。QA 不进入发布包。验收时保持游戏窗口可见，避免切换菜单。Ctrl+C 会请求停止自动路线。意外中断时可在退出游戏后删除未消费的 `BepInEx/SP2Chinese.QA/request`。

主菜单、飞行入口、游戏设置、画质和五个控制分类在原始画面、1280×720、1600×1000 下分别检查。随后恢复原始模式，打开设计器、遍历部件分类与常用面板，进入单人飞行并返回主菜单。检查点由页面特征和截图尺寸校验。滚动采样单独计数。程序不会自动提交设置、保存设计、加入服务器或强制关闭游戏。

报告保存在项目的 `.qa/<报告编号>/`。查看 `report.md` 中的截图索引、`report.json` 中的控件路径和实际边界、`static.txt` 中的词库与资源差异。非零退出码表示运行中断、检查未通过或存在待复核项。游戏目录的 `BepInEx/SP2Chinese.QA/<采集编号>/` 保存原始截图和文本，可能含自定义名称，不要上传。保留采集目录即可重放。

```powershell
python -B -X utf8 tools/qa.py --replay "采集目录完整路径"
python -B -X utf8 test/test_qa.py
```

重放会重新检查当前词库，画面仍属于采集时的版本。资源基线只在资源校验通过时更新，问题基线只在路线完整且没有运行错误时更新。新增和消失按页面、问题类型和文本比较。术语规则维护在 `qa/terms.tsv`，三列分别为上下文、原文、期望译文。

字形边界、截断标记和截图对比度用于定位风险。受保护型号、玩家命名和已识别的第三方菜单保留原文。自动结果不代表已验证所有语义、缩放比例、遮挡或未触发的游戏状态。

### 专项复核

| 界面 | 复核操作 |
| --- | --- |
| 飞行仪表 | 查看起落架竖排文字、目标距离的单位与换行、阻力点数和警告框 |
| 设计器 | 对照汽车及飞机教程的分类和按钮，切换机翼、陀螺仪、排气管与仪表属性 |
| 载具说明 | 核对 The Chief 的 AG1 和 AG8、USS Tiny 的 VTOL、Mink 的两项 50% |
| 自定义输入 | 检查两条示例的颜色与公式、文档链接、自动补全、输入框和变量输出 |
| 显示比例 | 在常用分辨率与缩放下检查换行、字号、边缘裁切及缺字，切换语言后复查 |

静态匹配无法判断运行时布局、玩家自定义文本、第三方模组或联网内容。保留英文的型号、缩写与表达式应单独验收。
