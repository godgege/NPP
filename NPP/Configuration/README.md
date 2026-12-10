# 当前设置与数据

主程序只读写 `AppSettings`，分流部分为 `NPP.Routing.RoutingPreferences`，节点部分为 `NPP.Nodes.NodePreferences`。设置格式带有 `schemaVersion`，按特性分组：

```json
{
  "schemaVersion": 1,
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
    "processGroups": {},
    "manualApplicationTargets": {}
  },
  "nodes": { "startWithNpp": false }
}
```

普通安装和直接运行使用 `%LOCALAPPDATA%\NPP\`。Velopack 便携版使用 `.portable` 标记所在的目录，与安装版数据隔离。v2rayN 的节点、订阅和配置仍保存在该数据目录下的 `clients/v2rayN/guiConfigs/`。

MSI 的默认机器安装目录为 64 位 `Program Files\NPP`，也可以显式指定安装目录。交互卸载时可勾选“保留用户数据”，保留发起卸载的 Windows 用户的整个 `%LOCALAPPDATA%\NPP\` 目录，包含设置、日志、客户端缓存、节点和订阅。默认不勾选。静默卸载可给 `msiexec /x` 加上 `NPP_KEEP_DATA=1`，覆盖升级自动保留这些数据。通过免安装目录直接运行的 NPP 与安装版共用这份用户数据。带 `.portable` 标记的便携版使用独立目录。

`routing.advanced.includeChildProcesses` 默认 `true`，同时代理所选程序启动的所有层级子进程，包括 git、Python、下载工具等，代理范围可能超出预期。可在“应用分流 → 分流设置 → 代理全部子进程”关闭；已有配置中保存的开关值保持不变。

`routing.manualApplicationTargets` 保存手动添加的文件夹和 EXE，`routing.processGroups` 保存勾选项对应的 EXE 清单。取消勾选会保留手动条目。旧版从目录逐个选中的 EXE 会作为固定清单保留，再次勾选时继续使用原有范围。

`routing.selectedApplicationIdentities` 和 `routing.selectedApplicationExecutableNames` 保存已勾选的已安装应用的发现标识和已识别的主 EXE 文件名。应用升级后更换目录时，NPP 先寻找唯一匹配的应用，再确认主 EXE 同名，之后用原有 EXE 清单恢复勾选。旧配置可用原清单中的 EXE 核对当前识别到的主 EXE。手动添加的路径按所选位置保存。

加载或刷新应用列表时，NPP 会先尝试迁移规则，再从自动发现的应用规则中清除确认已不存在的 EXE 路径。没有剩余路径的旧规则会连同应用标识一起清除。手动添加的文件和文件夹也会在确认路径已不存在时清理，旧目录规则里仍存在的手选 EXE 会保留。文件仍存在或访问结果无法确认时会保留记录。运行中刷新可清理未勾选的失效手动条目，已勾选的规则在停止后重新查找再处理。

首次启动时，`ApplicationData` 只复制旧位置的设置和客户端数据，已有新文件不会被覆盖；成功后写入一次性导入标记。`SettingsUpgrade` 通过 JSON 字段读取旧扁平设置，不实例化旧配置类型。原内容保存在 `data/settings.pre-v1.json`，转换后立即写成当前格式。旧路径名和字段名仅用于这次导入，不作为运行时模型或备用模式。

NPP 每次启动会清理当前数据目录 `logging/` 中上次运行和旧版按日期保存的 NPP 日志。常规事件、代理访问、警告和错误写入本次运行的日志文件，按大小滚动，最多保留两个约 5 MiB 的文件。日志页默认显示真实转发时观察到的应用与目标，HTTP Host、TLS SNI 和明文 DNS 可提供域名，其它连接显示 IP 和端口。短时间内重复的目标会合并，日志省略请求路径、请求正文和响应正文。规则匹配明细在内存中保留近期记录。

崩溃报告单独写入当前数据目录的 `crash/`，可通过 **日志 → 日志文件 → 打开崩溃日志目录** 查看。WinUI 和 .NET 异常报告包含发生时间、NPP 版本、进程号和异常堆栈。下次启动时，NPP 会尝试补录 Windows 最近 7 天为同一可执行文件路径记录的应用崩溃，包含故障模块和异常代码。每个进程实例保留一份报告，普通日志的启动清理不会删除它。

普通保存使用临时文件和原子替换，并生成 `settings.json.bak`。损坏的主文件可从有效备份恢复；未知的更高格式版本会报错并保留原文件，不进行降级覆盖。

`exitWhenClosed` 默认 `true`：分流停止时关闭窗口直接退出，分流启动中、运行中或停止中则最小化到托盘；关闭此选项后始终最小化到托盘。旧版的 `exitWhenRoutingStopped` 条件选项会在读取时与旧关闭设置合并，随后不再写入。正常退出仍会保存设置并清理分流和客户端资源。

节点页始终显示，客户端按标签页组织。点击启动按钮后，NPP 从内置资源准备客户端，或复用用户数据目录里完整的同版本及更新版本。`nodes.startWithNpp` 默认 `false`，由用户显式选择是否随 NPP 启动客户端。客户端基准版本随 NPP 发布维护，停止进程会保留客户端和节点数据，分流设置保持独立。

在 **设置 → 通用 → 用户数据** 可打开当前数据根目录。v2rayN 程序文件和本地安装暂存目录在其中的 `clients` 下。清理前先退出 NPP，删除整个 `v2rayN` 文件夹也会删除其中 `guiConfigs` 的节点和订阅。

旧版 `routing.useLocalhost` 在读取时一次性转换为实际代理地址，随后清除并不再写入。首页地址输入不再受此选项限制，保存其他分流设置也不会重置已填写的代理地址。

读取与写入错误分别处理：转换或恢复时写入失败不会回退到旧备份，也不会替换当前内存设置；新结构缺少格式标记时不会被当成旧配置覆盖。自启设置失败回滚依据最近实际落盘的快照。数据复制在启动后台任务中执行，异常进入统一启动日志流程。
