# BackDesk

A separate Windows workspace for AI agents.

BackDesk 将 Cua Driver 接入 Windows 子桌面，并提供按需打开的本机监视器。
当前为 0.1.10 实验版，聚焦单个桌面的连接与生命周期。

解压完整便携包后，双击 `BackDesk.exe` 打开监视器。包内包含 .NET 运行时和固定版本的 Cua Driver，无需另外安装运行时。请保留 `driver/` 和其他随附文件。

监视器右上角的放大镜图标可允许小桌面等比放大到查看区域，开启时高亮；初始关闭，并记住上次选择。悬停可查看提示。它只调整本地画面，不改变子桌面分辨率；当前系统不支持时按钮不可用。

首次使用前，在管理员终端运行 `BackDesk.exe enable`；如果提示需要重新登录，请保存工作，完整注销 Windows 后再登录。锁屏或重启 AI 客户端不能替代注销。

监视器右上角可复制 MCP 配置，也可以在 PowerShell 中生成：

```powershell
.\BackDesk.exe config | Out-Host
# 通用 MCP JSON
.\BackDesk.exe config --json | Out-Host
```

将生成的配置加入自己的 MCP 客户端。注册后，客户端会启动轻量 MCP 进程；初始化和工具发现不会创建桌面。首次实际调用 Cua 工具或调用 `backdesk_start` 才会尝试建立桌面。无需提前打开监视器。

| 操作 | 行为 |
|---|---|
| 打开监视器 / `backdesk_show` | 显示已有宿主窗口，不创建子桌面 |
| 启动 / `backdesk_start` | 建立或复用受管理的子桌面 |
| 接管 / 交还 | 在只读观看与人工输入间切换；接管时拒绝 AI 输入 |
| 关闭或最小化监视器 | 回到只读；后台宿主继续运行 |
| MCP 断开 | 释放该连接的代理与操作权，保留宿主和桌面 |
| 结束 / `backdesk_stop` | 注销受管理子桌面，关闭其中的应用 |
| 托盘“结束桌面并退出” / `quit` | 注销子桌面并退出宿主 |

手动结束后，必须再次明确启动。注销会丢失未保存的应用状态；保存到磁盘的文件仍保留。首版不自动按空闲时间注销。

MCP 重连保留应用现场，但 Cua 的工具会话和控件引用属于原连接。重连后使用新的工具会话并重新观察窗口，不能复用旧控件索引或将旧会话标签当作恢复凭证。

其他命令：

```powershell
.\BackDesk.exe status | Out-Host
.\BackDesk.exe doctor | Out-Host
.\BackDesk.exe prepare-input | Out-Host
.\BackDesk.exe start | Out-Host
.\BackDesk.exe stop | Out-Host
.\BackDesk.exe quit | Out-Host
```

连接始终关闭系统原生凭据弹窗。无法自动登录时，打开监视器，在应用内输入当前 Windows 账户的账户密码；PIN 不适用于这个密码字段。可选择“记住密码并自动登录”，确认子桌面登录成功后由 Windows 凭据管理器保存在当前用户下；设置中可“忘记密码”。不勾选时只用于本次登录。后台请求不会主动弹出登录窗口，也不会在失败后循环尝试密码。

登录后最多等待 15 秒取得首次画面；组件或画面暂不可用时保留已完成的登录，可通过“启动”重试。密码不会进入 MCP 请求、命令行、普通配置或日志。诊断和状态文件位于 `%LOCALAPPDATA%\BackDesk\`，包含按进程记录的日志和最近一次启动失败的阶段。

验证状态：Windows 11 Pro（build 26300）上已完成子桌面截图、临时测试窗口输入与点击、重复启动复用、MCP 断开重连保留现场，以及结束后注销和进程清理。输入样例中主桌面的鼠标和前台窗口保持不变。Windows 登录方式会影响默认自动认证，必要时使用应用内的账户密码登录；完整的账户组合兼容性仍需实测。Windows 10 为兼容目标，尚未实测。

同一登录环境只管理一个子桌面。首版同时只接受一个桌面操作，冲突直接返回 `busy`。子桌面共享 Windows 账号和系统配置，不提供虚拟机级隔离。

新建子桌面时，默认尽量跳过 Explorer 的常规自启动程序；复用已有桌面时不补做清理，之后仍可主动打开需要的软件。这是实验性兼容处理，依赖 Windows 内部行为，不能保证覆盖所有软件。它只创建目标子会话的临时状态标记；正常结束时清理本次创建的空标记，已有状态保持原样。进程被强制终止时可能保留临时会话状态，直到对应用户注册表卸载。需要关闭此功能时，可在该环境的 `settings.json` 中设置 `skipStartupApps` 为 `false`，并在下次新建子桌面时生效。

初始化在首帧之后、报告就绪之前，优先选择当前语言中已启用的 Windows 系统输入法或键盘布局。当前已使用系统配置时保留原选择；没有合适候选或切换未确认时，保持或尝试恢复原输入法。此操作只作用于子桌面的当前输入状态；不会安装或启用输入法，也不修改账户的默认输入法配置。MCP 状态的 `inputMethod` 字段报告处理结果；无法确认恢复时会明确标记。相同子桌面的重连不会重复切换，可在 `settings.json` 中设置 `preferSystemInputMethod` 为 `false`，供下一次初始化使用。

`prepare-input` 对已经就绪、处于只读模式的受管理子桌面显式重试输入法准备，返回 JSON 结果；它不会新建或注销桌面。跨语言真实环境和新登录时的输入法回退仍需更多实测，不保证所有输入法兼容问题都能通过切换解决。

从源码构建需要 Windows x64 和 .NET 10 SDK：

```powershell
dotnet build BackDesk.slnx
dotnet run --project tests/BackDesk.Checks
.\scripts\package.ps1
# 下载受限时，可仅为组件下载指定代理：
.\scripts\package.ps1 -ProxyUrl http://127.0.0.1:7890 -OutputDirectory artifacts\BackDesk-local
```

打包脚本校验锁定的 Cua 压缩包和可执行文件，生成包含运行时的目录、ZIP 和 SHA-256 文件。输出目录必须尚不存在。依赖与上游声明见 [NOTICE](NOTICE) 和 [third-party/](third-party/)；Cua 固定版本见 [component lock](components/cua-driver.lock.json)。

## 致谢

感谢 [cua-child-mcp](https://github.com/LexaTang/cua-child-mcp) 项目及其作者 [LexaTang](https://github.com/LexaTang) 的开源贡献与分享。

Created by [seal++](https://github.com/sealpp).

Licensed under [GNU AGPL v3.0 only](LICENSE).
