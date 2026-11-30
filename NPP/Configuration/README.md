# 当前设置与数据

主程序只读写 `AppSettings`，分流部分为 `NPP.Routing.RoutingPreferences`，节点部分为 `NPP.Nodes.NodePreferences`。设置格式带有 `schemaVersion`，按特性分组：

```json
{
  "schemaVersion": 1,
  "runAtStartup": true,
  "routing": {
    "autoStart": true,
    "proxyHost": "127.0.0.1",
    "proxyPort": "10808",
    "useLocalhost": true,
    "advanced": {
      "enableUdp": true,
      "includeChildProcesses": false,
      "bypassLan": true,
      "dnsServer": "1.1.1.1:53"
    },
    "applicationDirectories": [],
    "processGroups": {}
  },
  "nodes": { "autoStart": true }
}
```

普通安装和直接运行使用 `%LOCALAPPDATA%\NPP\`。Velopack 便携版使用 `.portable` 标记所在的目录，与安装版数据隔离。v2rayN 的节点、订阅和配置仍保存在该数据目录下的 `clients/v2rayN/guiConfigs/`。

首次启动时，`ApplicationData` 只复制旧位置的设置、日志和客户端数据，已有新文件不会被覆盖；成功后写入一次性导入标记。`SettingsUpgrade` 通过 JSON 字段读取旧扁平设置，不实例化旧配置类型。原内容保存在 `data/settings.pre-v1.json`，转换后立即写成当前格式。旧路径名和字段名仅用于这次导入，不作为运行时模型或备用模式。

普通保存使用临时文件和原子替换，并生成 `settings.json.bak`。损坏的主文件可从有效备份恢复；未知的更高格式版本会报错并保留原文件，不进行降级覆盖。

读取与写入错误分别处理：转换或恢复时写入失败不会回退到旧备份，也不会替换当前内存设置；新结构缺少格式标记时不会被当成旧配置覆盖。自启设置失败回滚依据最近实际落盘的快照。数据复制在启动后台任务中执行，异常进入统一启动日志流程。
