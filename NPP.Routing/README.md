# 应用分流

本模块负责按进程匹配规则，将选中应用的 TCP、UDP 和进程自身 DNS 流量转发到配置的 SOCKS5 入口，也提供连通性检测和流量统计能力。入口可以来自内置节点客户端或外部 SOCKS5 服务。

- `NPP.Routing.csproj`：托管逻辑，输出 `NPP.Routing.dll`。
- `ProcessRouter`：请求校验、串行启停、启动失败清理和停止状态。
- `RoutingPreferences`、`RoutingOptions`：当前分流设置，不包含模式、协议服务器或 TUN 配置。
- `NativeProcessRedirector`、`Interop/`：当前进程重定向后端及原生 ABI。
- `Connectivity/`：不依赖界面的 SOCKS5 连通性检测。
- `Native/Redirector/`：流量重定向 C++ 工程；`static/` 内集中放置配套的 `nfapi.dll` 和 `nfdriver.sys`。

主界面的显示、按钮状态和交互由 `NPP/` 负责。原生工程由解决方案或 `scripts/build.ps1` 按 Debug/Release 配置构建，其依赖和资源复制归本工程管理。分发文件包含 `Redirector.bin`、`nfapi.dll`、`bin/nfdriver.sys` 和 `NPP.DriverHost.exe`。

开启分流时，守护程序为当前会话创建专有的按需内核服务 `NppRoutingFilter`，映像直接指向本程序目录的驱动。MSIX 通过清单声明按需守护服务，未打包运行时直接启动同权限的守护进程。守护程序监视客户端进程、通信管道和服务停止通知，在客户端关闭、启动失败或被终止时请求停止和删除私有驱动服务。新的分流会话不向系统驱动目录拷贝文件，也不创建防火墙规则。旧版本或第三方软件留下的 `netfilter2` 属于独立系统组件，NPP 不会删除它。

托管工程与 Nodes 一样使用 SDK 默认的 `bin/平台/配置/框架/` 输出布局；程序集名称、产品名和版本从工程属性生成。

守护程序在停止时通知应用释放已开始，在后台等待内核卸载结束；下一次启动会等上一次清理完成。若守护程序自身也被强制终止，下次启动只回收能够通过服务类型、显示名和映像路径核实为本安装所有的孤立项。

本工程只使用 `NPP.Routing.*` 命名空间。已替代的模式体系、协议服务器、TUN/抓包实现、旧配置模型及资源已归档到 `.old/NPP.Routing/`，不参与当前构建。设置的一次性导入由 `NPP/Configuration/` 负责。
