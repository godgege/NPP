# v2rayN 客户端资源

此目录集中管理 v2rayN 的集成实现和资源：

- `v2rayN.package.json`：v2rayN 的版本、下载地址、SHA256、必需组件和源码信息。
- `v2rayN.LICENSE`：v2rayN 的 GPLv3 许可证。
- `client/`：本地生成的官方绿色版资源缓存，打包时用作客户端文件的来源。
- `prepare.ps1`：打包时准备并校验官方绿色包。若已有完整资源，构建会复用它。可用 `scripts/build.ps1 -V2rayNArchivePath <官方 ZIP 路径>` 使用本地压缩包。

发布包将校验后的官方客户端、元信息和许可证复制到 `clients/v2rayN/`。用户点击“启动 v2rayN”后，从本地资源准备客户端，或复用用户数据目录中完整的同版本及更新版本。界面支持取消启动和失败重试。停止后保留客户端和用户数据，随 NPP 自动启动需要用户显式开启。

v2rayN 的基准版本由 NPP 发布维护。更新 `v2rayN.package.json` 并重新打包后，下次启动客户端时会从新包安装对应版本，已有完整的更新版本会继续复用。

上游：<https://github.com/2dust/v2rayN>。

流量拦截驱动归属 `NPP.Routing/Native/Redirector/static/`。旧 Netch 的规则、语言包和其他资源已归档到 [`.old/Storage/`](../../.old/Storage/)，不参与当前 NPP 构建。
