# ArcSwitcher

一款灵感源自三星 **Home Up** 的 Windows 弧形转盘式 `Alt + Tab` 任务切换器。
呼出时对桌面施加柔和的全屏高斯模糊，将打开的窗口排布在屏幕边缘的一条圆弧队列上，当前焦点卡片平滑**推出**凸显，通过鼠标滚轮即可顺滑切换窗口。

> **GitHub**: https://github.com/Tuotuo6uem/ArcSwitcher
> **Email**: tuotuo6uem@gmail.com

---

## 核心特性

- **替代原生 `Alt + Tab`**：通过底层全局钩子拦截系统原生切换器；退出程序或一键暂停拦截后立即恢复系统默认行为，不修改系统文件。
- **四向弧线布局 & 焦点推出**：
  - 支持 **屏幕右侧（向左推出）**、**屏幕左侧（向右推出）**、**屏幕上方（宽屏扁弧 · 向下推出）**、**屏幕下方（宽屏扁弧 · 向上推出）**。
  - 默认以屏幕黄金比例（`0.618`）为基准排布，窗口较少时可自动使用半透明空框补全完整圆弧。
- **高刷硬件加速动效**：全屏硬件加速渲染 + 预烘焙快速高斯模糊背景 + GPU 卡片缓存，高刷显示器下依然流畅跟手。
- **实时窗口快照与最小化预览**：呼出时异步并发抓帧零卡顿，并结合后台前台/最小化事件自动缓存快照，窗口最小化后依然保留清晰预览。
- **丰富的自定义设置**：
  - 精简系统托盘右键菜单：快速切换主题（纯白 / 深色 / 跟随系统）、圆弧位置（上/下/左/右）、临时暂停拦截、开机自启。
  - 可视化设置面板：自由微调圆弧位置、弯曲半径、角度间距、推出距离、卡片大小、模糊强度、标题栏显示策略、滚动阻尼、首尾循环转盘、中键关闭窗口等，实时生效并自动持久化。

---

## 快捷操作

| 操作 | 功能 |
| --- | --- |
| `Alt + Tab` / `Alt + Shift + Tab` | 呼出弧形任务切换器并切换上一项 / 下一项 |
| `鼠标滚轮` / `方向键` | 沿圆弧轨道顺滑滚动并自动吸附到最近窗口 |
| `松开 Alt` 或 `鼠标左键点击卡片` | 激活目标窗口并隐藏切换器 |
| `鼠标中键点击卡片` | 直接关闭对应窗口（可在设置中开关） |
| `Esc` 或 `点击空白区域` | 取消切换并隐藏覆盖层 |
| `双击托盘图标` | 打开设置面板 |

---

## 开发与构建

### 环境要求
- Windows 10 / Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/)

### 编译运行
```powershell
git clone https://github.com/Tuotuo6uem/ArcSwitcher.git
cd ArcSwitcher
dotnet build -c Release
.\bin\Release\net10.0-windows\ArcSwitcher.exe
```

配置文件自动保存于：`%LocalAppData%\ArcSwitcher\config.json`。

---

## 联系与反馈

- GitHub: [Tuotuo6uem/ArcSwitcher](https://github.com/Tuotuo6uem/ArcSwitcher)
- Email: `tuotuo6uem@gmail.com`
