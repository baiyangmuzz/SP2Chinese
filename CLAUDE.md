# SP2Chinese 工程准则

所有代码、文档、配置文件始终维持「初次编写完成的纯净最终形态」，拒绝临时修补、冗余残留与环境不一致。

## 四条铁律

1. **禁止补丁修复**
   - Bug 必须追溯根因，底层缺陷整体推倒重写。
   - 不新增 `if` 特判、不复制旧逻辑改参数、不加开关绕开问题。
   - 宁可暂停迭代，不用治标补丁给脏代码续命。

2. **代码自解释**
   - 变量、函数、类命名清晰直观，代码本身说明行为。
   - 注释仅保留业务硬性规则、逻辑设计初衷。
   - 删除所有解释代码行为的注释、装饰分隔线、历史版本号吐槽及注释屏蔽的废弃代码。

3. **彻底清理冗余残渣**
   - 项目内无备份文件、临时缓存、死代码、无效导入。
   - 错误逻辑直接删除，不保留半成品中间状态。
   - 每次修改完成全目录清理无用文件。

4. **操作与发布纪律**
   - 未经明确允许，不修改文件、不封包、不推送到 GitHub / Gitee。
   - 提交记录统一使用简洁中文。
   - 发布前必须全部通过 `verify_dict.py`、`check_dict.py`、`trtest` 与 `check_dist.py`。

## 项目结构与常用命令

- 插件源码：`src/`（`SP2Chinese.csproj`）
- 安装器源码：`dist/setup/src/`（`dist/setup/SP2Chinese.Setup.csproj`）
- 词库分批源：`dict/*.tsv` → 合并产物 `dictionary_zh_cn.tsv`
- 官网源码：`site/`（同步 `docs/index.html` 与 `site` 分支）
- 常用校验与构建：
  - `python tools/rebuild_dict.py && python tools/verify_dict.py && python tools/check_dict.py`
  - `dotnet build SP2Chinese.csproj -c Release && dotnet build test/trtest.csproj -c Release`
  - `.\test\bin\Release\trtest.exe dictionary_zh_cn.tsv --format && .\test\bin\Release\trtest.exe dictionary_zh_cn.tsv --context`
  - `python dist/build_dist.py && python dist/build_setup.py && python tools/check_dist.py`
  - `python tools/sync_gitee.py --repo baiyangmuzz/sp2-chinese`（读取 Windows 用户环境变量 `GITEE_TOKEN`）
