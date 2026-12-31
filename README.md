# CampusRelay Client

CampusRelay 教室端客户端（Windows）。最新发布：**v1.2.3**（[GitHub Releases](https://github.com/CampusRelay/CampusRelayClient/releases)）。

[![Client CI](https://github.com/CampusRelay/CampusRelayClient/actions/workflows/client-ci.yml/badge.svg)](https://github.com/CampusRelay/CampusRelayClient/actions/workflows/client-ci.yml)

CampusRelay 把学校管理员在管理端发送的通知送到教室屏幕。客户端基于 **.NET 8 + WPF**，提供 Windows x64 自包含文件夹版发布包，教室电脑无需安装 .NET。

- 下载中心：<https://download.orlyn.top>
- 使用文档：<https://docs.orlyn.top>
- 管理端：<https://cr.orlyn.top>

## 代码签名与隐私

- [代码签名政策（Code signing policy）](CODE_SIGNING.md)
- [隐私政策（Privacy Policy）](PRIVACY.md)

Free code signing provided by SignPath.io, certificate by SignPath Foundation.

CampusRelay Client 正在申请 SignPath Foundation 提供的免费开源代码签名；获批后，Windows 发布文件将由 SignPath.io 签名，Windows 可能显示 SignPath Foundation 为发布者。

## 主要功能

- **消息接收**：连接成功后通过 WebSocket 接收 `new_message`，并每 15 秒补拉待投递消息；拉取后回传送达确认（ACK），支持重要/紧急通知的「确认收到」。
- **分级通知**：普通通知为屏幕顶部横幅，重要/紧急通知为全屏大卡片；支持提示音与音量、普通/重要紧急通知透明度分别设置（60%–95%）、消息发送人名称。
- **通知过渡动效**：入场的缩放回弹、纵向滑入与标题/正文错峰淡入，关闭时反向退出；可在设置页关闭（「通知过渡动效」）。
- **通知测试**：自定义通知等级、标题和内容，在本机预览（固定 3 秒，不提交服务器），使用与正式通知相同的动效与 CampusRelay 品牌。
- **消息记录**：收到的消息保存在本地，「消息记录」页可回看；「设备信息」页显示设备 ID、序列号、学校、班级和版本。
- **系统托盘与开机启动**：关闭主窗口后隐藏到系统托盘并保持连接；可设置登录 Windows 后自动启动。
- **自动更新**：启动时及设置页「客户端更新」会检查 GitHub Releases 最新版本；下载时在本站直链、GitHub 官方与多个镜像之间测速择优、失败切换，下载完成后退出、覆盖程序目录并重启。
- **诊断日志**：按年-月目录、按天写入本地日志；连接、配置提交和定时任务自动上报最近日志，也可手动上传，管理员可在网页「诊断日志」查看。

## 连接与教室绑定

首次使用在「设置 → 连接与教室绑定」填写服务器地址、**一次性设备安装码**和班级名称，点击「连接并绑定」：

1. 客户端调用 `POST /devices/provision`，提交 `{enrollment_code, class_name}`。
2. 服务器校验安装码、绑定班级并返回 `device_secret`；客户端把 DeviceId、SerialNumber、DeviceSecret 保存到本机配置。
3. 之后启动时直接使用已保存的 `device_secret` 自动连接，**不需要再次输入安装码**。升级/覆盖客户端程序文件不会改写本机配置。

安装码规则：**6 位字母数字混合**，至少包含一个字母和一个数字；不区分大小写，网页端大写显示；15 分钟内有效且只能使用一次。学校管理员和有效学校成员都可以在网页端生成安装码，但设备列表、绑定/解绑、删除和诊断仍仅学校管理员可用。

### 更换班级与重新绑定

- 已连接设备修改班级名称后点击「更新班级绑定」。同一设备重复提交当前班级会显示「该设备已是『原班级』班，无需重复绑定」，不会误报占用；改绑到其他已占用班级返回 409。
- 设备在后台被删除/停用、或接口返回 401 时，设置页会提示「设备身份已失效」，点击 **「重新绑定设备」** 可清除本机旧身份并重新输入安装码。
- 更改服务器地址时客户端会清除旧学校身份，避免把旧学校密钥用于新学校。
- 点击「断开」前会弹出确认框；断开不会清除设备身份。

### 超时处理

- 连接服务器 15 秒仍未上线：卡片显示「连接服务器超时（15 秒），正在自动重试…请检查网络或服务器地址。」；WebSocket 单次连接也有 15 秒超时。
- **首次注册/绑定请求**超时：自动清空安装码输入并切换到「重新绑定设备」，要求重新生成并输入新的 6 位安装码。
- 已有 `device_secret` 的已授权设备重连超时：**只提示并自动重试，不清除身份，也不需要重新输入安装码**。
- 重连退避为 1、2、4…最多 30 秒；心跳间隔 25 秒。

## 依赖的后端接口

除 `POST /devices/provision` 外，所有设备接口都需要请求头 `Authorization: Bearer <device_secret>`，WebSocket 握手同样携带该头。

| 用途 | 接口 |
| :--- | :--- |
| 一次性安装码注册并绑定班级 | `POST /devices/provision`（无需设备密钥） |
| 读取 / 更新班级配置 | `GET/PUT /devices/{device_id}/configuration` |
| 拉取待投递消息 | `GET /devices/{device_id}/messages` |
| 送达确认 / 确认收到 | `POST /devices/{device_id}/messages/{message_id}/ack`、`/confirm` |
| 诊断日志上报 | `POST /devices/{device_id}/diagnostics` |
| 设备 WebSocket 长连接 | `WS /devices/{device_id}/ws` |

接口实现见 [CampusRelayServer](https://github.com/CampusRelay/CampusRelayServer)。

## 开发与运行

当前客户端为 Windows WPF（.NET 8）。需要 Windows 和 .NET 8 SDK：

```powershell
dotnet build src\CampusRelayClient.App\CampusRelayClient.App.csproj
dotnet run --project src\CampusRelayClient.App\CampusRelayClient.App.csproj
dotnet build tests\CampusRelayClient.Smoke\CampusRelayClient.Smoke.csproj
```

Smoke 项目支持 `--version-check`、`--title-check`、`--ui-preview --type=notice` 等本机自检参数。

## 本机文件

| 内容 | 位置 |
| :--- | :--- |
| 配置（ServerUrl、DeviceId、SerialNumber、DeviceSecret、班级、音量与通知设置等） | `%AppData%\CampusRelay\client-settings.json` |
| 运行日志 | `%LocalAppData%\CampusRelay\logs\YYYY-MM\YYYY-MM-DD.log` |
| 消息记录 | `%LocalAppData%\CampusRelay\message-history.json` |
| 下载中的更新包 | `%LocalAppData%\CampusRelay\updates\` |

## 持续集成与发布

### 每次提交自动构建

`.github/workflows/client-ci.yml` 在以下情况自动运行：

- 相关路径（`src/**`、`tests/**`、项目文件或 workflow 自身）有 push；
- 针对这些路径的 Pull Request；
- 手动 `workflow_dispatch`。

CI 在 `windows-latest` 上还原、编译客户端和 Smoke 项目，运行 `--version-check` / `--title-check`，再 `dotnet publish` win-x64 自包含版本并生成平铺 ZIP。ZIP 与 SHA-256 以 `CampusRelayClient-win-x64-<full-sha>` 上传到 Actions artifact（保留 14 天），**不会更新 GitHub Release、自动更新或下载站**。

### 版本 tag 自动发布

`.github/workflows/client-release.yml` 在推送 `v*` tag（或手动传入已有 tag）时运行：

1. 校验 tag 与 `CampusRelayClient.App.csproj` 的 `Version` 一致（例如 tag `v1.2.3` 对应 Version 1.2.3）；
2. 重新编译、运行 smoke 检查、publish 并生成根目录直接包含 exe 的平铺 ZIP，资产名 `CampusRelayClient-vX.Y.Z-win-x64.zip`；
3. 若 Release 已存在则 `gh release upload --clobber` 更新同一资产（保留原 Release Notes）；不存在则创建 Release；
4. 自动更新读取 `releases/latest`；下载站 `download.orlyn.top` 每 15 分钟自动检查最新 Release 并更新 `releases.json` / 下载文件（也可手动运行 Server 仓库的 Deploy Download Site workflow）。

发布一个新版本：

```powershell
# 先更新 csproj 的 Version / AssemblyVersion / FileVersion 并提交推送 main
git tag v1.2.4
git push origin v1.2.4
```

手动重新构建发布（已有 tag）：Actions → Client Release → Run workflow → 输入 tag（例如 `v1.2.3`）。

> 构建也可以本地复现：

```powershell
dotnet publish src\CampusRelayClient.App\CampusRelayClient.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o dist\win-x64-portable
```

把 `dist\win-x64-portable\` 目录**里面的文件平铺**打进 ZIP（ZIP 根目录必须直接包含 `CampusRelayClient.App.exe`，不能多一层 `win-x64-portable\`）。自动更新脚本会把 ZIP 直接解压到程序目录；如果顶层多一层文件夹，旧 exe 不会被覆盖。

> 当前公开发布版本尚未进行 Windows 代码签名，Windows SmartScreen 可能提示；项目正在申请 SignPath Foundation 的免费开源代码签名，获批后的 Windows 版本将由 SignPath.io 签名。详见 [代码签名政策](CODE_SIGNING.md)。客户端为 Windows x64 专用。

## 参与

项目仍在持续开发。CampusRelay 正在招募早期贡献者，方向与申请方式见
[招贤纳士](https://github.com/CampusRelay/.github/blob/main/JOIN_US.md)。

- 有新需求或方案建议，请先提交 Issue 讨论；
- 代码合入 `main` 前请通过 Pull Request；
- 本项目使用 [GPL-3.0](LICENSE) 许可。
