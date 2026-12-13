# 全局测试目录

所有测试代码和测试结果统一放在本目录下：

- `ConnectivityChecks/`：SOCKS5 握手、经代理访问 HTTP、重试、超时和取消行为的本地模拟检查。
- `NodeChecks/`：节点客户端离线安装、内置资源校验、用户配置保留和失败回滚检查。
- `ModernizationChecks/`：当前设置结构导入、备份恢复、便携隔离、分流生命周期、进程规则和真实 C++ 配置 ABI 检查。
- `InteractionChecks/`：在真实 WinUI 调度线程上检查客户端嵌入窗口，并用模拟发现与分流后端检查统一应用列表、文件精确匹配、目录递归、旧规则保留、运行中浏览和编辑锁定。测试使用临时配置和模拟分流后端。
- `SandboxChecks/`：仅在 Windows Sandbox 中加载真实驱动，以本地 SOCKS5 和独立测试进程验证透明分流隔离、IPv4/IPv6、TCP/UDP/DNS、子进程、故障恢复和系统网络设置保持不变。运行方式见该目录说明。
- `BuildChecks/`：从仓库 XML 读取版本、跨电脑复现构建编号、版本覆盖、构建与清理互斥和最新版启动器检查。
- `InstallerChecks/`：验证 MSI 的 x64 架构、Windows Installer 基础界面、升级标识和随包文件。可选 MSIX 的包检查仍可用 `Run.ps1`。
- `results/`：测试日志、报告和诊断输出，由运行检查时生成，不提交到 Git。
- `bin/`、`obj/`：编译产物，不提交到 Git。

在仓库根目录运行：

```powershell
.\Tests\BuildChecks\Run.ps1
.\Tests\InstallerChecks\Verify-Msi.ps1 -PackagePath <生成的MSI>
dotnet run --project Tests\ConnectivityChecks\ConnectivityChecks.csproj -c Release
dotnet run --project Tests\NodeChecks\NodeChecks.csproj -c Release
dotnet run --project Tests\ModernizationChecks\ModernizationChecks.csproj -c Release
dotnet run --project Tests\InteractionChecks\InteractionChecks.csproj -c Debug -p:Platform=x64
```

这些检查无需真实代理节点。ModernizationChecks 需要先通过解决方案或 `scripts/build.ps1` 构建原生 Redirector；它只调用规则配置 ABI，不注册驱动、不启用流量拦截。测试数据均放在 `Tests/results/`，不会读取实际用户设置。如需保存控制台输出，将日志写入该目录。

InteractionChecks 需要 Windows，使用独立的调度队列，运行后自动退出，结果写入 `Tests/results/interaction-checks.log`。

在仓库根目录的 Visual Studio x64 开发者 PowerShell 中可单独运行原生规则检查。它用模拟的 PID 和创建时间验证进程退出、PID 复用、继承失效及路径优先级。

```powershell
New-Item -ItemType Directory -Path Tests\results -Force | Out-Null
cl.exe /nologo /EHsc /std:c++20 /MT /W4 /INPP.Routing\Native\Redirector /INPP.Routing\Native\Redirector\include Tests\ModernizationChecks\ProcessRulesChecks.cpp /Fo:Tests\results\ProcessRulesChecks.obj /Fe:Tests\results\ProcessRulesChecks.exe
.\Tests\results\ProcessRulesChecks.exe
```
后续测试按功能增加子目录，不在仓库根目录新增 `TestResults` 等平级目录，也不把验证程序放进 `dist/`。

以往临时验证的程序、日志和诊断文件已移到 `.old/TestResults/`，仅供历史参考。
