# v2rayN 客户端资源

此目录集中管理 v2rayN 的集成实现和资源：

- `v2rayN.package.json`：内置 v2rayN 的版本、下载地址、SHA256 和源码信息。
- `v2rayN.LICENSE`：内置 v2rayN 的 GPLv3 许可证。
- `client/`：由准备脚本生成的官方绿色版资源，不提交到 Git。
- `prepare.ps1`：下载或导入官方绿色包，并按元信息校验完整性。

在仓库根目录运行 `./NPP.Nodes/V2rayN/prepare.ps1`，也可用 `-ArchivePath` 指定已下载的官方 ZIP；脚本会校验固定版本的 SHA256。
构建时资源会复制到 `clients/v2rayN/`，运行时使用 NPP 用户数据目录中的独立副本。不要直接运行这里的资源副本。

上游：<https://github.com/2dust/v2rayN>。

流量拦截驱动归属 `NPP.Routing/Native/Redirector/static/`。旧 Netch 的规则、语言包和其他资源已归档到 [`.old/Storage/`](../../.old/Storage/)，不参与当前 NPP 构建。
