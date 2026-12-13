# NPP 应用识别与分流规则

在 **应用分流** 勾选一个应用后，展开详情可以查看它的分流目录、额外的精确 EXE 和文件预览。目录下新出现的 EXE 在第一次建立 TCP 连接或创建 UDP 套接字时就能匹配。更新器可以任意命名子目录。

## 选择代理范围

| 安装或启动方式 | 如何配置 | 更新后的行为 |
| --- | --- | --- |
| 应用有专用安装目录 | 勾选自动发现的应用 | 一个目录下发一条规则，覆盖其子目录。更新器在目录里新增或替换文件时自动生效 |
| 辅助程序独立放在 AppData 等专用目录 | 展开原应用，使用 **添加目录** | 同一个应用组可以覆盖多个目录。辅助程序由服务或计划任务启动时也按路径命中 |
| 辅助程序位于多个产品共用的目录 | 使用 **添加 EXE** 选择需要的文件 | 只匹配此文件的完整路径。其他目录的同名程序分别判断 |
| 手动添加主程序 | **添加应用** 后勾选该 EXE。需要整目录时勾选 **同时代理目录及子目录中的 EXE**，可用 **更改目录** 调整 | 保留主程序的精确路径及启动入口。选定的目录可以与主程序分开 |
| 临时助手位于安装目录外，由应用直接或间接启动 | 开启 **分流设置 → 代理全部子进程** | NPP 记录子进程归属。对必须保证首连的固定助手，配置专用目录或精确 EXE |
| 旧版逐个手选的 EXE | 沿用原有清单 | 按明确选中的文件分流 |

运行中可以勾选、取消勾选、添加和移除额外路径。新规则用于后续连接。原有 TCP 连接和已创建的 UDP 套接字继续使用创建时的处理方式。目录内的文件清单供展开预览，目录匹配直接使用进程映像路径。 [应用组编辑](NPP/ViewModels/MainViewModel.ApplicationRules.cs) · [启动与热更新](NPP/Services/RoutingManager.cs)

## 应用发现和启动入口

| 来源 | 如何确定安装目录 | 用于找回勾选的标识 |
| --- | --- | --- |
| 注册表卸载项 | 优先用有效的 `InstallLocation`，其次用 `DisplayIcon` 指向的目录。`DisplayIcon` 指向有效 EXE 时可提供主 EXE | 注册表分支和卸载子项。另存同一分支下的发布者和显示名，以应对 MSI 产品代码变化 |
| 当前用户和公共开始菜单的 `.lnk` | 解析快捷方式目标，取现存 EXE 的父目录。快捷方式本身可用于启动 | `.lnk` 的完整路径。目标 EXE 更新后可以继续使用同一个快捷方式 |
| MSIX / AppX | 枚举当前用户的包，读 `AppxManifest.xml` 声明的 `Executable`，取该 EXE 的父目录 | 包系列名 `PackageFamilyName` 加清单 `Application.Id`。有可用启动入口时，以 `PackageFamilyName!Application.Id` 启动 |

同一安装目录下的发现结果汇总为一个应用条目。卸载项声明的安装位置和包应用目录提供归属依据。只有快捷方式或显示图标时，还要核对父目录名与应用名或 EXE 名。系统共用位置和存在冲突的入口需要收窄到明确的文件。快捷方式只提供一个直接启动目标。启动器随后拉起的程序可以从其他子目录或应用目录之外联网。 [应用发现](NPP/Services/AppDiscoveryService.cs)

## 保存与匹配

配置文件为当前数据目录下的 `data/settings.json`。组键由 `app|`、`directory|` 或 `file|` 加规范化路径组成，分别对应自动发现应用、手动文件夹和手动 EXE。 [设置与数据](NPP/Configuration/README.md)

| 字段 | 用途 |
| --- | --- |
| `routing.applicationDirectories` | 已勾选的自动发现应用及安装根目录 |
| `routing.selectedApplicationIdentities`、`routing.selectedApplicationExecutableNames` | 各安装根目录的发现标识和已知主 EXE 文件名 |
| `routing.applicationRules` | 当前统一规则。按组保存 `directories` 和 `executables`，分别是完整目录和精确 EXE 路径 |
| `routing.processGroups` | 兼容读取旧的精确路径清单。同一组已有新规则时，忽略此组的旧清单 |
| `routing.manualApplicationTargets` | 手动条目。旧版固定文件清单与用户选定的整个文件夹分别保存 |
| `routing.applicationLaunch` | 启动程序、分流自启动和手动主程序的目录选项 |

