# IslandX

Windows 平台的「流体云」灵动岛 —— 屏幕顶部一枚近黑色胶囊，随系统事件在**灵动点 → 收起胶囊 → 展开卡片**之间弹性形变，承载媒体播放等实时活动。

![展开态](docs/images/expanded.png)

- **下载**：[Releases](../../releases) 里的单文件 `IslandX.exe`，双击即用，**不需要安装 .NET**
- **系统**：Windows 10 1809+ / Windows 11，x64
- **开销**：静止约 0.3% 单核（弹簧全部静止即摘除渲染回调），形变期约 200fps

## 功能

- **流体形态**：G3 连续曲率圆角、宽高错峰弹簧形变、宽度随内容自适应、双活动并列流体桥接（Split）
- **媒体**：标题 / 封面 / 播放控制、进度条点击与拖拽 Seek、WASAPI 频谱律动、逐句歌词与自动翻译
- **系统事件**：电源、音量、剪贴板 / 截图、网络状态、外接存储插拔
- **天气**：分钟级降水提醒、中国气象局灾害预警
- **其他**：Phira 成绩提醒、右键视图工具栏、设置窗口、自定义热键、开机自启、加进开始菜单
- **可靠性**：不抢焦点、鼠标穿透、全屏游戏自动让位、单实例

## 快速开始

自己编译需要 .NET 10 SDK：

```powershell
dotnet build IslandX.slnx -c Release
.\src\IslandX.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\IslandX.exe
.\tools\pack.ps1              # 打包成单文件 dist\IslandX.exe
```

启动后岛体出现在屏幕顶部居中；放一首歌会显示当前曲目，没有媒体时回落为时钟。
绿色单文件默认不在「开始」里，托盘右键或设置页勾「加进开始菜单」即可（只写当前用户目录）。

## 交互

| 操作 | 行为 |
|---|---|
| 单击岛体 / 托盘左键 / `Ctrl+Alt+I` | 展开 / 收起 |
| 右键岛体 | 视图工具栏：临时切到播放 / 降水 / 时间 / 电量 / Phira，指针离开即还原 |
| `Ctrl+Alt+D` | 灵动点模式（细横条） |
| 托盘右键 | 各项开关与「设置…」 |

## 隐私：默认关闭的三项

| 开关 | 代价 |
|---|---|
| 逐句歌词 | 把**曲目名**发到 music.163.com 换歌词；缓存只在内存 |
| 降水提醒与气象预警 | 需要**系统定位 + 联网**，坐标发出前降到约 1km 精度 |
| Phira 成绩提醒 | 只读本地存档里的曲目与成绩，**不读账号凭据**，不联网 |

其余功能全部本地运行，不发任何请求。

![右键视图工具栏](docs/images/toolbar.png)

## 文档

| | |
|---|---|
| [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) | **开发者笔记** —— 性能实测、诊断日志、打包取舍、代码结构、已知限制、路线 |
| [docs/DESIGN.md](docs/DESIGN.md) | **设计笔记** —— 每一处取舍的理由、试过哪些别的做法、哪些被实测推翻 |
| [docs/PLAN.md](docs/PLAN.md) | **实施记录** —— 按时间顺序，含踩过的坑与结论 |

## 第三方参照

没有引入任何第三方代码。以下两处只取了**数值常量**，出处标在代码注释里，运行时不链接、不分发：

- [WinIsland](https://github.com/WinIslandProject/WinIsland)（GPL-3.0）：右键工具栏的外观数值（内边距、圆角、描边、阴影）
- [Phira / prpr](https://github.com/TeamFlos/phira)（GPL-3.0）：成绩评级阈值与图标顺序，为与游戏结算一致的互操作常量

## 衍生版本

- [**Shima 島**](https://github.com/Miruku-H/Shima)（by [Miruku-H](https://github.com/Miruku-H)）——
  基于本项目演进的个人版本，补完了 M5，加入 Antigravity 额度、中英双语与深浅自适应等。
  本仓库的 #1–#8 多数来自这位作者。

## 许可

[MIT](LICENSE) © 2026 fttawa
