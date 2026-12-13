# 当前设置与数据

主程序只读写 `AppSettings`，分流部分为 `NPP.Routing.RoutingPreferences`，节点部分为 `NPP.Nodes.NodePreferences`。设置格式带有 `schemaVersion`，按特性分组：

```json
{
  "schemaVersion": 1,
  "dataVersion": 1,
  "runAtStartup": true,
  "exitWhenClosed": true,
  "routing": {
    "autoStart": true,
    "proxyHost": "127.0.0.1",
    "proxyPort": "10808",
    "advanced": {
      "enableUdp": true,
      "includeChildProcesses": true,
      "bypassLan": true,
      "dnsServer": "1.1.1.1:53"
    },
    "applicationDirectories": [],
    "applicationRules": {},
    "manualApplicationTargets": {}
  },
  "nodes": { "startWithNpp": false }
}
```

MSIX 安装版把设置、日志、崩溃报告和 v2rayN 客户端数据写入当前用户的包 `LocalState`。同包更新保留这些数据，正常卸载由 Windows 一起移除包数据和清单注册的登录启动项。在「设置 → 通用 → 用户数据」可打开实际目录。`.appinstaller` 安装源的更新检查由 Windows 应用安装程序执行。

从旧 MSI 迁移时，先在旧版中关闭「开机自启动」并完全退出。MSIX 版首次启动会从旧的 `%LOCALAPPDATA%\NPP\` 复制 `data/settings.json`、备份和 v2rayN 的 `guiConfigs`、`guiBackups` 目录。确认应用规则、节点和订阅已迁入后，可通过原 MSI 卸载程序清理旧版及其数据。开发版直接运行时沿用旧数据目录，带 `.portable` 标记的便携目录使用独立数据。

`routing.advanced.includeChildProcesses` 默认 `true`，同时代理所选程序启动的所有层级子进程，包括 git、Python、下载工具等，代理范围可能超出预期。可在“应用分流 → 分流设置 → 代理全部子进程”关闭；已有配置中保存的开关值保持不变。

`routing.manualApplicationTargets` 保存手动添加的文件夹和 EXE。`routing.applicationRules` 按应用组保存多个目录和精确文件。每次读取由 `SettingsUpgrade.Read` 把旧的 `routing.processGroups` 转为统一规则，同一组以新规则为准。升级成功后只写 `applicationRules`。旧版逐个手选的 EXE 按原范围分流。取消勾选会保留手动条目。

`routing.selectedApplicationIdentities` 和 `routing.selectedApplicationExecutableNames` 保存已勾选的已安装应用的发现标识和已识别的主 EXE 文件名。应用升级后更换目录时，NPP 先寻找唯一匹配的应用，再确认主 EXE 同名，之后用原有 EXE 清单恢复勾选。旧配置可用原清单中的 EXE 核对当前识别到的主 EXE。手动添加的路径按所选位置保存。

首次启动在应用发现后、清理旧路径和自动分流前转换可确认的目录规则。数据升级由 [SettingsUpgrade.cs](SettingsUpgrade.cs) 按 `dataVersion` 顺序执行，`SettingsStore` 将数据和版本号一起原子保存。转换失败时按原规则运行，下次重试。新配置直接从当前数据版本开始。运行中刷新可更新已确认搬迁的目录规则，并清理失效的未勾选手动条目。原目录内更新时由目录规则直接匹配新进程。详见 [应用识别与分流规则](../../APPLICATION_ROUTING.md)。

首次启动时，`ApplicationData` 只复制旧位置的设置和客户端数据，已有新文件不会被覆盖；成功后写入一次性导入标记。`SettingsUpgrade` 通过 JSON 字段读取旧扁平设置，不实例化旧配置类型。原内容保存在 `data/settings.pre-v1.json`，转换后立即写成当前格式。旧路径名和字段名仅用于这次导入，不作为运行时模型或备用模式。

NPP 每次启动会清理当前数据目录 `logging/` 中上次运行和旧版按日期保存的 NPP 日志。常规事件、代理访问、警告和错误写入本次运行的日志文件，按大小滚动，最多保留两个约 5 MiB 的文件。日志页默认显示真实转发时观察到的应用与目标，HTTP Host、TLS SNI 和明文 DNS 可提供域名，其它连接显示 IP 和端口。短时间内重复的目标会合并，日志省略请求路径、请求正文和响应正文。规则匹配明细在内存中保留近期记录。

崩溃报告单独写入当前数据目录的 `crash/`，可通过 **日志 → 日志文件 → 打开崩溃日志目录** 查看。WinUI 和 .NET 异常报告包含发生时间、NPP 版本、进程号和异常堆栈。下次启动时，NPP 会尝试补录 Windows 最近 7 天为同一可执行文件路径记录的应用崩溃，包含故障模块和异常代码。每个进程实例保留一份报告，普通日志的启动清理不会删除它。

普通保存使用临时文件和原子替换，并生成 `settings.json.bak`。损坏的主文件可从有效备份恢复；未知的更高格式版本会报错并保留原文件，不进行降级覆盖。

`exitWhenClosed` 默认 `true`：分流停止时关闭窗口直接退出，分流启动中、运行中或停止中则最小化到托盘；关闭此选项后始终最小化到托盘。旧版的 `exitWhenRoutingStopped` 条件选项会在读取时与旧关闭设置合并，随后不再写入。正常退出仍会保存设置并清理分流和客户端资源。

节点页始终显示，客户端按标签页组织。点击启动按钮后，NPP 从内置资源准备客户端，或复用用户数据目录里完整的同版本及更新版本。`nodes.startWithNpp` 默认 `false`，由用户显式选择是否随 NPP 启动客户端。客户端基准版本随 NPP 发布维护，停止进程会保留客户端和节点数据，分流设置保持独立。

在 **设置 → 通用 → 用户数据** 可打开当前数据根目录。v2rayN 程序文件和本地安装暂存目录在其中的 `clients` 下。清理前先退出 NPP，删除整个 `v2rayN` 文件夹也会删除其中 `guiConfigs` 的节点和订阅。

旧版 `routing.useLocalhost` 在读取时一次性转换为实际代理地址，随后清除并不再写入。首页地址输入不再受此选项限制，保存其他分流设置也不会重置已填写的代理地址。

数据复制在启动后台任务中执行，异常进入启动日志。MSIX 首次启动时依据导入的登录启动偏好初始化包启动项，以后设置页直接读取 Windows 记录的状态。用户或系统策略禁用的启动项遵循 Windows 的限制。启用「开机自启动」后，Windows 会在登录时请求启动 NPP。在默认 UAC 设置下，需要确认管理员提示才能继续。取消或让提示超时会跳过本次启动。
