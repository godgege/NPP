# 历史归档

这里保存从仓库根目录迁入的旧 Netch 实现、工具和资源，供查阅历史实现使用，不参与当前 NPP 的构建、测试和发布。

| 路径 | 内容 |
| --- | --- |
| `Netch/` | 原 Netch WinForms 工程，包括旧界面和代理实现 |
| `Other/` | 旧版第三方依赖构建工具，含原有 `_Archive/` |
| `RedirectorTester/` | 旧版 .NET Framework 重定向器测试工具 |
| `Storage/` | 当前 NPP 不再打包的旧规则、语言包、配置、二进制及原资源说明 |
| `build.ps1`、`clean.ps1`、`sha256.ps1` | 旧 Netch 构建、清理和校验脚本 |
| `TODO2.md` | Netch Lite 阶段的功能记录 |
| `jetbrains.svg` | 旧项目的赞助标识 |
| `packages/`、`velopack/` | 旧安装包、更新包、便携包及重复的便携版副本，本地产物不提交到 Git |
| `TestResults/` | 历次功能验证的程序、日志和诊断文件，本地产物不提交到 Git |
| `NPP.Routing/` | 已被新分流接口替代的托管实现、配置模型、协议服务器、TUN/抓包及 RouteHelper 源码 |
| `NPP/` | 被替代的启动装配、模式/服务器界面和旧服务适配器 |

当前开发入口为根目录的 `NPP.sln`、`scripts/build.ps1` 和 `Tests/`。
当前发布产物按版本统一放在根目录 `dist/`，测试结果统一放在 `Tests/results/`。
当前功能工程为 `NPP.Routing/` 和 `NPP.Nodes/`。原生工程及 `nfdriver.sys` 已收进 `NPP.Routing/Native/`；当前工程的编译设置直接写在各自的 `.csproj` 中，旧工程引用的共享配置不再保留。

旧工程引用共享文件的位置已随迁移调整；归档内容本身不保证能用当前工具链构建。旧脚本仅供手动查阅和使用，不要将其接入当前 CI。新功能和修复应在当前工程中进行。
