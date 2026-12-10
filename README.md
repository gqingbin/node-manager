# NodeManager 2.1

Windows 桌面端代理节点管理器。WinUI 3 + .NET 10，原生桌面应用。

管理 Clash / sing-box 订阅、批量测速节点，并把指定节点绑定到本机固定端口，作为独立的本地出口。

**不接管系统代理，不启用 TUN。** 由你在自己的代理客户端里把上游指向 `127.0.0.1:<端口>`。

---

## 下载

到 [Releases](../../releases/latest) 页下载 `NodeManager-dev-clean-win-x64.zip`（约 97 MB）。

1. 解压后得到 `NodeManager-2.1.0/` 目录
2. 运行 `NodeManager2.exe`
3. 包内自带 .NET 10 运行时与 Windows App SDK，**无需安装任何运行时**

系统要求：Windows 10 1809 及以上 / Windows 11，x64。

### 首次运行会被 SmartScreen 拦截

本项目没有代码签名。首次双击会提示「Windows 已保护你的电脑」：

- 点 **更多信息** → **仍要运行**

介意的话先核对哈希：

```powershell
Get-FileHash .\NodeManager-dev-clean-win-x64.zip -Algorithm SHA256
```

当前版本应为：

```
91cee37025763a0d8212878f479ecf7672368cd365a38406603ce4887ee569e2
```

---

## 功能

| 功能 | 说明 |
|---|---|
| 订阅导入 | Clash YAML 与 sing-box 双格式，含区间端口写法转换（`ports: 20000-20300` → `server_ports: ["20000:20300"]`） |
| 节点池 | 展开订阅查看节点，支持启用 / 停用 / 编辑 / 删除 / 重排序 |
| 批量测速 | 并发 4，26 个节点约 6 秒；区分 HTTPS 与 UDP 探针 |
| 固定出口 | 每个出口绑定一个节点 + 一个本机端口，监听 `127.0.0.1` |
| 出口 IP 实测 | 经指定固定出口端口请求检测服务，显示真实出口 IP 与时间 |
| 活动连接 | 按核心上报的入站标签还原「哪个端口走哪个节点」 |
| 凭据保护 | 订阅地址与节点凭据按 Windows 用户加密保存 |

---

## 从源码构建

### 前置

- .NET 10 SDK
- Windows App SDK（推荐装 WinApp CLI，见 `AGENTS.md`）

```powershell
winget install Microsoft.winappcli --source winget
```

### 内核二进制需自行获取

`core/sing-box.exe`（约 89 MB）**不在仓库里**，`.gitignore` 已排除。构建前请自行获取：

- 下载 sing-box v1.14.7 对应平台二进制
- 放到 `core/sing-box.exe`
- GPLv3 源码已随仓库提供：`third-party/sing-box-v1.14.7-source.zip`

没有内核时程序可编译、可启动，但核心功能不可用。

### 构建

```bash
git clone https://github.com/gqingbin/node-manager.git
cd node-manager
dotnet build
```

发布：

```bash
dotnet publish -c Release -r win-x64 -o publish/win-x64-dev
```

---

## 目录结构

```
├── App.xaml(.cs)                应用入口
├── MainPage.xaml(.cs)           主界面
├── MainPage.Ui*.cs              界面呈现与过渡逻辑
├── ClashSubscriptionParser.cs   Clash YAML 解析
├── SubscriptionParser.cs        V2RayN / 链接式订阅解析
├── SubscriptionService.cs       订阅拉取与保存
├── NodePoolStore.cs             节点池持久化与排序
├── ProxyDelayService.cs         批量测速
├── NodeProbeService.cs          出口 IP 探针
├── ExitIpService.cs             出口 IP 检测服务调用
├── ExitIpMonitor.cs             活动连接监控
├── CoreController.cs            sing-box 进程生命周期
├── SingBoxConfigBuilder.cs      配置生成
├── UserDataProtector.cs         凭据加密（DPAPI）
├── LogSanitizer.cs              日志脱敏
├── tests/                       ParserTests / ProtocolTests / SmokeTests
├── core/                        内核目录（exe 不入库，LICENSE 在库）
└── third-party/                 GPL 合规材料
```

---

## 已知限制

- **不支持 xhttp 传输**：内核 sing-box v1.14.7 无此实现，此类节点导入后标记为不可用。
- **hy2 / tuic 不携带 uTLS**：QUIC 系协议无 uTLS，写入会握手失败。
- 仅 Windows x64。

---

## 隐私

仓库与发布包**不含任何订阅地址、节点凭据或用户数据**。订阅与节点配置全部由使用者自行添加。

运行时数据位于 `%LOCALAPPDATA%\NodeManager\dev-clean\`：

| 文件 | 内容 | 加密 |
|---|---|---|
| `node-pool.dat` | 节点池、订阅源、出口绑定 | ✅ DPAPI，绑当前 Windows 用户 |
| `logs\node-manager.log` | 运行日志，含订阅名、节点 IP、连接记录 | ❌ 明文 |
| `runtime.json` | sing-box 启动配置，含节点凭据 | ❌ 明文（内核硬性要求） |

`node-pool.dat` 的内容是 `NMP2:` + Base64，底层 `CryptProtectData`。它能防明文检索、防文件被拷到别的机器后读取，换 Windows 用户或重装系统也解不开（后果：换机需重新导入订阅）。但**不能防同一 Windows 用户下的其他进程**——DPAPI 用户级加密未附加 entropy，登录状态下任何程序都能解出内容。

因此准确表述是「凭据不以明文存储」，而非「安全保存」。不想留日志痕迹可直接删除 `logs\` 目录，程序会自动重建。

---

## 许可

- **本项目源码：MIT License**，见 [`LICENSE`](LICENSE)。允许商用、修改、分发，只需保留版权声明。
- **内核 sing-box v1.14.7：GPLv3**（`core/sing-box.exe` 与 `third-party/sing-box-v1.14.7-source.zip`）。内核以独立进程方式调用，不与本项目源码链接，两部分许可互不影响。
