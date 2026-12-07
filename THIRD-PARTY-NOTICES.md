# Third-Party Notices / 第三方组件许可声明

SP2Chinese 的发行包（`SP2Chinese-Setup-v*.exe` 与 `SP2Chinese-v*.zip`）随附以下未修改的官方第三方运行时组件，以便玩家一键安装。这些组件**不适用**本项目的 MIT / CC BY-NC-SA 4.0 许可，而是继续沿用其各自原有的开源许可协议。

## LGPL-2.1 组件

以下组件采用 **GNU Lesser General Public License v2.1 (LGPL-2.1)** 许可，完整协议文本见同目录下的 [`LICENSE-LGPL-2.1.txt`](LICENSE-LGPL-2.1.txt)。

- 本项目仅分发官方未修改的二进制文件，未对库本身作修改，也未限制用户自行替换、升级或调试这些动态链接库（`BepInEx/core/` 与 `winhttp.dll` 等）。
- 如需获取对应版本的完整源代码，请访问下方官方代码仓库。

| 组件 | 版本 | 包含文件 | 版权声明 | 协议 | 官方源码仓库 |
| --- | --- | --- | --- | --- | --- |
| **BepInEx** | 5.4.23.2 | `BepInEx/core/BepInEx.dll`, `BepInEx.Preloader.dll`, `BepInEx.Harmony.dll`, `HarmonyXInterop.dll` 及对应 `.xml` | Copyright (c) 2018 Bepis | LGPL-2.1 | https://github.com/BepInEx/BepInEx |
| **UnityDoorstop** | 4.3.0 | `winhttp.dll`, `.doorstop_version`, `doorstop_config.ini` | Copyright (c) NeighTools | LGPL-2.1 | https://github.com/NeighTools/UnityDoorstop |

## MIT 组件

以下组件采用 **MIT License** 许可：

| 组件 | 版本 | 包含文件 | 版权声明 | 协议 | 官方源码仓库 |
| --- | --- | --- | --- | --- | --- |
| **HarmonyX** | 2.9.0 | `BepInEx/core/0Harmony.dll`, `0Harmony20.dll`, `0Harmony.xml` | Copyright (c) 2022 BepInEx; Copyright (c) 2017 Andreas Pardeike | MIT | https://github.com/BepInEx/HarmonyX |
| **MonoMod** | 22.01.29.01 | `BepInEx/core/MonoMod.RuntimeDetour.dll`, `MonoMod.Utils.dll` 及对应 `.xml` | Copyright (c) 2022 0x0ade | MIT | https://github.com/MonoMod/MonoMod |
| **Mono.Cecil** | 0.10.4.0 | `BepInEx/core/Mono.Cecil.dll`, `Mono.Cecil.Mdb.dll`, `Mono.Cecil.Pdb.dll`, `Mono.Cecil.Rocks.dll` | Copyright (c) 2008 - 2018 Jb Evain | MIT | https://github.com/jbevain/cecil |

### MIT License

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
