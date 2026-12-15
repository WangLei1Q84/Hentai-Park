# Windows 工程与开发说明

[开发说明入口](../DEVELOPMENT.md) · [Windows 设计准则](../design/WINDOWS.md) · [公共设计准则](../DESIGN.md) · [插件协议](../SOURCE_API.md)

## 环境与目录

Windows 原生客户端位于 `clients/windows`，采用 **.NET 10（C#）+ Windows App SDK（WinUI 3）** 单解决方案模块化架构，不修改根仓库 Flutter/Android 构建链。

- 工具链：.NET SDK 10.0+、Windows 10 SDK（10.0.19041.0+）、Node.js 22+（用于契约生成与资产同步）、Rust、Python、目标架构的 MSVC C++ 工具、Microsoft Edge WebView2 Evergreen Runtime。生成安装程序还需要 Inno Setup 6。
- 唯一共享事实源：`assets/public-contract.json`、`assets/runtime/park_runtime.js`、`assets/sources/*.js`、`assets/i18n/*.json`、`assets/tag_translations/`、`assets/worldbook_terms/` 与根 `pubspec.yaml` 版本号。`clients/windows/assets/` 为构建期同步副本，已在 `.gitignore` 中忽略，不纳入版本控制。

| 目录 | 职责 |
| --- | --- |
| `clients/windows/scripts/` | 契约代码生成、共享资产同步（`sync-assets.mjs`）与八语言文案静态校验（`check-localizations.mjs`） |
| `clients/windows/locales/` | Windows 桌面补充界面文案（八语言同步，与根 `assets/i18n/` 叠加生效） |
| `clients/windows/src/Park.Core/` | 公共契约、领域模型、八语言国际化、12 领域 `AppSettings`、内容屏蔽匹配器、白名单 `Diagnostics` 与 `DesktopShutdown` |
| `clients/windows/src/Park.Library/` | 对齐 Android Schema v7 的 SQLite WAL 书库、串行写入队列、进度合并、换源迁移、三级并发下载协调器与 `.parkbak` 流式备份互通 |
| `clients/windows/src/Park.Engine/` | 公网 IP/TLS SNI 校验网络栈、按源分区 Cookie、密码学与图片 AES-CBC 解密、WebView2 多 Profile 隔离宿主及站点交互 |
| `clients/windows/src/Park.Native/` | 为 Windows 生成并封装 Rust 绑定，管理窗口进度请求与播放会话的寿命 |
| `clients/windows/src/Park.App/` | WinUI 3 现代桌面界面（Mica Alt / Acrylic 暖调主题、沉浸标题栏、多标签与画中画、全品类浏览/阅读/播放/酒馆视图、Windows Hello 与防截屏桥接） |

## 构建与检查

在仓库根目录执行以下命令（PowerShell）：

```powershell
node 'clients/windows/scripts/sync-assets.mjs'
node 'clients/windows/scripts/check-localizations.mjs'
dotnet build 'clients/windows/src/Park.App/Park.App.csproj' -c Release
```

生成便携目录（Unpackaged 自包含部署，`WindowsPackageType=None`）：

```powershell
dotnet publish 'clients/windows/src/Park.App/Park.App.csproj' -c Release -r win-x64 -o 'clients/windows/publish/win-x64'
```

使用统一打包脚本输出便携包与用户态安装包至被忽略的 `test/distribution/`（连带 `.sha256` 校验摘要）：

```powershell
node 'clients/windows/scripts/package-release.mjs' package x64
```

本机未安装 Inno Setup 6 时，可附加 `--skip-installer` 仅验证便携 ZIP 打包。

## 发布流水线

- `.github/workflows/windows-ci.yml`：仅供 `workflow_call` 调用，在 `windows-latest` 执行共享资产同步、八语言文案扫描与 WinUI 3 Release 编译检查。
- `.github/workflows/windows-release.yml` 由主发布工作流调用。推送对应版本标签后，Windows 检查通过即构建 x64 和 ARM64 安装程序、便携 ZIP 及校验文件，由主流程与移动端产物一起上传。每个目标独立构建对应架构的 `park_ffi.dll`。打包前核对主程序和核心 DLL 的 PE 架构。
- 代码签名：`release` 环境同时配置 `WINDOWS_PFX_BASE64` 与 `WINDOWS_PFX_PASSWORD` 时自动对主程序与安装包执行 SHA-256 Authenticode 签名及校验，结束后在 `always()` 步骤销毁 `test/signing/` 临时证书材料；部分缺失直接失败，完全未配置时输出带 `-unsigned` 标识的分发包。

## 运行机制与安全边界

