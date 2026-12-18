# CampusRelay Client

CampusRelay 的教室端客户端。

> **当前状态：WPF 客户端骨架（WIP）。** 已有配置窗口、服务器地址/设备 ID/序列号输入、WebSocket 连接、25 秒心跳、指数退避重连和在线状态显示。

## 它要解决什么

CampusRelay 把通知从管理端送到每间教室的屏幕。Client 运行在教室设备上，负责：

- 设备注册与身份认证；
- 与后端保持 WebSocket 长连接；
- 接收班级消息并展示；
- 回传送达确认（ACK）；
- 断线重连与运行状态维护。

以上为规划中的职责，最终以实际实现与接口文档为准。

## 依赖的后端接口

| 用途 | 接口 |
| :--- | :--- |
| 设备列表 / 注册 | `GET/POST /school/devices` |
| 绑定 / 解绑教室 | `POST /school/devices/{device_id}/bind`、`/unbind` |
| 设备长连接 | `WS /devices/{device_id}/ws` |
| 拉取待投递消息 | `GET /devices/{device_id}/messages` |
| 回传确认 | `POST /devices/{device_id}/messages/{message_id}/ack` |

接口实现见 [CampusRelayServer](https://github.com/CampusRelay/CampusRelayServer)，本地启动后可访问 `/docs` 查看完整定义。

## 开发与运行

当前客户端为 Windows WPF（.NET 8）。需要 .NET 8 SDK：

```powershell
dotnet build src\CampusRelayClient.App\CampusRelayClient.App.csproj
dotnet run --project src\CampusRelayClient.App\CampusRelayClient.App.csproj
```

首次打开填写服务器地址、网页上登记的设备 ID 和序列号，点击“连接设备”。连接状态、心跳和日志会显示在窗口中。配置保存到 `%AppData%\CampusRelay\client-settings.json`。

## 当前限制

- 已实现初始消息接收：连接成功或收到 `new_message` 后拉取待收消息，在窗口中显示标题和正文，并回传 ACK。
- 已实现独立全屏置顶通知窗口：半透明遮罩、大字号标题与正文、8 秒自动关闭、点击关闭，且 `ShowActivated=False` 不抢键盘焦点；同时播放本地生成的双音提示音。
- 尚未实现提示音音量开关、提示音与消息分级策略、ACK 失败持久化重试、开机启动和安装包。
- 自动重连退避为 1、2、4…最多 30 秒；心跳间隔 25 秒。
- 在线状态目前依赖后端单进程内存；多 worker 部署需要改为共享存储心跳。

## 参与

客户端尚未启动技术选型，正是参与设计的好时机。CampusRelay 正在招募早期贡献者，方向与申请方式见
[招贤纳士](https://github.com/CampusRelay/.github/blob/main/JOIN_US.md)。

- 有新需求或方案建议，请先提交 Issue 讨论；
- 代码合入 `main` 前请通过 Pull Request；
- 本项目使用 [GPL-3.0](LICENSE) 许可。
## 在线检测协议（初步）

- 客户端连接 `WS /devices/{device_id}/ws?serial_number=...` 后，服务端把设备标记为在线并更新 `last_seen_at`。
- 客户端在连接期间定时发送文本 `ping`；服务端更新 `last_seen_at` 并回复 `{"type":"pong","device_id":...,"server_time":...}`。
- 连接断开后服务端把设备标记为离线，并更新 `last_seen_at`。
- 网页端 `GET /school/devices` 会返回 `online` 和 `last_seen_at`；设备管理页每 10 秒刷新。

> 目前只完成了后端在线状态和网页显示初版；客户端程序尚未开始实现，后续需按此协议加入 WebSocket 连接、心跳和重连。