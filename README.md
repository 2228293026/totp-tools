# TOTP 工具箱（C# WinForms 单文件版）

2fa.fun 那几个工具的本地重写。目标不是复刻页面，而是把**数据留在自己机器上**，
并且做成一个双击就能用的 Windows 程序——**没有服务器、没有端口、没有浏览器标签页**。

- 界面：WinForms（.NET 10，`net10.0-windows`）
- 产物：单个 `TotpTools.exe`，47 MB，自带运行时，**不往 `%TEMP%` 解压任何东西**
- 测试：75 个单元测试，含 RFC 6238 官方向量与真实二维码图片

## 为什么不是网页

第一版我用 ASP.NET Core 做了网页，理由是 HTML 写界面快。那是偷懒，不是需求。
一个本地 TOTP 工具不该让你开浏览器、记端口、常驻一个后台服务。所以重构成
**Core 类库 + WinForms 主程序**：算法、解析、二维码解码全部原样复用，只换了外壳。
75 个测试一行没改，说明逻辑层没有退化。

## 运行

从源码构建需要 Windows x64 和 .NET 10 SDK。在仓库根目录执行：

```powershell
.\Build-SingleExe.ps1
.\dist\TotpTools.exe
```

复制到任何 Windows x64 机器上双击即可，不需要装 .NET。

开机自启（不需要管理员权限）：

```powershell
.\Install-Service.ps1            # 构建 + 加启动项
.\Install-Service.ps1 -SkipBuild
.\Install-Service.ps1 -Remove    # 取消自启
```

重新构建单文件：

```powershell
.\Build-SingleExe.ps1
.\Build-SingleExe.ps1 -Output D:\Tools
```

## 功能

| 功能 | 原站做法 | 这里 | 说明 |
|---|---|---|---|
| 2FA 验证码 | 浏览器本地算 | ✅ | RFC 6238 TOTP，SHA1/256/512，6/8 位，实时倒计时 |
| 批量解析 | 浏览器本地算 | ✅ | 支持 `otpauth://` 与竖线格式，密钥打码 |
| 扫码导入 | 无 | ✅ 新增 | 选择或拖入图片，直接出码 |
| Cookie 转换 | **上传到服务端** | ✅ 改本地 | 原站 POST 给 PHP，这里不出进程 |
| 微软邮件 | **Refresh Token 上传** | ✅ 改直连 | 直连 Microsoft Graph，无第三方 |
| 账号存活 | 浏览器请求 | ⚠️ 改了判定 | 原判据会误杀，见下 |

ChatGPT Token 页也支持通过浏览器完成登录、刷新 Token 和导出结果。导出的文件包含登录凭证，请勿提交到仓库。

### 账号存活检测的判据问题

原站逻辑是“返回灰头像 = 已封”，实测不成立：

```
uid=20531316728     state=live      真实头像
uid=4               state=unknown   灰头像（扎克伯格，账号正常）
uid=999999999999999 state=missing   HTTP 400，不是有效用户
```

未公开头像的正常账号也会返回灰头像，所以这里分三态：`存活` / `无法判定` / `不存在`。

## 算法

TOTP 不是“查询”，是确定性哈希。同一密钥 + 同一 30 秒窗口，任何实现算出的 6 位数都相同：

```
1. Base32 解码密钥
2. counter = floor(unixSeconds / period)，8 字节大端
3. HMAC(算法, 密钥, counter)
4. offset = 最后一字节 & 0x0F
   code = (h[offset]&0x7F)<<24 | h[offset+1]<<16 | h[offset+2]<<8 | h[offset+3]
5. code % 10^digits，补零
```

RFC 6238 附录 B 的种子**不是**同一个：SHA1 用 20 字节，SHA256 用 32，SHA512 用 64
（都是 `"12345678901234567890"` 重复截断）。用 SHA1 的种子去验 SHA256 会得到
看似合理但全错的结果，`Tests.cs` 里对这一点有注释。

## 测试

```powershell
dotnet test .\totp-tools.Tests\TotpTools.Tests.csproj
```

75 个测试：

- RFC 6238 SHA1 / SHA256 / SHA512 全部官方向量（6 个时间点 × 3 算法）
- 6 位码是 8 位码的尾数、窗口边界、倒计时
- Base32 大小写/空格/填充容错，拒绝 `me@example.com`、`1000000000000001` 这类非密钥
- `otpauth://` 解析（issuer 前缀与参数两种写法）、竖线格式乱序取密钥
- **8 字符无标注字段不被误当密钥**（`password` 也能通过 Base32 解码，靠长度拦）
- Cookie 三格式互转、HttpOnly 的 `#HttpOnly_` 前缀、往返一致
- 二维码：PNG / JPEG / 旋转 90·180·270 / 反色 / 小图大画布 / 无码图 / 非图片 / 空文件

## 目录

```
src/TotpTools.Core/          可复用逻辑（无 UI 依赖）
  Totp/Base32.cs             RFC 4648 base32
  Totp/TotpGenerator.cs      RFC 6238 TOTP
  Totp/OtpAccountParser.cs   otpauth:// 与竖线格式
  CookieConverter.cs         Cookie 格式转换
  QrDecoder.cs               二维码解码（ZXing + GDI+）
src/TotpTools.Win/           WinForms 主程序
  MainForm.cs                六个标签页
  Program.cs                 入口
Build-SingleExe.ps1          构建单文件 exe
Install-Service.ps1          登录自启
totp-tools.Tests/            75 个测试 + QrGen 生成器
dist/TotpTools.exe           最终产物
```

## 为什么单文件不解压

原生库会让 .NET 单文件把 dll 解压到 `%TEMP%\.net`。第一版用 SkiaSharp 解码二维码，
就因此解压 12.7 MB。改用 **GDI+**（Windows 自带 `gdiplus.dll`）把图片转成像素，
再交给 ZXing 的纯托管解码核心，原生库就消失了。

代价是只支持 Windows——考虑到目标是 Windows 桌面程序，这个取舍成立。

验证方式是把 exe 单独复制到空目录、清空 `%TEMP%\.net` 后启动：

```
folder: TotpTools.exe
title='TOTP 工具箱'
%TEMP%\.net:  NOTHING EXTRACTED
```

## 已知边界

- 邮件读取需要与 refresh_token 配套的 client_id，Azure 应用的权限决定能否读信。
  **这条路径没有用真实令牌验证过**，只有代码路径确认。
- 存活检测只做了 Facebook；原站的 Instagram / Threads / TikTok 接口各不相同，未迁移。
- 界面是功能优先的布局，没有做主题和图标。

## 开源协议

本项目采用 [MIT 协议](LICENSE)。第三方依赖保留各自的许可证。