- **插件沙箱与多 Profile 隔离：** 每个插件运行于独立的离屏 InPrivate WebView2 实例与虚拟来源 `https://<source>.source.park.invalid/`，启用 `default-src 'none'` CSP 并拦截全部浏览器网络请求，仅通过受控 `postMessage` 访问归属锁定的 `Park.__native` 桥。站点人工验证和网页视频分别使用一次性无痕 Profile，在线游戏使用加载前强校验名称的 `park_game_<sha256>` 持久 Profile。
- **站点验证：** WinUI 的目录与详情请求经过插件桥和托管 HTTP 客户端。需要交互时由用户操作原站页面，见[人工验证与读取恢复](#人工验证与读取恢复)。
- **网络、媒体代理与隐私：** 原生请求与 `127.0.0.1` 随机令牌媒体代理均校验公网 DNS 地址与原域名 TLS 证书，按顺序保留 DNS 应答中的可用地址。直连经过本机 TUN 时保留 Fake-IP 兼容；显式 HTTP/HTTPS 代理必须先在本机解析到真实公网 IP，再以固定 IP 发出 CONNECT，TLS 仍验证原域名。显式代理不使用远端域名解析，也不接受 Fake-IP；仅支持远端 DNS 或仅返回 Fake-IP 的配置需要调整 DNS。直接输入的 IP 不享受 fake-ip 例外，跨源重定向自动剥离认证头且停止注入源 Cookie。酒馆 API 密钥经 Windows DPAPI 加密保存；防截屏使用 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`；自动诊断严格执行字段与文案键白名单。
- 第三方插件以安装记录的完整声明作为网络、Cookie、图片和账号权限依据；脚本载入前验证摘要，在初始化前后核对声明。缺少声明的旧下载插件停止执行，可从原清单原位重装，保留账号状态与书库；不把重新探测的声明自动升级为权限。
- 站点管理可从用户指定的 HTTPS 清单选装第三方插件并检查已装插件的更新。安装时检查脚本标识、版本和最低客户端版本。仅从原清单更新同名插件，批量卸载前列出受影响的第三方站点。
- **数据与备份互通：** 默认数据位于 `%LOCALAPPDATA%\HentaiPark`（可执行文件同级存在 `portable.flag` 时使用 `./data`）。`park.db` 与 `.parkbak`（`version: 1`）保持与 Android 双向兼容合并；跨平台未知设置键原样保留，本机导出目录登记 `export_directories.json` 不进入备份。

## 测试与验证约束

- 所有单元测试、集成测试工程、冒烟脚本、截图及测试产物统一置于根目录 `test/windows/` 下，受根 `.gitignore` 的 `/test/` 规则保护，严禁跟踪或提交。
- 静态编译与单元测试通过不代替真实站点请求验证及 [Windows 设计准则](../design/WINDOWS.md#windows-界面验收边界) 规定的双组合场景（`1440×900` 标准桌面与 `800×720` 大字号分屏）真机运行验收。

## 人工验证与读取恢复

发现页书架、站点列表及翻页、站内与聚合搜索、作品与资料详情读取失败时，明确的挑战文档或具有 `network.confirmation` 规则的站内访问确认可显示“去验证”。仅处理单次同源 HTTPS 443、无请求体的 GET 或 HEAD。普通 403、限流、封禁、登录或付费限制不触发此流程。原请求先结束，聚合搜索不占用其他站点的并发名额。

用户已在应用入口确认成年后，可在当前窗口的独立 WebView2 中手动处理。主框架只允许验证页同源导航，子框架及资源可额外使用 `https://challenges.cloudflare.com`。验证页和挑战资源先校验域名及 DNS 结果，允许已授权域名经系统代理解析到 fake-ip 段，仍拒绝直接 IP 地址及内网目标。浏览器沿用请求的用户代理和本站 Cookie，不开放插件桥、下载或新窗口。点击“完成并重试”后检查主文档成功加载、挑战消失及站点声明的就绪元素和必要 Cookie。仅合并当前站点范围内的 Cookie 变动。取消、离开、切换标签、清除会话、停用站点、锁定或退出会终止交互。

通过后仅允许同一插件、同一方法、同一地址重读一次，保留搜索条件、分页和其他站点的结果。原站仍可能拒绝读取，此时展示失败结果，用户可自行重试。登录、上传、回复和其他写操作不通过该流程重放。

## 站点图片与阅读

封面、正文插图、缩略图和漫画原页使用运行时插件的图片配置。直接从历史或收藏打开时，Windows 按需读取同一版本的插件清单。仅合并允许的公开请求头，页面声明可覆盖站点默认值。图片经过 20 MiB 上限检查、必要的 AES 解密与格式检查后才写入站点分区缓存。

章节只有图片标识时，阅读器与下载任务按需调用原站同版插件的 `resolveImage`。若首次返回非特权高端口的 HTTPS 节点，不连接该节点，请插件换一个地址。换图与响应 403、404、410 时的地址刷新共用一次机会，最终仍只允许 HTTPS 443。

声明 `imageNetwork.mode = browser` 的站点优先使用原生取图。原生返回 403 或无效图片时，只有明确授权且与图片来源同源的请求才可使用 WebView2。成功后在本次运行中按站点和主机记住取图方式。跨域图片仍使用原生传输。若目录和图片都声明浏览器模式，符合目录来源、无自定义头的公开 GET 可直接使用 WebView2。

上述 WebView2 请求使用隔离的临时无痕环境。宿主只加载本地生成的空白文档，校验目标域和 DNS 结果后只允许向指定地址发送一次请求，禁止跳转，外部图片域不使用站点 Cookie。最终解析和 TLS 连接由 WebView2 或代理完成。原站要求人工验证时仍使用独立的可见验证窗口。

## 图片反搜与请求取消

作品详情收到插件的原站确认请求后，用户可在独立无痕 WebView2 中打开声明域的 HTTPS 页面。首次详情只发出一个同源、无正文的 GET 或 HEAD 时，页面加载成功后可选择重新读取原内容。宿主只允许同一方法、同一地址再次请求一次。取消、注销或离开确认页会结束此次交互。

从发现页选择图片和服务后，WinUI 在内存中解码并重编码为不超过 1,800,000 字节的 PNG。点击开始反搜才调用所选插件。共享核心校验候选格式，展开时读取缓存候选或调用同一插件的续载方法。返回浏览器上传声明的服务需要单独的浏览器交互入口，当前 Windows 界面会提示该项限制。

每次插件调用为 HTTP 桥传入独立的调用标识。换图、换服务、取消或离开页面会撤销该次查询并丢弃晚到结果。清除某个源的会话会撤销该源在途的旧请求，其他源可以继续读取；Cookie 文件按变更顺序写入。

插件的 WebView2 控制器在创建时指定本站运行时专用的 InPrivate Profile，并在载入脚本前核对 Profile 身份。安装预览使用独立的 Profile。

## 视频播放

打开原生视频时，WebView2 从同一插件实例取出运行时清单和一次 `videos` 调用的返回值。Park.Native 把两者、站点标识、代理和系统信任根交给核心。核心校验授权域和请求头，选择线路，为系统播放器提供只在回环生效的会话地址。长 TS 点播按窗转封装为 fMP4。退出播放页会撤销回环地址并取消在途传输，画中画转交沿用原播放会话。

## 既有数据目录

WinUI 将既有数据目录的数据库路径交给 Park.Native。park-storage 在一个事务中把 Windows Schema 7 补齐到 Schema 10；原有下载目录、原始文件与设置沿用。离线漫画从下载任务的目录读取原页清单。左右方向键按本次阅读方向翻页。Page Up、Page Down 在分页模式切换前后页，在条漫中移动当前视口高度的 80%。恢复日志在载入设置和下载前处理，退出写盘失败保留运行时供重试。

桌面小说阅读器以原文 UTF-16 偏移恢复当前段落和行。单栏和双栏使用相同的章节进度，两个段落之间的空行计入偏移，界面缩进不计入。窗口恢复排版时保留原有进度，实际滚动结束后以首个仍可辨读的行中点选取锚点，避免把视口边缘只剩一线的上一段写回。无痕沿用书库的禁写约束。

站点作品卡片和单行列表共用标准 WinUI 按钮，以作品名作为辅助功能名称。键盘焦点和 Enter 走同一条详情导航路径，鼠标中键和快捷修饰键沿用标签页操作。

收藏的“最近阅读”按同一站点与作品的历史时间排序。收藏筛选从本地队列识别已完成的章节，卡片与筛选使用相同的下载状态。媒体类型、站点选择、列数和标记在应用筛选时保存。

收藏的列表和网格布局独立于历史布局。检查当前分类时，WinUI 只向有资格参与检查的分类成员请求详情。单部作品失败后可以重试，其他作品已发现的新章保留。共享书库事务同时登记新章和启用自动下载时的桌面章节任务，多窗口沿用同一把检查锁。手动检查全部收藏后才更新时间戳。

发现页“继续看”和从该页打开的完整历史共用当前分区、维度、媒体与兴趣范围。书库的历史入口可查看全部分类。站点列表只列出范围内有历史的站点。完整历史先按范围、站点及标题或作品编号关键词筛选，再按时间、站点和作品标识分页。应用筛选时从第一页开始，取消时保留原筛选与页码。读取失败时收起旧结果，重试沿用当前范围。

完整历史可切换列表与网格，沿用用户设置的列数并保留当前分页和顺序。历史支持跨页选择，确认删除时列出选中的作品。“清空历史”的确认框列出内容范围与站点，关键词只筛选显示的记录。两个删除入口均按来源、作品与确认前读到的历史时间删除。其他窗口在确认期间更新的记录，以及关联的收藏、章节进度与下载文件均保留。

发现页的“作品资料”列出已启用的 `metadataOnly` 插件。站内列表和搜索按源声明取数，只有资料搜索的站点使用 `metadataSearch`。选择结果后按源内 ID 调用 `metadataDetail`，展示原站返回的标题、编号、封面和资料字段。离开资料页会取消在途的详情读取。

漫画阅读设置可更改背景、页码、调暗和暖色。滤镜位于图像与阅读工具之间，原下载文件不受影响。阅读器在打开时读取已保存的设置，并在显示期间跟随同进程的设置变更。

首次设置的隐私页即时保存防截屏和封面模糊选项。开启防截屏后，当前窗口立即应用系统捕获保护，重新打开隐私页时继续使用已保存的值。
