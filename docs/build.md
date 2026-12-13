# 构建 SharpFAI.Editor

## 环境

- Windows x64 和支持 OpenGL 4.1 的显卡驱动。
- Git 与能构建 `net10.0` 项目的 .NET SDK，例如 .NET 10 SDK。
- 构建 Android 客户端还需要 .NET 11 SDK、`android` workload、Android SDK 和 arm64 设备或模拟器。
- 准备原版滤镜资源时，需要本机安装的《冰与火之舞》（ADOFAI）和游戏的 `*_Data` 目录。
- 导出 MP4 和播放背景视频需要 `ffmpeg`。SharpMP4 随程序构建，负责 MP4 系列容器的解析和导出封装。`ffprobe` 用于其他容器，以及 SharpMP4 无法读取的文件。可将 FFmpeg 工具放在程序旁边或加入 `PATH`。

## 1. 获取源码

```powershell
git clone --recurse-submodules https://github.com/adofaiex/SharpFAI.Editor.git
cd SharpFAI.Editor
```

如果已经克隆，可在仓库根目录执行 `git submodule update --init --recursive` 补齐子模块。

| 位置 | 内容 |
| --- | --- |
| `src/SharpFAI/`、`src/Thrust/` | Git 子模块根目录 |
| `src/` | `SharpFAI.Editor`、`SharpFAI.Player`、`SharpFAI.SourceGenerator` 和 `SharpFAI.ModApi` 项目 |
| `src/mods/` | `SharpFAI.Mcp`、`SharpFAI.WebMirror` 和 `SharpFAI.RainbowUi` |
| `tests/` | `SharpFAI.Editor.Tests` 和 `SharpFAI.Player.Tests` |
| 仓库根目录 | `SharpFAI.Editor.slnx`、独立脚本，以及 `build/`、`examples/`、`GameFiles/` 和 `tools/` |

编辑器的窗口分部类集中在 `Window/`，谱面文档、节拍时间轴、属性检查器和文件存取分别位于 `Chart/`、`Timing/`、`Inspector/` 和 `Storage/`。播放器的启动和窗口代码位于 `Hosting/`，桌面工具、音频输出、捕获导出和更新分别位于 `Desktop/`、`AudioOutput/`、`Capture/` 和 `Updates/`。公开类型、窗口分部类和程序入口保留原有命名空间。

新增内置事件的属性元数据记录在 `EditorEventMetadata.Generated.cs`。可用 `python docs/Generate-EditorEventMetadata.py "原版 LevelEditorProperties.txt 的路径"` 重新生成，包含默认值、枚举、数值范围和字段显示条件；普通构建不需要安装原版或执行生成脚本。

原 Glass 界面与停靠实现现已并入 `src/SharpFAI.Editor`，对应测试并入 `tests/SharpFAI.Editor.Tests`，无需单独的 Glass 项目。已有的启动与发布命令会使用新界面。首次运行会初始化旧主编辑器布局；检测到 `%LOCALAPPDATA%\SharpFAI\Glass\glass-workspace.json` 时则直接沿用旧 Glass 工作区，显式的 `SHARPFAI_DATA_DIRECTORY` 优先。

## 2. 准备原版游戏资源

基础构建可跳过此步，但会使用占位贴图并缺少部分砖块图标。要使用原版事件音效、滤镜、砖块贴图和图标，在仓库根目录运行下列命令，选择游戏安装目录或它的 `*_Data` 目录。

```powershell
dotnet run --project .\build\PrepareGameAssets -c Release
```

命令行或自动化构建可直接传路径。

```powershell
dotnet run --project .\build\PrepareGameAssets -c Release -- --game-dir "D:\Games\A Dance of Fire and Ice"
```

工具会复用已缓存的 AssetRipperPatcher 和 HLSLcc。缺少所需版本时，它会从 GitHub 下载 Windows x64 发布包并校验 SHA-256。若只想下载工具或检查正式版本更新，可运行下列命令。

```powershell
dotnet run --project .\build\PrepareGameAssets -c Release -- --download-tools
```

