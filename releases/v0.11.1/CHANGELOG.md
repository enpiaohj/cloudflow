# CloudFlow v0.11.1

发布日期：2026-11-29

## 版本概述

修复版本：Azure 要求多重身份验证（MFA）时，写操作持续失败且应用内无法处理。没有独立 Build Number。

## Fixed

- Azure 以 `401 RequestDisallowedByAzure`（声明质询 `insufficient_claims`）拒绝写操作时（常见于重装系统或重新添加账户之后）：
  - 任务错误改为可读的中文提示，并弹出「需要验证身份」对话框。
  - 个人账户用设备码、工作或学校账户用系统浏览器完成验证；验证后清除该账户的令牌缓存，无需重启。不会自动重做写操作。
  - 验证时登录成其他账户会被拒绝并移除该登录。
- 改端口、删除规则、电源与规格操作、磁盘快照失败时不再显示整段 HTTP 响应，只显示 Azure 返回的错误代码与说明（说明可能为英文）。
- 识别新版 Azure CLI 的设备码登录网址 `login.microsoft.com/device`。

## Verification

- `dotnet build CloudFlow.sln -c Release -t:Rebuild -m:1`：0 警告、0 错误。
- `dotnet test CloudFlow.sln -c Release --no-build -m:1`：640 项通过（Core 101、Operations 59、Azure 279、App 78、Terminal 123）；其中 635 项不属于 Integration 分类。部分 Integration 用例缺少真实环境时直接返回，不能据此声称真实 Azure 联调通过。新增 10 项覆盖质询解析与隔离、重新验证的 CLI 参数与缓存失效、选错账户处理，以及经完整 ARM SDK 管道（模拟传输层）收到质询时只请求一次并得到可读错误。
- 正式单文件 EXE 启动验证：FileVersion 0.11.1.0，主窗口创建、进程响应正常、无新增崩溃日志；验证后关闭该测试进程。
- 真实环境（个人账户）：开发中用 Azure CLI 带同一质询、对 `management.azure.com` 手动重新登录后，改端口由失败变为成功；修复版之前的任务记录中有 4 次改端口成功。用户试用开发构建后确认可以发布。
- 发布平台：Windows x64，self-contained、single-file；不裁剪程序集，不包含本机 appsettings.json。

## 未执行

- **应用内「需要验证身份」对话框与验证流程未在真实账户上触发过**（发布前的登录已通过验证，Azure 未再发出质询）。
- 工作或学校账户（MSAL）的重新验证未实测。
- 电源、规格、磁盘快照、删除规则的真实写入未执行。
- 未进行代码签名。

## Known Issues / Limits

- 若应用内验证后仍被拒绝，可在设置中移除账户后重新添加；仍失败时请保留任务详情用于排查。
- 验证提示只在写操作任务因质询失败时弹出；读取数据遇到质询时不会弹出。
- 其余限制同 v0.11.0（首次读取需拉起 `az`、清单单次最多 1000 条、Windows 图标缓存等）。

## 安装与升级

- Windows 10 19041 或更新版本，x64。下载 `CloudFlow-v0.11.1-win-x64.exe` 或同名 ZIP；自包含 .NET 运行时。SSH 终端需要 WebView2 Runtime；个人账户 Azure CLI Runtime 按需下载。
- 从托盘退出旧版后启动新版，本地账户 / 设置 / 任务 / SSH 凭据保留；数据格式无变更。
- 回退：退出新版，运行 v0.11.0 产物（GitHub Releases 可下载）。两版共用同一份本地数据，格式兼容。

## Git 与快照

- Tag：`v0.11.1`，指向发布提交（快照随同一提交入库，避免自引用 SHA）；代码修复提交 `fd25a45`。
- `source/` 与 `CloudFlow-v0.11.1-source.zip` 内容一致，不包含 .git、旧 releases、依赖 / 编译输出、Runtime、本机配置或用户数据。
- 产物以 SHA-256 校验；二进制与源码压缩包不进入 Git history，交付走 GitHub Releases。
