# DeepSeek CE

Windows 与 Android 桌面/移动客户端，非官方项目。

前端整体使用官方开源项目 [`chat-demo`](https://github.com/deepseek-ai/chat-demo)。Windows 端用 C# / WPF + WebView2，Android 端用原生 Java + WebView，两端只负责窗口宿主、API Key 安全存储和平台账号集成。

> 本项目与 DeepSeek 官方无隶属或背书关系。“DeepSeek”名称、鲸鱼标识与官方界面设计归 DeepSeek 所有，不在本项目的 MIT 许可范围内。

[![安装程序](https://img.shields.io/badge/下载-安装程序-4D6BFE?style=for-the-badge)](https://github.com/ChenMoZhongChen/deepseek-CE/releases)

![欢迎页](docs/screenshots/welcome.png)

## 功能

- 官方 chat-demo 界面：流式回答、深度思考、智能搜索、Markdown / 数学公式 / Mermaid、代码高亮
- 无边框窗口：右上角最小化/最大化/关闭，顶部拖动，四边缩放，双击标题栏最大化/还原
- 会话标题与正文全文搜索
- 平台账号：账户管理页登录、余额显示、15 秒刷新、退出登录
- 用量查询 / 充值：在应用内打开 DeepSeek 平台页面，顶部提供返回栏
- API Key：DPAPI 加密保存在本机，支持修改、复制并清空
- 聊天记录：demo 自带 IndexedDB 持久化
- 会话置顶：左侧会话列表菜单支持「置顶 / 取消置顶」，置顶会话固定在最上方「置顶」分组；Windows 与 Android 各自保存在本机，不跨设备同步
- 系统托盘图标与菜单
- 安装程序 / 卸载程序：深色 WPF 界面，可选保留聊天记录，卸载后校验残留
- Android 10+：同一套 chat-demo、Keystore 加密 API Key、平台登录页、语音输入、拍照/相册/文件、外部分享接收、会话置顶

![账户管理](docs/screenshots/account.png)

![Windows 会话置顶](docs/screenshots/windows-pin.png)

![Android 账户管理](docs/screenshots/android.png)

![Android 外部分享草稿](docs/screenshots/android-share.png)

![Android 会话置顶](docs/screenshots/android-pin.png)

## 技术架构

| 层 | 说明 |
| --- | --- |
| 前端 | 官方 `chat-demo`（React 18 + rspack），构建产物在 `src/DeepSeekChat.App/demo/` |
| 前端源码 | `frontend/`，修改后重新构建并覆盖 `demo/` |
| Windows 宿主 | C# / .NET 10 / WPF / WebView2，虚拟主机 `https://app.deepseek` |
| Android 宿主 | 原生 Java + WebView，拦截 `https://app.deepseek` 提供本地 demo 资源 |
| 流式 | demo 自己的 SSE 解析 + `requestAnimationFrame` 合帧 |
| 数据 | WebView2 IndexedDB / localStorage，位于 `data/webview2` |
| API Key（Windows） | DPAPI 加密的 `data/apikey.bin`，启动时注入脚本覆盖 `Storage`，不写入 localStorage |
| API Key（Android） | Android Keystore AES-GCM 加密保存，注入脚本覆盖 `Storage` |
| 安装 | 自包含单文件安装程序，内嵌应用与卸载器 |

## 环境要求

- Windows 10 / 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/download)（仅构建需要）
- WebView2 Evergreen Runtime（Windows 11 通常已自带）
- Node.js + pnpm（仅修改 `frontend/` 时需要）
- Android 构建：Android SDK 34+、JDK 17+、Gradle 9.5（仓库内含 wrapper）

## 构建

```bat
build.cmd
build.cmd -Publish
run.cmd
```

仓库内已带构建好的 `demo/`，日常构建不需要 Node。

修改前端后重新生成：

```powershell
cd frontend
corepack pnpm install
$env:NODE_ENV = 'production'
corepack pnpm exec rspack build -c rspack.config.ts
Copy-Item dist\* ..\src\DeepSeekChat.App\demo\ -Recurse -Force
```

## 安装程序

已构建的安装包请到 [Releases](https://github.com/ChenMoZhongChen/deepseek-CE/releases) 下载。

也可以从源码构建：

```bat
package.cmd
```

生成：

- `dist\DeepSeekCE-Setup.exe`：自包含单文件安装程序
- `release\DeepSeekCE-src-<version>\` 与 `.zip`：仅含必要源码的发布目录

安装程序特性：

- 默认安装到 `%LOCALAPPDATA%\Programs\DeepSeek CE`
- 需要管理员权限（写入安装目录、创建卸载项）
- 创建开始菜单/桌面快捷方式，写入“应用和功能”卸载项
- 卸载前自动结束正在运行的应用，可选保留聊天记录

## Android（10+）

源码在 `android/`；`app/src/main/assets/demo/` 是从 `frontend/dist` 同步的 chat-demo 构建产物。

```powershell
cd android
gradlew.bat assembleDebug
```

输出：

```text
android/app/build/outputs/apk/debug/app-debug.apk
```

已构建的签名 APK：

```text
release/DeepSeekCE-android-0.1.0.apk
```

- 包名：`com.cn.xjoffice.app.android`
- SHA-256：`ECE1521EC6BBE971B49E9771E8F161C32AD9E6CDCDA5AF1E6CA27C0090456607`
- 签名密钥保存在本地 `K:\keys\deepseek_ce.jks`，不随仓库分发；重新构建 release APK 时请使用同一密钥，否则无法覆盖安装

Android 端说明：

- 最低 Android 10（API 29），目标 API 34
- WebView 拦截 `https://app.deepseek`，从 assets 提供 chat-demo
- API Key 用 Android Keystore AES-GCM 加密保存
- 平台登录在 WebView 内打开，顶部有「← 返回 DeepSeek CE」
- 启动时没有 API Key 会先打开账户管理页
- 会话置顶：侧栏会话菜单「置顶 / 取消置顶」，置顶会话固定在最上方「置顶」分组；置顶状态随会话保存在本机（导出/导入历史也会保留）
- 语音输入：麦克风权限申请 + 录音/转写
- 附件面板：拍照 / 相册 / 文件
- 外部分享接收：系统分享面板中的文本、单个/多个文件会加入当前聊天草稿（与在附件面板选择文件共用校验和上传链路），不会自动发送；没有 API Key 时会切到「数据管理」引导填写
- 导出历史 / 下载文件保存到系统 `下载/DeepSeek CE`
- 返回键优先关闭弹窗/侧栏，再返回应用
- 左边缘右滑打开侧栏，侧栏打开时左滑关闭
- 消息内链接在应用内 WebView 打开
- 使用系统 WebView，需保持 Android System WebView 为较新版本

## 数据位置

默认：

```text
%LOCALAPPDATA%\DeepSeekChatCE\
├─ apikey.bin          API Key（DPAPI）
├─ platform-token.bin  平台登录 Token（DPAPI）
├─ settings.json
└─ webview2\           聊天记录、附件、界面设置
```

便携模式（程序目录存在 `portable.txt`）使用 `exe\data`，也可用环境变量 `DEEPSEEKCHAT_DATA` 覆盖。

Android 数据在应用私有目录：Keystore 加密的 API Key / 平台 Token 存 SharedPreferences，聊天记录在 WebView 的 IndexedDB / localStorage。卸载应用会一并清除。

覆盖安装不会删除该目录；只有卸载时明确选择删除聊天记录并输入确认短语才会删除。

## 平台登录

- 账户管理页点“登录”会在当前窗口打开 `platform.deepseek.com`
- 使用平台写入的 `localStorage.userToken` 作为 Bearer Token
- 登录后读取 `/auth-api/v0/users/current` 与 `/api/v0/users/get_user_summary`
- 余额只读取平台钱包，不消耗 API Key 余额

## 当前限制

- 部分输入法在 WebView2 的受控 `textarea` 中可能无法输入，暂时等待 WebView2/输入法侧修复
- 应用内链接使用 WebView2 打开，不调用系统浏览器
- 最小窗口 303×554，低于该尺寸 Windows 分屏可能裁切
- 安装包使用自签名证书，其他电脑首次运行可能提示未知发布者
- Android 端仅实现 WebView 宿主、账户、API Key、语音输入、拍照/相册/文件、外部分享接收、会话置顶、下载与基础返回手势；没有 Windows 托盘、自定义无边框窗口等桌面特性
- 会话置顶目前支持单条操作；官方 App 的多选批量置顶/删除尚未实现
- 官方 App 的实时语音通话、消息长按菜单（赞/踩/分享/反馈）、原生 TTS、启动器快捷方式等能力尚未实现

## 许可

本项目代码以 MIT 许可发布，见 [`LICENSE`](LICENSE)。

第三方组件与商标说明见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)，许可原文在 [`licenses/`](licenses/)。

再次说明：DeepSeek 名称、鲸鱼标识、官方前端设计与截图中的品牌元素不属于 MIT 授权范围；本项目为非官方客户端。
