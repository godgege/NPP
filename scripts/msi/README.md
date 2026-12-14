# NPP 的 MSI 安装包

## 为什么使用 MSI

MSIX 的常规安装要求签名证书受到目标电脑信任。缺少受信任的证书时，用户需要额外导入并信任开发证书，或通过 PowerShell 按开发流程部署。为了简化普通用户的安装和更新，NPP 改用 Windows Installer 的 MSI 安装包。

安装和覆盖升级使用 Windows Installer 的默认基础界面，完成后由用户打开 NPP。唯一的自定义行为是主动完整卸载时清理当前用户的数据和登录启动项。覆盖升级会保留这些内容。

## 打包与卸载

[build.ps1](../build.ps1) 发布主程序、编译 [卸载清理 DLL](UninstallCleanup.vcxproj)，并把发布目录、输出目录、文件版本和 DLL 路径传给 [pack.ps1](pack.ps1)。打包脚本创建 MSI 数据库，嵌入程序文件和清理 DLL，并登记卸载动作。

卸载时，Windows Installer 根据 MSI 里的规则直接调用 [RemoveNppUserData](UninstallCleanup.cpp)。清理由 DLL 通过 Windows API 执行，即使 NPP 主程序已经退出也能完成。

## 主程序约定与复用

主程序通过 Windows Installer API 查询与打包脚本一致的 `NPP.exe` 组件标识，用于识别 MSI 安装和启用登录自启动设置。卸载 DLL 按 NPP 的数据目录、可执行文件路径和登录任务名称清理。

打包脚本和卸载钩子的组织方式可以用于其他项目。迁移时要指定新项目的产品名称、安装目录、入口程序、升级标识和组件标识，并按新项目的数据目录和启动项调整卸载清理规则。
