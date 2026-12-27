# 安装器回归测试

Windows CI 编译全部测试工程，运行 `UpdateTest`、`SecurityTest` 和 `InstallTests.ps1`。后者在系统临时目录生成模拟文件，调用三个安装器测试程序，并模拟 PowerShell 在线更新、离线重装和写入失败。测试不会操作真实游戏目录。

```powershell
foreach ($project in Get-ChildItem dist/setup/test/*.csproj) {
    dotnet build $project.FullName -c Release
    if ($LASTEXITCODE) { throw $project.Name }
}
.\dist\setup\test\bin\Release\net48\UpdateTest.exe
.\dist\setup\test\bin\Release\net48\SecurityTest.exe
.\dist\setup\test\InstallTests.ps1
```

| 测试 | 验证内容 | 参数 |
|---|---|---|
| `Cycle` | 连续 5 轮安装 + 卸载，备份不无限堆积 | `payload.zip manifest.json` |
| `KeepDictTest` | 本地词库比包内新时保留本地，不报校验失败 | `payload.zip manifest.json 新词库.tsv` |
| `RollbackTest` | 历史备份列表、回滚内容正确、目录穿越被拒 | `payload.zip manifest.json` |
| `SecurityTest` | 恶意路径穿越、冲突加载器、提交失败回滚、目录联接防护 | 无 |
| `UpdateTest` | 版本比较、URL/重定向白名单、词库升级决策与离线错误 | 无 |
| `E2E` | 手动测试安装器自更新全链路（发现 → 下载 → 校验 → 替换） | `manifest.json` |

各测试退出码应为 0。自更新全链路测试需由维护者单独运行。
