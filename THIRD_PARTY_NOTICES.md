# 第三方组件与许可 / Third-Party Notices

本项目（DeepSeek CE，宿主与窗口部分）以 MIT 许可发布，完整文本见根目录 `LICENSE`。
下列第三方组件各自保留其原许可；分发时请同时保留本文件、根目录 `LICENSE` 以及 `licenses/` 目录。

> DeepSeek 名称、鲸鱼标识与官方前端设计不属于 MIT 授权范围，见第 6 节。

## 1. chat-demo（前端主体）

- 项目：https://github.com/deepseek-ai/chat-demo
- 许可：MIT，Copyright (c) 2026 DeepSeek
- 使用方式：
  - `frontend/`：完整 vendored 源码
  - `src/DeepSeekChat.App/demo/`：构建产物，应用实际加载的界面
- 许可原文：`licenses/chat-demo-LICENSE.txt`，并保留在 `frontend/LICENSE` 与 `src/DeepSeekChat.App/demo/LICENSE`

## 2. 前端生产依赖

`frontend/` 的生产依赖共 211 个包，许可分布：

| 许可 | 数量 |
| --- | --- |
| MIT | 163 |
| ISC | 33 |
| Apache-2.0 | 7 |
| BSD-3-Clause | 6 |
| MPL-2.0 OR Apache-2.0 | 1（dompurify，按 Apache-2.0 使用） |
| Unlicense | 1 |

- 完整清单（包名、版本、许可）：`licenses/frontend-licenses.json`
- 主要直接依赖：React / ReactDOM（MIT）、zustand（MIT）、clsx（MIT）、idb（ISC）、fflate（MIT）、KaTeX（MIT）、Mermaid（MIT）、PrismJS（MIT）、micromark / mdast 系列（MIT）、jsqr（Apache-2.0，扫码识别）、qrcode-generator（MIT，二维码生成）
- 对应许可原文：`licenses/MIT.txt`、`ISC.txt`、`Apache-2.0.txt`、`BSD-3-Clause.txt`、`MPL-2.0.txt`、`Unlicense.txt`

重新生成清单：

```powershell
cd frontend
corepack pnpm licenses list --prod --json > ..\licenses\frontend-licenses.json
```

## 3. 字体

- KaTeX 字体：SIL Open Font License 1.1，Copyright (c) Khan Academy
- 许可原文：`licenses/OFL-1.1.txt`
- KaTeX 代码本身为 MIT：`licenses/KaTeX-LICENSE.txt`

## 4. .NET 运行时

- 应用、安装程序、卸载程序均以 self-contained 方式发布，包含 .NET 运行时
- .NET 许可：MIT，Copyright (c) .NET Foundation and Contributors
- 许可原文：`licenses/dotnet-LICENSE.txt`
- 运行时第三方声明：`licenses/dotnet-ThirdPartyNotices.txt`

## 5. Microsoft WebView2

- SDK：`Microsoft.Web.WebView2` NuGet 包
- 许可：Microsoft 软件许可条款，原文 `licenses/WebView2-LICENSE.txt`
- 通知：`licenses/WebView2-NOTICE.txt`
- WebView2 Evergreen Runtime 由用户系统安装，不随本应用打包，适用 Microsoft 的运行时条款


## 5.1 Android 宿主

- Android 端为原生 Java + WebView，不引入额外第三方库
- 界面资源同样来自 chat-demo 构建产物
- 系统 WebView 由 Android 系统提供，适用相应 Android / 厂商条款
- API Key 使用 Android Keystore AES-GCM 加密保存

## 6. DeepSeek 名称、Logo 与商标

- “DeepSeek”、鲸鱼标识及相关品牌素材归 DeepSeek 所有，**不在本项目 MIT 许可范围内**
- 本项目是非官方客户端，与 DeepSeek 无隶属或背书关系
- 界面中的 logo 用于识别所连接的服务；如用于商业分发或造成官方误认，请自行取得授权或替换品牌素材
- 图标文件 `src/DeepSeekChat.App/Assets/app.ico`、侧栏 logo、README 截图中的品牌元素同样适用

## 7. 文档与截图

- `docs/screenshots/` 中的界面截图用于说明本应用功能，其中出现的 DeepSeek 界面元素与标识归 DeepSeek 所有
- 开发目录里的 `DSHcache/` 保存的是第三方网页与录屏，仅用于本地研究，**不要提交到公开仓库或随发行包分发**（仓库已通过 `.gitignore` 排除）

## 8. 结论

- 未发现 GPL / AGPL / LGPL 等 copyleft 依赖
- 所有生产依赖均为 MIT / ISC / Apache-2.0 / BSD-3-Clause / MPL-2.0（双许可）/ Unlicense / OFL-1.1
- 以 MIT 发布本项目代码是可行的；需保留上述第三方许可与商标声明
