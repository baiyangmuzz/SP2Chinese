# SimplePlanes 2 简体中文汉化（国内镜像）

**这是下载镜像。源码、更新日志、问题反馈都在 GitHub：**
https://github.com/baiyangmuzz/SP2Chinese

游戏本身没有中文。这个补丁在运行时把界面、聊天、载具说明等文本换成中文，
共 10,555 条词条，随游戏更新与玩家反馈持续校对。

## 下载

到右边的 **发行版 / Releases** 页面，下载 `SP2Chinese-Setup-v<版本>.exe`。

文件是从 GitHub 原样同步过来的，大小和 SHA256 与 GitHub Release 页面一致：

```
SP2Chinese-Setup-v1.8.3.exe
大小   1292800 字节
SHA256 f6147b5a465b0d63c36c85c2bd6eb9e0fcd0a44337b84ce071bb955771a9bb06
```

## 1.8.3 更新

- 修复带大型 HUD / MFD / 3D 标签的载具时帧率大幅下降的问题。
- 修复中文玩家名导致击杀/坠机播报不翻译；补全全部 42 条联机击杀播报与导弹脱锁提示；`Fox One / Two / Three` 保留原简语并附中文含义。
- 补全画质/天气/鼠标/默认等设置选项，词库更新至 10,555 条。

## 安装

1. 退出游戏
2. 双击 exe，管理员授权选「是」
3. 点「开始安装」，显示「安装完成」后就能进游戏

安装器会自己找 Steam 游戏目录；找不到才需要手动选择。
已有 BepInEx 和其它模组不会被覆盖。

## 注意

- **1.7.5 起安装器的自动更新优先走 Gitee**，Gitee 不可达时才回落 GitHub。
  已经装了 1.7.4 或更早版本的用户，需要先手动下载 1.8.0 覆盖安装一次，
  之后才会走 Gitee 更新通道（词库和备份都会保留）。
- 本项目开源免费，**不会收费**。如果有人在任何平台向你收费，那不是我们。

## 交流

QQ 群：1128992783

---

维护者：同步脚本在 https://github.com/baiyangmuzz/SP2Chinese/blob/main/tools/sync_gitee.py
（`GITEE_TOKEN=xxx python tools/sync_gitee.py --repo 你的名字/SP2Chinese-mirror`）