在满足分流协议与网络选项的前提下，TCP 和 UDP 使用相同的进程匹配顺序。

1. **精确 EXE**。比较联网进程的完整路径，忽略大小写。
2. **最具体的目录**。目录键以反斜杠结尾。嵌套目录优先取最长匹配。例如 `D:\Apps\Client\` 可以覆盖 `D:\Apps\Client\build\Helper.exe`，相邻的 `D:\Apps\Client-Beta\Helper.exe` 单独判断。
3. **子进程继承**。仅在开启子进程代理且前两项都未命中时使用。继承来源必须仍在生效的规则集合中。

相同路径只下发一次，按首次加入当前规则集合的组计算流量。原生组件先构造完整的候选规则集，再原子替换。替换失败时沿用上一份有效规则。路径和归属均保留的规则继续使用原流量计数。调试时在 **日志 → 规则明细** 查看实际联网 EXE、PID、连接号及命中来源，再查对应的 SOCKS5 连接结果。 [规则下发](NPP.Routing/NativeProcessRedirector.cs) · [优先级与归属](NPP.Routing/Native/Redirector/ProcessRules.h) · [连接处理](NPP.Routing/Native/Redirector/EventHandler.cpp)

### 子进程继承

`routing.advanced.includeChildProcesses` 对新配置默认开启。启动分流时先订阅 Windows 进程创建和退出事件，再按创建时间补录已运行的进程。每条记录使用 PID 和创建时间识别实例。创建子进程时，先查父进程的直接规则，再查它继承的有效规则。父进程退出后，已记录的子进程仍保留归属。进程退出事件只清除对应实例，后续复用同一 PID 的进程重新判断。

进程事件异步送达。事件晚到时，NPP 可以沿仍存活的父进程链回查，最多 32 层。若事件订阅失败，会记录原因并使用父链回查。若父进程已退出且创建记录尚未到达，继承可能赶不上首连。由服务、计划任务或其他独立进程启动的助手也应直接配置路径。 [进程事件](NPP.Routing/Native/Redirector/ProcessEvents.cpp)

## 升级与迁移

### 本次发布的首次启动

每次启动读取主配置或恢复备份时，`SettingsStore` 都通过 `SettingsUpgrade.Read` 解析文件。旧版扁平设置、路径清单和当前规则在这里统一为 `AppSettings` 和 `ApplicationRules`。同一组的新规则优先，其他组的旧路径仍然可以独立读取。

安装包含这次升级的版本后，首次启动完成应用发现，再通过 `SettingsStore.TryUpgradeAsync` 执行待处理的转换，随后清理失效路径并启动自动分流。每份用户配置独立记录进度。全新配置直接使用当前数据版本。

- 整组勾选的自动发现应用需要能唯一确认应用身份和专用根目录。即便保存的旧子目录已被清理，也能把对应的安装根目录转换成目录规则。目录外单独加入的 EXE 保留精确路径。
- 用户选择的完整文件夹，以及手动主程序勾选的分流目录，转为目录规则。手动主程序继续按完整路径保留。
- 固定清单、单个 EXE、身份或目录归属不明的组沿用原有精确路径。

新规则和顶层的 `dataVersion: 1` 一起原子写入，原配置备份到 `settings.json.bak`。写盘失败时，本次保留原规则并记录原因，下次启动重试。已成功升级的配置只检查版本号，直接读取新规则。使用过早期开发版的配置若含有 `routing.directoryRulesMigrated: true`，按已完成第 1 步处理。 [升级代码](NPP/Configuration/SettingsUpgrade.cs) · [原子保存](NPP/Configuration/SettingsStore.cs)

### 后续维护

用户数据升级集中在 `NPP/Configuration/SettingsUpgrade.cs`。顶层 `schemaVersion` 表示 JSON 格式版本，`dataVersion` 表示已完成的数据转换。旧字段的解释放在 `Read` 及其调用的方法中。需要持久化的新步骤递增 `CurrentDataVersion`，在 `Apply` 中按版本顺序转换副本，在 `Publish` 中同步成功保存的改动。业务层只消费当前规则。应用识别、文件名核对与目录边界由 [应用选择逻辑](NPP/Models/ApplicationSelection.cs) 统一维护。

下一发布版可以在升级文件内移除第 1 步的目录转换和临时标记兼容处理，保留版本号、通用入口和旧配置读取逻辑。跳过迁移版的用户仍能按原来的精确 EXE 清单分流。应用自身更新后更换目录的处理会持续生效。

### 安装根目录整体变化

初始化或刷新发现旧安装目录已被替换时，先用保存的应用标识寻找唯一且一致的新条目，再核对主 EXE 文件名。若旧配置只保存了文件路径，则从旧安装目录内的路径末尾取文件名，与当前应用声明的主 EXE 核对。旧文件已删除时，仍可对路径字符串进行核对。缺少应用身份的早期配置还要求候选目录位于同一父目录、目录名的版本结构相符且候选唯一。

迁移时替换应用根目录和其内部的相对路径，保留外部的专用目录与精确文件。旧相对路径失效时，只在新安装目录内寻找唯一同名 EXE。分流运行期间，NPP 定期检查已选应用的安装根目录。确认根目录消失时重新发现应用，并热替换能确认归属的新目录规则。旧目录仍存在但启动入口已变时，可以点 **刷新** 重新发现。发现结果有歧义时放弃自动搬迁。同一根目录内新增子目录直接由现有规则覆盖。 [目录迁移](NPP/ViewModels/MainViewModel.ApplicationRelocation.cs) · [1.2.0 发布说明](.github/release-notes/1.2.0.md) · [1.2.1 发布说明](.github/release-notes/1.2.1.md)

## 故障案例

### GitHub Desktop

HTTPS 克隆连接 `github.com:443` 超时。桌面和开始菜单的快捷方式指向安装根目录下的 `GitHubDesktop.exe`。同一个应用组中，当时保存的 Git 辅助程序和实际联网程序分别为以下两条路径。

```text
%LOCALAPPDATA%\GitHubDesktop\app-3.7.1\resources\app\git\ucrt64\bin\git-remote-https.exe
%LOCALAPPDATA%\GitHubDesktop\app-3.7.2\resources\app\git\ucrt64\bin\git-remote-https.exe
```

当时使用 Desktop 自带的 Git 显式经本机 `127.0.0.1:10808` 访问 GitHub，成功读取公开仓库的提交，目标仓库返回认证响应。后续复查，同一应用组已包含 `app-3.7.2` 和 `app-4.0.0` 下的助手路径。故障发生时的子进程开关和目标仓库完成克隆的结果未记录。

当前处理方式是将 `%LOCALAPPDATA%\GitHubDesktop` 识别为应用专用根目录。沙盒关闭子进程代理后，在已分流的目录下创建新子目录，助手首次连接经 SOCKS5 转发，独立安装和相邻目录中的同名程序保持直连。 [沙盒验收](Tests/SandboxChecks/LiveRuleChecks.cs) · [GitHub Desktop 代理说明](https://github.com/desktop/desktop/blob/development/docs/technical/proxies.md)

### Codex

据此前处理记录，Codex 更新时更换安装目录，原规则指向旧位置，NPP 无法按旧路径恢复勾选。当时增加了应用目录迁移和主 EXE 文件名核对。NPP 唯一定位更新后的应用后，将它声明的 EXE 文件名与上一次保存的路径末尾比较，符合条件时自动更新路径和勾选。

本次用模拟应用复测了旧目录消失、主 EXE 从 `previous\Codex.exe` 移至 `current\codex.exe` 的情形。回归检查分别验证原有精确路径恢复和转换为新目录规则后的自动分流。原电脑的实际联网 EXE 全路径、子进程开关、连接错误及处理后的联网结果仍待原始日志核实。 [文件名核对和案例注释](NPP/Models/ApplicationSelection.cs) · [交互验收](Tests/InteractionChecks/Program.cs)

## 后续漏分流记录

复现时先抓取实际连接所用的进程路径。每次新增案例时记录以下信息，复测使用新连接。

| 项目 | 记录内容 |
| --- | --- |
| 环境 | 日期、NPP 和应用版本、安装来源、启动方式 |
| 进程 | 实际联网 EXE 完整路径、PID、父进程和创建时间 |
| 分流范围 | 当时生效的应用组、目录、精确路径、子进程和相关网络选项 |
| 连接结果 | 目标、协议、命中来源、SOCKS5 结果及应用报错 |
| 处理与复测 | 调整内容、新连接的命中来源和业务结果、范围外同名程序的对照结果 |