控制台会显示各阶段的进度。游戏资源准备结束后，`GameFiles/Prepared.current` 指向当前资源包，后续构建会自动使用它。只要工具和游戏文件的内容相同，重复准备会复用已有结果。旧版手动配置仍可参考 [GameFiles 说明](../GameFiles/README.md)。

准备资源或导入新版 ZIP 时，工具会把可用的砖块贴图、玩家图标、默认装饰贴图和原版星球图集 `planet-white.png` 自动复制到 `src/SharpFAI.Player/Resources`。没有图集时使用程序生成的圆形星球。生成的 PNG 不纳入 Git；应用图标、字体和项目自己的着色器仍保留。较旧游戏版本或 ZIP 缺少的贴图不会覆盖本地文件。

编辑器的「位置轨道」连接线也使用准备好的原版资源。新版工具会导入 `ADOFAI/ScrollingSprite` 和编辑器使用的 `dotted-line.png`。基础构建使用内置虚线。

可以把当前已准备的资源导出成 ZIP，再在另一份源码工作区离线导入。导入会校验并解压资源，然后更新 `GameFiles/Prepared.current`，无需安装游戏或下载提取工具。

```powershell
dotnet run --project .\build\PrepareGameAssets -c Release -- --export-zip ".\adofai-assets.zip"
dotnet run --project .\build\PrepareGameAssets -c Release -- --import-zip "D:\Archives\adofai-assets.zip"
```

省略路径会打开文件选择窗口。ZIP 包含构建用的纹理、GLSL、事件音效、资源元数据和游戏程序集。旧版 ZIP 仍可导入；要加入事件音效，重新从游戏目录准备一次并重新构建即可。

## 3. 编译与运行

```powershell
dotnet build .\SharpFAI.Editor.slnx -c Release
dotnet run --project .\src\SharpFAI.Editor -c Release --no-build
```

同一个编辑器程序可以用 `--player` 启动播放器模式。

```powershell
dotnet run --project .\src\SharpFAI.Editor -c Release --no-build -- --player --open "D:\Charts\example.adofai"
```

### Android

Android 项目独立使用 `net11.0-android`，桌面编辑器、播放器和测试仍使用 `net10.0`。项目配置为 arm64、API 24 以上、横屏全屏和 `targetSdkVersion 28`。

```powershell
dotnet build .\src\SharpFAI.Editor.Android\SharpFAI.Editor.Android.csproj -c Debug
dotnet build .\src\SharpFAI.Editor.Android\SharpFAI.Editor.Android.csproj -t:Run -c Debug
```

Debug APK 写入 `src\SharpFAI.Editor.Android\bin\Debug\net11.0-android\android-arm64\cn.starray.sharpfai-Signed.apk`。Android 客户端当前已包含 OpenGL ES 3.0 宿主、触摸与软键盘输入、横屏全屏布局、中文字体、自绘 ImGui 文件打开/保存对话框和基础谱面读写。详细限制见 [Android 项目说明](../src/SharpFAI.Editor.Android/README.md)。

Windows 发布包可在可执行文件名后加 `--player` 启动播放器。`--player --help` 会列出截图、视频导出和参数覆盖选项。

普通播放器可用 `--time` 定位到歌曲文件的秒数并暂停，使用 `--original-trail` 仅为本次启动启用原版拖尾。此命令不执行截图或离线渲染。

```powershell
dotnet run --project .\src\SharpFAI.Editor -c Release --no-build -- --player --open "D:\Charts\example.adofai" --time 30 --original-trail
```

批量截图使用 `--shots` 输出目录和 `--times` 逗号分隔的歌曲秒数。每个位置先通过普通播放器预滚（默认 2 秒，可用 `--preroll` 修改），截取不含界面的当前帧，写入实际时间和砖块信息的 `manifest.json` 后自动退出；不调用视频导出或离线时间定位。`--size` 指定截图分辨率。

```powershell
dotnet run --project .\src\SharpFAI.Editor -c Release --no-build -- --player --open "D:\Charts\example.adofai" --shots ".\comparison" --times 30,60,90 --original-trail --size 1920x1080
```

## 4. 测试和打包

```powershell
dotnet test .\SharpFAI.Editor.slnx -c Release
```

