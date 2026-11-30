# 全局测试目录

所有测试代码和测试结果统一放在本目录下：

- `ConnectivityChecks/`：SOCKS5 握手、经代理访问 HTTP、重试、超时和取消行为的本地模拟检查。
- `NodeChecks/`：节点客户端路径、更新包校验、用户配置保留、升级完成和失败回滚检查。
- `ModernizationChecks/`：当前设置结构导入、备份恢复、便携隔离、分流生命周期、进程规则和真实 C++ 配置 ABI 检查。
- `BuildChecks/`：构建编号递增、并发保护、CI 重跑标识、清理保留计数和沙盒版本解析检查。
- `results/`：测试日志、报告和诊断输出，由运行检查时生成，不提交到 Git。
- `bin/`、`obj/`：编译产物，不提交到 Git。

在仓库根目录运行：

```powershell
.\Tests\BuildChecks\Run.ps1
dotnet run --project Tests\ConnectivityChecks\ConnectivityChecks.csproj -c Release
dotnet run --project Tests\NodeChecks\NodeChecks.csproj -c Release
dotnet run --project Tests\ModernizationChecks\ModernizationChecks.csproj -c Release
```

这些检查无需真实代理节点。ModernizationChecks 需要先通过解决方案或 `scripts/build.ps1` 构建原生 Redirector；它只调用规则配置 ABI，不注册驱动、不启用流量拦截。测试数据均放在 `Tests/results/`，不会读取实际用户设置。如需保存控制台输出，将日志写入该目录。
后续测试按功能增加子目录，不在仓库根目录新增 `TestResults` 等平级目录，也不把验证程序放进 `dist/`。

以往临时验证的程序、日志和诊断文件已移到 `.old/TestResults/`，仅供历史参考。
