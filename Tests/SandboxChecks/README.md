# 真实驱动沙盒检查

驱动夹具首先检查 Windows Sandbox 的 ContainerType，仅在来宾的 `WDAGUtilityAccount` 或 SYSTEM 会话中运行。检查使用 NPP 的真实分流后端及本地测试 SOCKS5、TCP、UDP、DNS 服务。测试夹具使用一套包含 `NPP.DriverHost.exe`、`Redirector.bin`、`nfapi.dll` 和 `bin/nfdriver.sys` 的完整本地构建。

`ExerciseDriverLifetime.ps1 -ApplicationDirectory <本地构建目录> -Fixture <NPP.Sandbox.Checks.exe> -Results <新目录>` 在驱动初始化过程中和实际分流运行时分别强制终止测试进程，检查私有服务与注册表键的回收，并比较原有 `netfilter2` 配置和系统驱动文件。

`audit <NPP程序目录> <结果目录>` 启动多个独立可执行进程，验证选择与未选择进程的直连/代理隔离、IPv4/IPv6、进程自身 DNS、子进程开关及多级后代、LAN 与回环绕过、UDP 关闭、半关闭、大数据和并发传输、代理不可用、停止取消与重启。启停期间比较系统代理、网卡 DNS 和 IPv4 路由表，结果逐项写入 `native-checks.json`，并保留 SOCKS 请求记录和每次停止的耗时。

驱动停止本身存在固定清理等待，取消检查同时记录空闲和挂起连接时的耗时，判断挂起 I/O 是否额外拖延停止；不通过修改 Windows 默认连接超时来缩短测试。

`serve <结果目录>` 仅启动本地测试服务，写入 `ready.json`（SOCKS5 入口、直连服务地址和端口）与 `observations.json`，供真实 NPP 界面联调。创建该结果目录下的 `stop` 文件即可停止服务。此模式不启用拦截驱动。

`proxy-only <结果目录>` 仅启动回环地址的 SOCKS5 测试服务，适合界面联调，避免为直连对照服务监听外部网卡。`FinishUiAcceptance.ps1` 在正常退出 NPP 后恢复验收前备份的配置、停止该测试服务，并重新打开指定构建；应用仍运行时会拒绝覆盖设置。

`ExerciseTrafficTelemetry.ps1 -SharedDirectory <共享目录>` 使用目录中 `NPP/` 的自包含应用和 `Fixture/` 的单文件测试程序，在沙盒的独立便携配置中验证 HTTP、TLS、UDP、DNS 流量、磁盘日志、默认日志页、56 高度的应用行和实测入站速率。结果写入共享目录的 `ui/`。

`ExerciseLiveApplicationRules.ps1 -SharedDirectory <共享目录>` 使用同样的目录结构，构造旧子目录已删除的应用组，验证首次启动转换和自动分流。运行中注册另一个测试应用并勾选，关闭子进程代理后测试新增子目录里的首条连接，再验证安装根目录迁移和第二次启动。结果写入共享目录的 `live-ui/`。原生 `audit` 覆盖目录边界、嵌套目录、精确路径优先级、热更新回滚、流量归属，以及启动前后创建的子进程在父进程退出后继续分流。

宿主机可用 `wsb.exe list`、`wsb.exe share` 和 `wsb.exe exec` 管理测试，无需重启当前沙盒。建议只读共享本目录，将专用的 `Tests/results/` 子目录作为可写结果共享；发布输出放在本目录下的 `bin/publish/`，不向 `dist/` 添加验证程序。

```powershell
dotnet publish Tests/SandboxChecks/SandboxChecks.csproj -c Release -r win-x64 --self-contained true -o Tests/SandboxChecks/bin/publish
```

`CollectEnvironment.ps1` 可在沙盒内采集系统代理、WinHTTP、路由、DNS、客户端进程和驱动状态，用于界面操作前后的对照。这里不包含任何第三方真实节点配置。

`ExerciseNpp.ps1` 通过实际 NPP 程序验证自动加载规则、真实流量隔离、异常退出恢复和内置客户端 Job 清理，完成后恢复原始应用设置。`ExerciseInstaller.ps1 -PackagePath <开发MSIX> -CertificatePath <开发CER>` 仅在 Windows Sandbox 中运行。它打开开始菜单注册的应用，检查 LocalState，再从运行状态卸载，比较前后的驱动、服务、文件、持久防火墙规则、计划任务和旧版数据目录。传入 `-UpgradePackagePath` 和 `-UpgradeCertificatePath` 可测试升级保留节点配置。`-ExerciseRouting` 会在卸载前开启真实分流，配合 `-ProbePath <NPP.Sandbox.Checks.exe>` 检查选定进程的 TCP/UDP 流量。`-ExerciseNodes` 验证内置客户端随包退出。测试会移除自己临时信任的证书。

全局 IPv6 UDP/DNS 测试要求系统具备可用的 IPv6 源地址和路由。只有链路本地地址、没有 IPv6 默认路由的沙盒会在 Winsock 发送之前报告 `NetworkUnreachable`；这种环境下不能把该项记为转发通过，也不应为了测试修改全局路由。`ipv6 <NPP程序目录> <结果目录>` 可分别诊断连接式 UDP 和 SendTo 的错误及 SOCKS 请求记录。

安装包的 TCP/UDP 探针使用回环 SOCKS5 服务，并向测试专用地址发起连接。测试 UDP 需要沙盒具有可用 IPv4 路由，请保留默认网络；禁网沙盒可单独验证安装、数据迁移、登录启动和卸载。