`tests/SharpFAI.Editor.Tests/` 和 `tests/SharpFAI.Player.Tests/` 是主测试项目。Mod 相关测试保留对通用宿主和 API 行为的覆盖，不引用或测试具体 Mod。需要桌面 OpenGL 的集成测试可单独选择运行；涉及 MP4 编码的测试还需要 FFmpeg。

在仓库根目录用 PowerShell 7 运行 `publish.ps1`。默认打包 Windows、Linux 和 macOS 的自包含单文件，构建三个 Mod，并生成 Android arm64 全量 Release APK。Android APK 使用 `EmbedAssembliesIntoApk=true`，可直接安装，只作为 GitHub Release 附件发布，不进入 MultiPlatforms ZIP。

| 文件 | 说明 |
| --- | --- |
| `publish/SharpFAI.Editor-win-x64-<版本>.exe` | Windows x64 |
| `publish/SharpFAI.Editor-win-x64-latest.exe` | 每次发布 Windows 后覆盖的固定文件名副本，内容与本次版本化 EXE 一致 |
| `publish/SharpFAI.Editor-linux-x64-<版本>` | Linux x64 |
| `publish/SharpFAI.Editor-osx-x64-<版本>` | macOS x64 |
| `publish/SharpFAI.Editor-osx-arm64-<版本>` | macOS arm64 |
| `publish/SharpFAI.Editor-android-arm64-<版本>.apk` | Android arm64 全量 Release APK，仅用于 GitHub Release |
| `publish/Mods/SharpFAI.Mcp/` | MCP Mod 运行目录 |
| `publish/Mods/SharpFAI.WebMirror/` | Web 镜像 Mod 运行目录 |
| `publish/Mods/SharpFAI.RainbowUi/` | 彩虹 UI Mod 运行目录 |
| `publish/SharpFAI.Editor-MultiPlatforms-<版本>.zip` | 所选平台的可执行文件、字体许可证和 `Mods/` 下的三个解压版 Mod |

```powershell
pwsh -NoProfile -File .\publish.ps1
```

用 `-Runtime` 打包指定平台，可选 `win-x64`、`linux-x64`、`osx-x64`、`osx-arm64`。

```powershell
pwsh -NoProfile -File .\publish.ps1 -Runtime linux-x64,osx-arm64
```

脚本先做一次覆盖全部目标运行时的还原，各平台随后的发布因此可以带 `--no-restore`，不再每个平台各还原一次；Mod 也在同一次流程里省掉重复还原。

常用开关：

| 开关 | 作用 |
| --- | --- |
| `-SkipZip` | 跳过 MultiPlatforms ZIP，仍输出可执行文件和 Mod。适合本地反复调试 |
| `-SkipAndroid` | 跳过 Android 全量 Release APK。适合不需要手机包的本地迭代 |
| `-FastZip` | ZIP 使用最快压缩级别，构建更快，下载包大约大 10% |
| `-Parallel` | 多个平台同时发布。更快，但共享 NuGet 资产状态；仓库里有其他构建在跑时不要用 |
| `-NoSingleFileCompression` | 关闭单文件压缩。单平台串行时更快，但体积增大约 50%，并行时实测反而更慢 |

本机 8 核实测：四个平台 + ZIP 约 **100 秒**（改动前约 4–5 分钟）；`-Runtime win-x64 -SkipZip` 热缓存约 **27 秒**。

维护者可在仓库根目录使用未纳入版本控制的本地 `release.ps1`。先提交并推送对应版本的源码。脚本从 Git 凭据助手读取 GitHub 登录凭据，从本地脚本配置读取 ATL 登录信息。已核对的本地版本调用一次 `publish.ps1`，GitHub Releases 附件包含各桌面平台可执行文件、Android APK、MCP、彩虹 UI 和 Web 镜像。MultiPlatforms ZIP 包含桌面可执行文件、字体许可证及三个 Mod，不包含 Android APK；严格校验后上传到 ATL。使用新的附件或 ZIP 前，需核对并调整本地脚本的校验清单。打包产物不等于自动上传的附件。需要预览操作时加 `-WhatIf`。

```powershell
pwsh -NoProfile -File .\release.ps1 -Tag stable -Changelog "中文更新说明"
```
