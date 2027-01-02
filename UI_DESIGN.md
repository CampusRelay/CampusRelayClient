# UI 设计规范（v1.2.5）

CampusRelay 教室端从 v1.2.5 起采用与 Web 产品界面一致的 Fluent 设计语言。客户端是 .NET 8 + WPF 应用，本规范参考：

- [Microsoft Fluent 2 Design System](https://fluent2.microsoft.design/)
- [Microsoft Windows 应用设计指南](https://learn.microsoft.com/en-us/windows/apps/design/)
- [WPF UI](https://wpfui.lepo.co/)：开源的 WPF Fluent 设计系统，用作 C#/WPF 控件形态和主题组织的参考（本客户端按同一视觉规范用原生 WPF 资源实现，未引入额外运行时依赖）

## 颜色

| 用途 | 色值 |
|---|---|
| 窗口背景 | `#F4F5FB` |
| 卡片/表面 | `#FFFFFF` |
| 次级表面 | `#F8F8FD` |
| 分隔线 | `#E3E5F0` |
| 强分隔线/输入框边框 | `#D0D4E3` |
| 主文字 | `#181A26` |
| 次级文字 | `#42455C` |
| 辅助文字 | `#6C7189` |
| 强调色 | `#5458D6` |
| 强调色悬停/按下 | `#3E42B7` / `#32359B` |
| 强调色浅底 | `#ECEEFF` |
| 成功 | `#0E7A52` |
| 危险 | `#C42B3A` |

## 字体与尺寸

- 字体：`Segoe UI Variable`，中文回退 `Microsoft YaHei UI`。
- 正文 12–13px，分区标题 16px SemiBold，版本/强调信息 14px SemiBold，窗口品牌 15px SemiBold。
- 侧边导航项 14px，选中时使用强调色浅底和强调色文字。

## 布局与形状

- 顶部应用栏 64px：品牌标识、应用名、连接状态胶囊；下边一条 1px 分隔线。
- 左侧导航 214px：消息 / 设置 / 设备信息 / 消息记录四个入口，每项圆角 8px、水平内边距 11px、选中项使用 `#ECEEFF`。
- 内容区使用 24px 左右留白，卡片间距 14px。
- 卡片圆角 14px、1px 边框、内边距 20px。
- 按钮圆角 8px、最小高度 36px；主操作使用强调色实心，次操作使用白底描边按钮。
- 输入框圆角 8px、最小高度 36px；focus 时边框变为强调色。
- Checkbox 18px 方形控件，选中时建立强调色填充与白色对勾。

## 控件实现

所有样式位于 `src/CampusRelayClient.App/App.xaml`，包括主按钮、次按钮、输入框、复选框、导航 TabControl/TabItem 的控件模板。`MainWindow.xaml` 使用顶栏 + 左侧导航 + 右侧内容区；`NotificationWindow.xaml` 使用同一套颜色与圆角。所有原有 `x:Name`、事件处理器和业务逻辑保持不变。

ComboBox、Slider 和 ScrollBar 暂时沿用 WPF 默认控件模板，只调整前景色、间距和布局，避免引入新的运行时依赖。
