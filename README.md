# Clash Verge Sharp

用 C# + WPF 重写的 [clash-verge-rev](https://github.com/clash-verge-rev/clash-verge-rev)，仅支持 Windows。

> **许可与出处**：本项目移植了 clash-verge-rev 的实现逻辑（TUN 配置注入、
> 特权服务的命名管道 SDDL 模型、运行配置生成链等），属于其衍生作品，
> 因此同样采用 **GPL-3.0-only**。感谢上游作者。
>
> 真正转发流量的内核是 [mihomo](https://github.com/MetaCubeX/mihomo)，
> 由用户自行下载，不随本项目分发。

目标是去掉 WebView2 —— 原版界面跑在 Chromium 里，光渲染层就要 150–250MB 内存、1–2 秒冷启动。
这个版本是原生 WPF，没有浏览器内核。

**代理转发本身没有变**：真正干活的仍是 mihomo（Go 写的），本应用和原版一样只是它的管理器。
重写换来的是界面开销，不是网络性能。

## 跑起来

### 1. 放置 mihomo 内核

应用不含内核，需要自己放：

1. 从 [MetaCubeX/mihomo releases](https://github.com/MetaCubeX/mihomo/releases) 下载
   `mihomo-windows-amd64-vX.X.X.zip`
2. 解压出的 exe **重命名为 `verge-mihomo.exe`**
3. 放到 `src/ClashVerge.App/bin/Debug/net9.0-windows/sidecar/`

路径可以在应用的「设置」页看到，缺失时会有红色提示卡片。

### 2. 启动

```bash
dotnet run --project src/ClashVerge.App
```

### 3. 用起来

1. 「订阅」页贴入订阅链接 → 导入（会自动启用并拉起内核）
2. 「代理」页点组展开，选节点；「测延迟」批量测速
3. 顶栏勾选「系统代理」开始代理
4. 顶栏切换 规则 / 全局 / 直连

### 4. TUN 模式（可选）

系统代理只对遵循 Windows 代理设置的程序生效。要接管**全部**流量（含不少游戏和客户端），
需要 TUN 模式 —— 它要创建虚拟网卡，普通用户权限做不到，因此需要装一个特权服务。

设置页 →「特权服务」→ 安装服务（会弹 UAC）→ 回到「TUN 模式」勾选启用 → 保存并应用。

wintun 驱动由 mihomo 自带，运行时自行释放，不需要单独安装。

## 架构

```
ClashVerge.Core/           无 UI 依赖，可单独测试
  AppPaths.cs              目录布局（支持便携模式）
  Models/                  ProfileItem / VergeConfig / mihomo API DTO
  Ipc/ServiceProtocol.cs   GUI ↔ 特权服务的协议定义
  Native/
    WinInet.cs             InternetSetOption，通知系统代理变更
    JobObject.cs           保证主进程死掉时内核一起回收
  Services/
    CoreManager.cs         mihomo 进程生命周期（sidecar / service 双模式）
    MihomoApiClient.cs     REST + WebSocket 流
    ConfigGenerator.cs     订阅 + 本地设置 + TUN → 运行配置
    ConfigStore.cs         verge.yaml / profiles.yaml 读写
    ProfileManager.cs      订阅增删改查与更新
    SystemProxyService.cs  系统代理开关
    ServiceClient.cs       特权服务 IPC 客户端
    ServiceInstaller.cs    UAC 提权安装/卸载服务

ClashVerge.Service/        Windows 服务，以 LocalSystem 运行
  Program.cs               --install / --uninstall / --run-service
  IpcServer.cs             命名管道服务端（ACL 见下）
  CoreProcessHost.cs       以特权身份拉起 mihomo
  PathGuard.cs             客户端路径校验
  ServiceLayout.cs         安装目录布局与属主记录
  Installer.cs             sc.exe 建服务、复制内核

ClashVerge.App/            WPF
  ViewModels/              MVVM，CommunityToolkit.Mvvm
  Views/                   代理 / 订阅 / 日志 / 设置
  Themes/Theme.xaml        深色主题
```

## TUN 的安全模型

服务以 LocalSystem 运行并代为拉起内核。若设计不当，这就是个本地提权漏洞。
实现了四层控制：

1. **管道 ACL** —— 只授权属主用户（安装服务的账号）、SYSTEM、Administrators。
   显式 `SetAccessRuleProtection` 断开继承，否则默认 DACL 会把 Everyone 的读权限带进来。
   等价于上游的 `O:{sid}D:P(A;;FA;;;{sid})(A;;FA;;;SY)(A;;FA;;;BA)`。
2. **不接受客户端传入 exe 路径** —— 协议里根本没有这个字段。内核名走白名单
   （`verge-mihomo` / `verge-mihomo-alpha`），且只在 `%ProgramFiles%\ClashVergeSharp\`
   下解析，那个目录只有管理员可写。
3. **路径校验** —— 配置文件与数据目录必须落在属主用户的 profile 目录内，
   规范化后做前缀比较（防 `..` 穿越和 `C:\Users\bob2` 这类前缀混淆），
   并拒绝符号链接/重解析点。
4. **连接方身份复核** —— ACL 之外再用 `RunAsClient` 核对一次调用者 SID，纵深防御。

属主 SID 由 GUI 显式传给安装器，而不是安装器自己取 —— UAC 提权后进程身份
可能已是别的管理员账号，就地取会把属主记错人。

数据目录：`%APPDATA%\clash-verge-sharp\`
在 exe 同级放 `.config/PORTABLE` 文件即可切换为便携模式。

## 与上游的实现差异

| 项 | 上游 | 本项目 | 原因 |
|---|---|---|---|
| 内核控制通道 | 命名管道 `-ext-ctl-pipe` | TCP `127.0.0.1` + secret | 实现和调试简单得多；仅监听回环并带鉴权 |
| 增强脚本 | boa_engine 跑用户 JS | 未实现 | 需接 Jint，见下方待办 |
| 配置编辑器 | Monaco（VS Code 内核） | 未实现 | 原生环境无等价物，是重写必然的功能倒退 |

## 已实现

- **TUN 模式** —— 特权服务、IPC、配置注入（含 fake-ip DNS）、服务安装/卸载
- **自定义规则** —— 指定域名走特定节点或代理组，插在订阅规则最前面，优先级最高
- mihomo 进程管理（启动/停止/热重载，Job Object 防孤儿进程）
- 内核崩溃自动重连（看门狗探测 + 指数退避，稳定后重置计数）
- 日志模糊过滤（空格分隔多关键词 AND 匹配）
- 订阅：链接导入、本地文件导入、切换、更新、删除、流量与到期展示
- 运行配置生成（剥离订阅中由应用接管的字段）
- 系统代理开关（注册表 + WinINet 广播），退出时自动恢复
- 代理组展示、节点切换、单点与整组延迟测试
- 规则 / 全局 / 直连模式切换
- 实时流量、内核内存、日志流（WebSocket）
- 托盘：显示窗口、代理开关、模式切换、退出；关窗最小化到托盘
- 单实例互斥

## 未实现（对照上游）

按优先级排列：

1. **JS 增强脚本** —— 接 Jint 即可，对应上游 `enhance/script.rs`
2. **配置编辑器** —— 可用 AvalonEdit 替代 Monaco
3. 订阅定时自动更新（`ProfileOption.UpdateInterval` 字段已预留，调度未接）
4. 连接列表页、规则页
5. 开机自启（`VergeConfig.AutoLaunch` 字段已预留）
6. WebDAV 备份、全局热键、媒体解锁检测、自动更新、多语言

TUN 相关的未做项：服务自愈/健康探测（上游 `runstate/health.rs`）、
服务与 GUI 的版本自动升级、DNS 配置的可视化编辑。

## 内存实测

同一台机器、同一份订阅（93 节点 / 32 组）的实测值：

| | 工作集 | 私有 |
|---|---|---|
| 本应用（窗口打开） | 159 MB | 113 MB |
| **本应用（收进托盘）** | **30.6 MB** | 102 MB |
| 内核 verge-mihomo | 52.7 MB | 74.9 MB |
| 对比：原版 clash-verge-rev 的内核 | — | 155.9 MB |

做了什么：

- **托盘空闲回收**（效果最大）—— 收进托盘时压缩 GC + 修剪工作集，160.9 → 30.6 MB。
  代理工具大部分时间就是最小化在托盘里，这是最有价值的一档。
- **内核 Go 运行时调参** —— `GOMEMLIMIT` 软上限 + `GOGC=30`，内核工作集 59.6 → 52.7 MB。
- **geodata-loader: memconservative** —— GeoSite 改按需读盘，不再全量进内存。
- **find-process-mode: off** —— 关掉进程名匹配，省下持续枚举系统进程的开销。
- **GC 配置** —— 关掉 ServerGC 和并发 GC，`RetainVM=false` 让内存及时还给系统。
- **节点列表延后实例化** —— WrapPanel 不支持虚拟化，收起的组不再建视觉树。

说明：私有内存高于工作集是 Go 运行时预留的虚拟地址空间，实际驻留内存看工作集那一列。

## 为什么不自己实现内核

订阅里的节点协议是 VLESS 27 / Hysteria2 18 / TUIC 10，这三个恰好都不能自己实现：

- **VLESS 通常配 REALITY**，原理是盗用真实网站的 TLS 握手指纹做伪装，关键在于 uTLS
  要把 ClientHello 做到字节级一致。.NET 的 `SslStream` 会产生特征明显的 .NET TLS 指纹，
  主动探测一测一个准 —— 写出来的结果不是更省内存，是连不上。
- **Hysteria2 / TUIC 是 QUIC 系**，Hysteria2 还带自定义拥塞控制（Brutal）。
  .NET 的 QUIC 走 MsQuic，换不了拥塞控制算法。

所以内核继续用 mihomo，优化方向放在调参和 GUI 侧。

## 验证状态

- 编译：解决方案（三个项目）通过，0 警告 0 错误
- 配置生成与订阅头解析：19 项断言通过（字段剥离、兜底配置、非法内容拒绝）
- TUN 安全控制与配置注入：27 项断言通过
  （路径穿越、前缀混淆、系统目录、内核白名单、fake-ip DNS 注入、尊重订阅的 redir-host）
- 应用启动：正常初始化，自动生成 `verge.yaml` 与控制密钥
- **未验证**：完整代理链路、服务安装与 TUN 实际连通性
  —— 需要 mihomo 内核、真实订阅，以及管理员权限的机器
