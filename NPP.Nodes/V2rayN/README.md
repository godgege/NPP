# v2rayN 客户端资源

此目录集中管理 v2rayN 的集成实现和资源：

- `v2rayN.package.json`：v2rayN 的版本、下载地址、SHA256、必需组件和源码信息。
- `v2rayN.LICENSE`：v2rayN 的 GPLv3 许可证。
- `client/`：开发工具生成的官方绿色版资源缓存，不提交到 Git、不随 NPP 分发。
- `prepare.ps1`：开发时下载或导入官方绿色包并校验完整性的工具，构建无需执行。

构建只将元信息和许可证复制到 `clients/v2rayN/`。用户点击“启动 v2rayN”后，按需异步下载，校验 SHA256、版本和组件后安装到 NPP 用户数据目录。打开标签页不会触发下载或启动。界面提供下载进度、取消及失败重试；停止后保留客户端和用户数据，可以再次启动，随 NPP 自动启动需要用户显式开启。

NPP 不独立检查 v2rayN 上游更新，也不显示外层更新入口。需要调整基准版本时随 NPP 发布修改 `v2rayN.package.json`，下次启动客户端时安装该固定版本；客户端自带的更新功能保留，用户已升级的较新客户端不会被覆盖为旧版。

上游：<https://github.com/2dust/v2rayN>。

流量拦截驱动归属 `NPP.Routing/Native/Redirector/static/`。旧 Netch 的规则、语言包和其他资源已归档到 [`.old/Storage/`](../../.old/Storage/)，不参与当前 NPP 构建。
