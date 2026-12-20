# CampusRelay Client

CampusRelay 的教室端客户端。

> TIPS:这是CR的教室客户端，如果您是教师，请移步到[CampusRelay教师端](https://cr.orlyn.top)


**当前版本：v1.1.0。**

> **当前状态：WPF 客户端（WIP）。** 已有消息/设置双页界面、自动连接、WebSocket 连接与心跳重连、在线状态、消息拉取/ACK、分级置顶通知、提示音、学校/班级配置和通知测试。

## v1.1.0 更新

- 通知标题显示发送人名称：`发送人 - 原消息标题（通知等级）`；没有原消息标题时显示“新通知”，正文保持不变。
- 自动更新：启动时自动检查 GitHub 最新 Release；发现新版本会并发测速并选择下载线路（`download.orlyn.top` 本站直链、GitHub 官方、gh-proxy.com、gh.ddlc.top、gh-proxy.org、ghfile.geekertao.top），下载失败自动切换下一线路。设置页点击「重启并更新」后退出、覆盖当前目录并重启。
- 重要版本按 `主.次.修订` 升级：如自动更新等重要更新将次版本 +1、修订归零（1.0.3 → 1.1.0）。
- 诊断日志：运行日志写入 `%LocalAppData%\CampusRelay\logs\client.log`，连接服务器、提交配置后自动上报，并每 5 分钟定时上报一次最近日志；设置页可手动上传。管理员在网页「诊断日志」查看当前学校设备最近上报内容。


## 它要解决什么

CampusRelay 把通知从管理端送到每间教室的屏幕。Client 运行在教室设备上，负责：

- 设备注册与身份认证；
- 与后端保持 WebSocket 长连接；
- 接收班级消息并展示；
- 回传送达确认（ACK）；
- 断线重连与运行状态维护。

以上职责已有基础实现；支持开机启动和 Windows x64 发布包。

## 依赖的后端接口

| 用途 | 接口 |
| :--- | :--- |
| 设备列表 / 注册 | `GET/POST /school/devices` |
| 绑定 / 解绑教室 | `POST /school/devices/{device_id}/bind`、`/unbind` |
| 设备长连接 | `WS /devices/{device_id}/ws` |
| 拉取待投递消息 | `GET /devices/{device_id}/messages` |
| 回传确认 | `POST /devices/{device_id}/messages/{message_id}/ack` |
| 诊断日志上报 | `POST /devices/{device_id}/diagnostics` |

接口实现见 [CampusRelayServer](https://github.com/CampusRelay/CampusRelayServer)，本地启动后可访问 `/docs` 查看完整定义。

## 开发与运行

当前客户端为 Windows WPF（.NET 8）。需要 .NET 8 SDK：

```powershell
dotnet build src\CampusRelayClient.App\CampusRelayClient.App.csproj
dotnet run --project src\CampusRelayClient.App\CampusRelayClient.App.csproj
```

首次打开只需填写服务器地址并点击“连接设备”；设备 ID 和序列号由服务器自动生成并保存在本机内部配置中，界面不再要求填写。连接状态、心跳和日志会显示在窗口中。配置保存到 `%AppData%\CampusRelay\client-settings.json`。

## 当前限制

- 已实现消息接收：连接成功、收到 `new_message` 或每 15 秒定时补拉待收消息；窗口显示标题与正文，并回传 ACK。
- ACK 失败时会保留该消息在待确认集合中，下一次定时补拉继续确认，且不会重复弹窗；重新连接时服务端仍保留未确认投递。
- 已实现置顶通知窗口：重要/紧急通知为半透明遮罩+大字号卡片，8 秒自动关闭、点击关闭，且 `ShowActivated=False` 不抢键盘焦点；同时播放本地生成的双音提示音。
- 窗口底部“提示音”复选框可关闭/开启提示音，设置持久化到配置文件。
- 设置页“开机启动”复选框写入当前用户 Run 注册表项（无需管理员权限）；启动时始终默认隐藏到系统托盘并自动连接，系统通知显示“CampusRelay已启动”及当前学校/班级，未配置时提示打开应用首次配置；点击通知可恢复窗口。
- 服务器地址默认 `https://cr.orlyn.top`，用户修改并连接后写入本地缓存，后续启动使用缓存地址。
- 未绑定设备也允许先通过设备鉴权连接 WebSocket（仅用于完成配置引导），之后管理员可正常设备绑定。
- 系统托盘图标（含“显示教室端 / 退出”菜单）：关闭主窗口自动隐藏到托盘继续保持 WebSocket 连接；后台收到消息时仍会直接弹出置顶通知；双击托盘恢复主窗口。
- 通知等级：`text` 普通通知为屏幕顶部 6 秒横幅（不压暗整屏），`notice` 重要通知和 `reminder` 紧急通知为 8 秒全屏大卡片。
- 设置页从服务器拉取全部学校并仅显示名称和地址（学校 ID 不在任何未登录界面显示，接口仅返回 HMAC 选择令牌）；选择学校后输入学校密码（学校 ID 或学校注册码）核对，再填写班级名称提交。服务端创建/复用班级并自动把本设备绑定到该班，网页端班级列表只读可查。
- 通知窗口支持渐显渐隐动画（设置页“渐显渐隐动画”开关控制）；透明度可在设置页分别调节普通通知、重要/紧急通知（范围60%–95%，默认75%/65%），应用到通知卡片与信息面板。
- 设置页“通知测试”可自定义通知等级、标题和内容，在本机预览且固定 3 秒后关闭，不提交服务器。
- 提示音音量可在窗口底部滑块调节（20%–100%），与提示音开关一起保存到配置文件。
- 已提供 Windows x64 自包含文件夹版发布产物，打包为 `CampusRelayClient-win-x64.zip`（约 66.8 MB），目标机不需要安装 .NET；当前未做代码签名，可能触发 Windows SmartScreen 提示。
- 自动重连退避为 1、2、4…最多 30 秒；心跳间隔 25 秒。
- 在线状态目前依赖后端单进程内存；多 worker 部署需要改为共享存储心跳。

## 参与

项目仍在开发中。CampusRelay 正在招募早期贡献者，方向与申请方式见
[招贤纳士](https://github.com/CampusRelay/.github/blob/main/JOIN_US.md)。

- 有新需求或方案建议，请先提交 Issue 讨论；
- 代码合入 `main` 前请通过 Pull Request；
- 本项目使用 [GPL-3.0](LICENSE) 许可。
## 在线检测协议（初步）

- 客户端连接 `WS /devices/{device_id}/ws?serial_number=...` 后，服务端把设备标记为在线并更新 `last_seen_at`。
- 客户端在连接期间定时发送文本 `ping`；服务端更新 `last_seen_at` 并回复 `{"type":"pong","device_id":...,"server_time":...}`。
- 连接断开后服务端把设备标记为离线，并更新 `last_seen_at`。
- 网页端 `GET /school/devices` 会返回 `online` 和 `last_seen_at`；设备管理页每 10 秒刷新。

> 客户端已按此协议实现 WebSocket 连接、心跳、重连和在线状态显示。
## 发布

```powershell
dotnet publish src\CampusRelayClient.App\CampusRelayClient.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o dist\win-x64-portable
```

把 `dist\win-x64-portable` 整个文件夹（含 `CampusRelayClient.App.exe` 与 `Assets\notification.wav`）打成 ZIP 发布；无需单文件自解压，也不要求目标机安装 .NET 8。首次运行只需在“设置”填写服务器地址并连接，设备身份由服务器自动生成；随后从列表选择学校、输入学校密码（学校 ID）和班级名称提交。保存后下次启动会自动连接。