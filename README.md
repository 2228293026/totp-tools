# TotpTools

TotpTools 是一个 Windows 桌面工具箱，可生成两步验证（2FA）验证码、从二维码导入 TOTP 密钥、批量处理账号条目，以及转换 Cookie 格式。它也提供 Microsoft 邮件读取、Facebook 账号状态查询和 ChatGPT Token 管理。

## 下载与使用

从 [GitHub Releases](https://github.com/2228293026/totp-tools/releases/latest) 下载 `TotpTools-*.exe`。这是 Windows x64 单文件版，双击即可运行，无需安装 .NET。

生成验证码时，在「2FA 验证码」页粘贴 Base32 密钥。手里有二维码图片时，切换到「扫码导入」页，选择或拖入图片即可。页面会显示当前验证码及其剩余有效时间。

## 功能

| 功能 | 说明 |
| --- | --- |
| 2FA 验证码 | 按 RFC 6238 生成 TOTP，支持 6 位和 8 位验证码，可设置周期及 HMAC-SHA1、SHA256 或 SHA512。 |
| 扫码导入 | 从本机二维码图片读取 TOTP 设置并生成验证码。 |
| 批量解析 | 每行输入一条记录，支持 `otpauth://` 链接、单横线或四横线分隔的账号条目，以及竖线分隔格式。结果表显示掩码后的密钥和当前验证码。 |
| Cookie 转换 | 在 Netscape `cookies.txt` 和 JSON 数组之间转换，也可输出 `Cookie` 请求头。 |
| 邮件读取 | 使用匹配的 Refresh Token 和 Client ID，通过 Microsoft Graph 读取最近 10 封邮件的发件人、主题和时间。 |
| 账号存活 | 通过 Facebook 头像接口查询 UID。占位头像显示为「无法判定」，不能用来确认账号已注销。 |
| ChatGPT Token | 使用 Edge 或 Chrome 完成浏览器登录，支持刷新、复制和导出访问令牌。 |

## 本机处理与联网

TOTP 计算、二维码解码、批量解析和 Cookie 转换可以离线使用。邮件读取连接 Microsoft，账号查询连接 Facebook，ChatGPT 登录和令牌刷新连接 OpenAI。

ChatGPT 登录默认使用程序旁的 `browser-profile/` 保存浏览器会话。勾选「使用临时浏览器」后，每个账号都使用独立的临时浏览器配置。

登录超时会停止本次批量登录，浏览器窗口会保留。重新登录前请手动关闭该窗口；如使用临时浏览器，请保持 TotpTools 运行，以便浏览器关闭后清理临时配置。令牌续期不打开浏览器。导出的 Token 文件包含明文访问令牌。

ChatGPT Token 页默认勾选「记住账号资料和 Token」。程序会将邮箱、密码、TOTP 密钥以及已取得的 access token 和可用的 refresh token 加密保存在运行目录旁的 `account-data/` 文件夹中。加密数据仅能由保存时的 Windows 用户账户解密。每次保存会按邮箱合并账号，保留本次输入之外的账号。取消勾选会删除本机保存的数据。启动时会恢复账号资料和已保存的 Token。登录按钮旁的「使用 HTTP 登录（参考 GPT号池）」会用密码、TOTP 和 PKCE 直接完成 OpenAI 平台授权，并在写入结果前请求 Codex models 接口验证 access token。

## 从源码构建

在 Windows x64 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，克隆仓库后在根目录运行：

```powershell
.\Build-SingleExe.ps1
.\dist\TotpTools.exe
```

构建脚本默认输出到 `dist\`。也可以通过 `-Output` 指定其他目录。

如果希望程序在登录 Windows 时打开，可运行 `.\Install-Service.ps1`。脚本会为当前用户创建启动快捷方式，无需管理员权限。`.\Install-Service.ps1 -Remove` 会移除快捷方式并关闭正在运行的 TotpTools。

## 运行测试

```powershell
dotnet test .\totp-tools.Tests\TotpTools.Tests.csproj
```

- [`src/TotpTools.Core/`](src/TotpTools.Core/)：TOTP、二维码解码、Cookie 转换和 ChatGPT 登录逻辑。
- [`src/TotpTools.Win/`](src/TotpTools.Win/)：WinForms 界面。
- [`totp-tools.Tests/`](totp-tools.Tests/)：RFC 6238 测试向量、二维码图片及其他单元测试。

## 许可证

本项目采用 [MIT 许可证](LICENSE)。第三方依赖使用各自的许可证。
