# 真实驱动沙盒检查

这些检查只允许在 Windows Sandbox 的 `WDAGUtilityAccount` 中运行；普通宿主机执行会在加载原生库和驱动之前直接退出。检查使用 NPP 的真实分流后端、指定构建里的 `Redirector.bin` / `nfapi.dll` / 驱动，以及本地测试 SOCKS5、TCP、UDP、DNS 服务，不需要实际代理节点或订阅，不开启系统代理或 TUN。

`audit <NPP程序目录> <结果目录>` 启动多个独立可执行进程，验证选择与未选择进程的直连/代理隔离、IPv4/IPv6、进程自身 DNS、子进程开关及多级后代、LAN 与回环绕过、UDP 关闭、半关闭、大数据和并发传输、代理不可用、停止取消与重启。启停期间比较系统代理、网卡 DNS 和 IPv4 路由表，结果逐项写入 `native-checks.json`，并保留 SOCKS 请求记录和每次停止的耗时。

驱动停止本身存在固定清理等待，取消检查同时记录空闲和挂起连接时的耗时，判断挂起 I/O 是否额外拖延停止；不通过修改 Windows 默认连接超时来缩短测试。

`serve <结果目录>` 仅启动本地测试服务，写入 `ready.json`（SOCKS5 入口、直连服务地址和端口）与 `observations.json`，供真实 NPP 界面联调。创建该结果目录下的 `stop` 文件即可停止服务。此模式不启用拦截驱动。

`proxy-only <结果目录>` 仅启动回环地址的 SOCKS5 测试服务，适合界面联调，避免为直连对照服务监听外部网卡。`FinishUiAcceptance.ps1` 在正常退出 NPP 后恢复验收前备份的配置、停止该测试服务，并重新打开指定构建；应用仍运行时会拒绝覆盖设置。

`ExerciseTrafficTelemetry.ps1 -SharedDirectory <共享目录>` 使用目录中 `NPP/` 的自包含应用和 `Fixture/` 的单文件测试程序，在沙盒的独立便携配置中验证 HTTP、TLS、UDP、DNS 流量、磁盘日志、默认日志页、56 高度的应用行和实测入站速率。结果写入共享目录的 `ui/`。

`ExerciseLiveApplicationRules.ps1 -SharedDirectory <共享目录>` 使用同样的目录结构，分流启动后注册一个测试应用，在 NPP 中刷新并勾选，通过真实 SOCKS5 请求验证规则立即生效、保存和再次启动。结果写入共享目录的 `live-ui/`。原生 `audit` 同时覆盖热更新期间的已有连接、新 TCP 和 UDP 流量、部分失败回滚和按规则的流量归属。

宿主机可用 `wsb.exe list`、`wsb.exe share` 和 `wsb.exe exec` 管理测试，无需重启当前沙盒。建议只读共享本目录，将专用的 `Tests/results/` 子目录作为可写结果共享；发布输出放在本目录下的 `bin/publish/`，不向 `dist/` 添加验证程序。

```powershell
dotnet publish Tests/SandboxChecks/SandboxChecks.csproj -c Release -r win-x64 --self-contained true -o Tests/SandboxChecks/bin/publish
```

`CollectEnvironment.ps1` 可在沙盒内采集系统代理、WinHTTP、路由、DNS、客户端进程和驱动状态，用于界面操作前后的对照。这里不包含任何第三方真实节点配置。

`ExerciseNpp.ps1` 通过实际 NPP 程序验证自动加载规则、真实流量隔离、异常退出恢复和内置客户端 Job 清理，完成后恢复原始应用设置。`ExerciseInstaller.ps1` 在没有既有安装、没有运行中 NPP 的沙盒中验证 MSI 安装、启动和单独卸载。指定 `-UpgradeMsiPath` 可验证覆盖升级保留测试配置、节点和缓存，最终卸载会清除这些测试数据。脚本会临时移开沙盒原有数据目录并在测试后恢复。每次测试使用新的结果目录。

全局 IPv6 UDP/DNS 测试要求系统具备可用的 IPv6 源地址和路由。只有链路本地地址、没有 IPv6 默认路由的沙盒会在 Winsock 发送之前报告 `NetworkUnreachable`；这种环境下不能把该项记为转发通过，也不应为了测试修改全局路由。`ipv6 <NPP程序目录> <结果目录>` 可分别诊断连接式 UDP 和 SendTo 的错误及 SOCKS 请求记录。
