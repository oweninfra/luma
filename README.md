# 轻舟 Luma

面向 Windows 10/11 x64 的轻量便携代理客户端，基于 WPF（.NET Framework 4.8）与 [sing-box 1.14.9](https://github.com/SagerNet/sing-box/tree/v1.14.9) 构建。解压即用，无需安装后台服务或额外运行时。

> 当前版本：**3.1** · 仅在获准的设备与网络中使用。

## 界面预览

| 连接与测速（运行中） | 直连规则 |
| :---: | :---: |
| ![轻舟 Luma 连接与测速界面](./Preview.png) | ![轻舟 Luma 直连规则界面](./Preview-Direct.png) |

## 核心特性

- **三种连接方式**：支持「系统代理」「虚拟网卡（TUN）」「仅本地（HTTP + SOCKS5 混合端口，默认 `127.0.0.1:17890`）」。
- **三种分流模式**：支持「规则」「全局」「直连」，运行中切换节点或模式无需断开连接。
- **自适应并发测速**：基于独立本机认证探针端口向 `gstatic.com/generate_204` 发起两次 HTTPS `HEAD` 请求，优先取复用连接耗时；达到 `600 ms` 时自动复测确认。并发度初始 `24`，按每 `6` 个结果在 `16–32` 间动态调整。支持「选最快」「补测」「取消测速」与按延迟排序。
- **实时流量与曲线**：每秒刷新经过内核的下载/上传速率，绘制最近 30 秒流量曲线与运行时长。
- **多格式订阅与单节点**：支持 HTTPS 订阅及单个 SOCKS5 节点（`socks://` / `socks5://`），兼容 sing-box JSON、Clash YAML（`proxies`）及 Base64/明文分享链接（SS、VMess、VLESS、Trojan、Hysteria2 等）。支持识别订阅专用节点 DoH 解析（`proxy-server-nameserver`），运行时添加新订阅不中断当前连接。
- **流量与有效期**：解析 `Subscription-Userinfo` 响应头及订阅内用量提示，自动刷新缺失或超过 30 分钟的用量数据。
- **精细化直连规则**：内置离线国内规则库（`geosite-cn.srs` / `geoip-cn.srs`）、钉钉直连（含专属钉钉），支持自定义排除应用（`.exe` 文件名）和排除域名（子域名、`*关键词*`、`regex:` 正则），保存前由 `sing-box check` 校验。
- **托盘与开机自启**：最小化保留在任务栏，关闭窗口收进系统托盘；可选当前用户登录自启（启动到托盘，不自动开启代理）。异常退出后保留恢复记录 `%LOCALAPPDATA%\LumaProxy\restore.json`，下次启动可提示恢复系统代理。
- **零外部构建工具链**：直接使用 Windows 自带的 .NET Framework `csc.exe` 编译，构建脚本按 SHA-256 校验依赖包与离线规则库。

## 项目结构

```text
.
├── App.cs                 # 主窗口生命周期、托盘图标、导航、状态/流量曲线与测速调度
├── Pages.cs               # 订阅管理、链接导入/编辑、直连规则与设置页
├── Profiles.cs            # 订阅下载、多格式解析、SOCKS5 链接、用量统计与配置持久化
├── Engine.cs              # sing-box 配置生成、进程托管（Job Object）、系统代理接管/恢复与流量读取
├── Latency.cs             # 复用连接 HTTPS 延迟探测与自适应并发窗口
├── Startup.cs             # Windows 当前用户开机自启快捷方式管理
├── Checks.cs              # 本地自检、单元/回环测试与界面渲染预览生成
├── Shell.xaml             # WPF 主界面布局与控件样式
├── Luma.ico               # 应用图标
├── build.ps1              # 下载依赖、校验 SHA-256、编译输出到 ../Portable-v2 及可选测试
├── Rules/
│   ├── geosite-cn.srs     # 离线国内域名规则集（sing-box 二进制格式）
│   ├── geoip-cn.srs       # 离线国内 IP 规则集（sing-box 二进制格式）
│   └── Rules.NOTICE.md    # 离线规则集来源、固定提交与许可说明
├── YamlDotNet.LICENSE.md  # YamlDotNet 许可证
├── Preview.png            # 连接页预览截图
├── Preview-Direct.png     # 直连规则页预览截图
└── Preview-Settings.png   # 设置页预览截图
```

## 快速使用

1. 运行 `Luma.exe`（需要 **Windows 10/11 x64** 与 **.NET Framework 4.8**）。
2. 点击「导入链接」，粘贴可信的 HTTPS 订阅地址或单个 `socks://` / `socks5://` 节点链接。程序不会自动连接。
3. 点击「全部测速」，有可用结果后可点击「选最快」或手动选择节点；「补测」仅重试未测或失败的节点（单节点超时从 `8` 秒放宽至 `12` 秒）。
4. 选择分流模式与连接方式，点击「开启代理」。

### 常用说明

- **SOCKS5 单节点**：支持 `socks://Base64(用户名:密码)@主机:端口`、`socks5://用户名:密码@主机:端口` 和免认证 `socks://主机:端口`，末尾可加 `#名称`。特殊字符请做百分号编码。SOCKS5 本身不加密认证信息，请仅在可信网络中使用。
- **连接方式注意**：
  - *系统代理*：仅供遵循 Windows 系统代理的应用使用。若已有非本机代理、分协议代理或 PAC，轻舟不会覆盖，可改用「仅本地」。若端口被占用，会优先尝试 `17890` 并提示可用端口。
  - *虚拟网卡（TUN）*：需要管理员权限，每次启动程序后需重新选择；接管路由但保留原有系统 DNS，并排除常用私网段。
  - *仅本地*：仅监听 `127.0.0.1` 的混合代理端口，不修改系统代理。
- **分流优先级**：直连模式 → 私有 IP → 钉钉及排除应用 → 排除域名 → 全局模式 → `.cn`/`.local`/`.lan`/`localhost` 与国内离线规则库。
  - 排除域名支持 `example.com`（含子域）、`*keyword*`（关键词匹配）、通配符与独占一行的 `regex:` 正则表达式。
  - 排除应用按 `.exe` 文件名匹配（忽略大小写），不包括路径。
- **节点专用 DNS**：当订阅兼容配置提供合法 HTTPS `proxy-server-nameserver` 且节点列表匹配时，仅用该 DoH 地址解析节点服务器域名，其余域名仍走本地 DNS。
- **启动与迁移**：
  - 右键系统托盘图标选择「退出轻舟」即可取消测速、断开连接、恢复系统代理并退出。
  - 退出后复制整个便携目录（含 `Data\profiles.json`）即可迁移。迁移、移动或删除前请先关闭「开机自启」。

> [!WARNING]
> 订阅链接、节点凭据及应用设置以**明文**保存在程序目录下的 `Data\profiles.json` 中，请勿将包含个人 `Data` 目录的副本分享给他人。

## 从源码构建与测试

在 PowerShell 中进入源码目录执行：

```powershell
# 仅构建，产物输出到同级的 ..\Portable-v2 目录
.\build.ps1

# 构建并运行本地自检套件（Checks.cs）
.\build.ps1 -Test
```

`build.ps1` 会自动下载以下依赖并按 SHA-256 校验，随后使用 `%windir%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 编译：

- `sing-box` 1.14.9 (`windows-amd64`)
- `Newtonsoft.Json` 13.0.4
- `YamlDotNet` 16.3.0
- 本地 `Rules\geosite-cn.srs` 与 `Rules\geoip-cn.srs` 哈希校验

## 局限与已知边界

- 订阅解析不支持复杂插件、YAML 锚点、嵌套订阅或订阅脚本，也不会照搬订阅自带的分组、路由与 DNS。
- 仅本地模式下不会改写 Windows 系统代理例外列表；应用级规则匹配取决于 Windows 提供的进程信息。
- 内置离线 `.srs` 规则库为固定快照，客户端不会自动下载更新。

## 组件与许可

- [sing-box 1.14.9](https://github.com/SagerNet/sing-box/releases/tag/v1.14.9)：GPLv3（详见发行包 `LICENSE`）。
- [sing-geosite](https://github.com/SagerNet/sing-geosite) & [sing-geoip](https://github.com/SagerNet/sing-geoip)：固定快照及 MaxMind GeoLite2 / v2fly 声明见 [Rules/Rules.NOTICE.md](./Rules/Rules.NOTICE.md)。
- [Newtonsoft.Json 13.0.4](https://github.com/JamesNK/Newtonsoft.Json)：MIT（构建时随包复制 `Newtonsoft.LICENSE.md`）。
- [YamlDotNet 16.3.0](https://github.com/aaubry/YamlDotNet/tree/v16.3.0)：MIT（见 [YamlDotNet.LICENSE.md](./YamlDotNet.LICENSE.md)）。
