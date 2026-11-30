# 应用分流

本模块负责按进程匹配规则，将选中应用的 TCP、UDP 和进程自身 DNS 流量转发到配置的 SOCKS5 入口，也提供连通性检测和流量统计能力。入口可以来自内置节点客户端或外部 SOCKS5 服务。

- `NPP.Routing.csproj`：托管逻辑，输出 `NPP.Routing.dll`。
- `ProcessRouter`：请求校验、串行启停、启动失败清理和停止状态。
- `RoutingPreferences`、`RoutingOptions`：当前分流设置，不包含模式、协议服务器或 TUN 配置。
- `NativeProcessRedirector`、`Interop/`：当前进程重定向后端及原生 ABI。
- `Connectivity/`：不依赖界面的 SOCKS5 连通性检测。
- `Native/Redirector/`：流量重定向 C++ 工程；`static/` 内集中放置配套的 `nfapi.dll` 和 `nfdriver.sys`。

主界面的显示、按钮状态和交互由 `NPP/` 负责。原生工程由解决方案或 `scripts/build.ps1` 按 Debug/Release 配置构建，其依赖和资源复制归本工程管理。分发文件为 `Redirector.bin`、`nfapi.dll` 和 `bin/nfdriver.sys`。

托管工程与 Nodes 一样使用 SDK 默认的 `bin/平台/配置/框架/` 输出布局；程序集名称、产品名和版本从工程属性生成。

启动先解析代理地址，再准备系统状态。驱动安装同时检查文件与服务注册状态，文件存在但注册缺失的失败安装也可以重试修复。

本工程只使用 `NPP.Routing.*` 命名空间。已替代的模式体系、协议服务器、TUN/抓包实现、旧配置模型及资源已归档到 `.old/NPP.Routing/`，不参与当前构建。设置的一次性导入由 `NPP/Configuration/` 负责。
