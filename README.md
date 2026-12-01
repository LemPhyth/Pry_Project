# Pry（普莱）

> 本地优先的 Windows 桌面 AI 陪伴应用与互动桌宠。

**普莱（Pry）** 最初只是一个跑在 Koishi 上的 QQ 小 Bot——魔界成绩优异的傲娇冒失笨蛋猫娘公主，爱打游戏，也有普通小女生的小习惯。为了回应喜欢她的人，Pry 被做成了一个独立开源、数据留在自己电脑上的桌面小世界：你可以直接和她聊天、在桌面上养一只会变形的蝴蝶结桌宠，也可以自由新建自己的角色卡、导入自定义桌宠和表情包。

- **当前版本**：`v0.1.0`（Windows 10 / 11 x64）
- **技术栈**：`.NET 10` · `Avalonia` · `SQLite` · `OpenAI-compatible API / llama.cpp`
- **开源许可**：代码 `AGPL-3.0-only` ｜ 原创角色与美术独立保留版权（非商业二创友好）

---

## 核心功能

- **更像“相处”而不是问答机**
  - 自然多气泡回复、角色当前近况（场景 / 心情 / 动机）与持续叙事。
  - 长期记忆自动沉淀，支持随时查看、修改、确认保留或彻底遗忘。
  - 支持消息气泡头像双击「戳一戳」、可自定义互动动作表、显式续聊与主动话题设置。
- **极简矢量桌宠 & 自定义逐帧桌宠包**
  - 默认内置 **普莱 · 猫耳蝴蝶结** 与 **极简星芒挂饰**：点击金色四角星收拢蝶翼、划出黑色输入条直接聊天，浮空展示最近气泡，支持拖入文件、快捷发表情、左/右展开，搭配程序化合成的轻柔晶莹交互音效（右键或设置页可一键静音）。
  - 桌宠与主窗口实时同步，支持在设置里 **一键导入单图 / 动态 GIF / PNG 逐帧序列 / Sprite Sheet 精灵图桌宠包**（支持像素锐利缩放、关闭程序晃动与 8 种交互状态切换），制作细节见 [桌宠制作与适配规范](docs/desktop-pet-authoring-guide.md)。
- **双布局桌面界面 & 表情库**
  - 默认提供现代三栏陪伴界面，也可在「设置 → 外观与主题」里一键热切回 **经典双栏沉浸卡片（老版 UI）**。
  - 支持自定义聊天壁纸（离线预模糊，流畅不掉帧）、明暗主题与强调色、缩略图网格表情管理。
  - **重要声明——表情绝不向模型发送图片**：发送表情时**程序不会将表情图片文件或像素发给任何大语言模型或视觉模型**（即使开启了原生多模态视觉模型也是如此），而是只把表情名称与文字语义标签（如 `[表情：低电量（疲惫、没精神、电量不足、累瘫）]`）传给对话模型。这既大幅节省视觉 Token 消耗，也严格遵守 EmoteLab 等工具关于输出内容不进入生成式 AI 图像通道的条款（见 [EmoteLab EULA](https://emotelab.app/eula) 第 5.8 条）。
  - **开放式内置表情栏位**：支持安装独立表情包、在界面导入到内置或直接放入目录自动发现，完整做法见 [添加与制作内置表情规范](docs/built-in-stickers-guide.md)。
- **外接 API 与本地模型都支持**
  - 原生兼容 DeepSeek 等 OpenAI-compatible 在线接口，API Key 使用 Windows DPAPI 本机加密存储。
  - 支持本地 `llama.cpp` 推理、原生多模态看图 / 独立视觉模型、TXT/CSV/DOCX 文档附件与语音转文字。
  - 内置在线一致性备份、隔离目录恢复，以及 **一键便携模式数据迁移**（默认存用户目录，可随时迁入软件目录 `PryData` 实现随软件删除不留垃圾）。

---

## 快速开始（普通用户）

### 1. 下载发行包

前往 [Releases](https://github.com/LemPhyth/Pry_Project/releases) 按需下载 Windows x64 免安装 ZIP（均不含大型模型权重，也不含聊天记录）：

| 版本 | 说明 | 适合谁 |
|---|---|---|
| `Pry-v0.1.0-win-x64-lite.zip` | 自包含运行库 + 54 个默认普莱表情 + Q 版猫娘范例桌宠 | **推荐**：免装 .NET，内置 CUDA `llama.cpp`、默认表情与逐帧动图范例桌宠，解压直接双击运行 |
| `Pry-v0.1.0-win-x64-minimal-with-stickers.zip` | 极简框架 + 54 个默认普莱表情 + Q 版猫娘范例桌宠 | 已有 [.NET 10 ASP.NET Core Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) 且用在线 API，想开箱带普莱表情与动图范例桌宠 |
| `Pry-v0.1.0-win-x64-minimal.zip` | 纯净极简框架（仅含矢量桌宠，不含表情、范例动图与运行库） | 想把 Pry 当干净框架使用、体积最小、全部角色与素材自备的用户 |
| `Pry-v0.1.0-stickers-pry.zip` | 独立默认普莱表情扩展包（54 个，约 12 MB） | 先下了 `minimal` 干净包、后续想补装默认表情时，解压覆盖到软件目录即可 |

### 2. 启动并配置模型

1. 解压 ZIP，双击 **`Pry.App.exe`** 启动。
2. 点左下角齿轮进入 **设置 → 模型与外接 API**，填入你的 DeepSeek 或其他 OpenAI-compatible 服务商的 API Key 并保存（推荐，开箱即用）。
3. 如果想跑本地模型，在解压目录打开 PowerShell 运行：
   ```powershell
   # 安装 CPU 版 llama.cpp 与入门模型（加 -RuntimeOnly 可只装运行库）
   .\scripts\install-local-runtime.ps1
   ```
4. 点输入框旁的星星按钮或系统托盘菜单，即可召唤桌宠；点击窗口右上角 `×` 会最小化到系统托盘，右键托盘选择 **「退出…」** 才会完全退出。

> **数据保存在哪？（支持一键绿色便携）**
> 默认保存在 `%LOCALAPPDATA%\PryCompanion`（升级软件替换程序目录不丢数据）。如果你有数据洁癖、希望整套软件随文件夹一起删除不留残留，可在 **设置 → 数据备份与恢复** 中一键迁移到软件目录下的 `PryData`（写入 `portable.mode` 并自动清理原目录），之后也可随时迁回。

> **自定义内置表情 & 制作桌宠**：想给极简包添加自己的内置表情，请看 [添加与制作内置表情规范](docs/built-in-stickers-guide.md)；想用 PNG 逐帧动画、动态 GIF 或精灵图制作自定义桌宠，请看 [桌宠制作与适配规范](docs/desktop-pet-authoring-guide.md)。

---

## 当前已知边界（`v0.1.0`）

- **推荐使用在线 API 或较高参数本地模型**：本地 `1.7B` 小模型的结构化输出稳定性适配留待 `v0.1.0` 之后的补丁。
- **免安装绿色版**：暂未提供 Windows 安装器与代码签名，首次运行如遇 SmartScreen 提示属正常现象。
- **角色正式立绘与长程调教持续演进中**：欢迎大家自由创作角色卡、表情包与自定义桌宠。

---

## 从源码构建（开发者）

**环境要求**：Windows 10/11 x64、Git、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
git clone https://github.com/LemPhyth/Pry_Project.git
Set-Location Pry_Project

# 构建与全量测试（不依赖本地模型）
dotnet build Pry.slnx -c Release
dotnet test Pry.slnx -c Release --no-build

# 使用隔离目录启动调试（不会碰到日常聊天数据）
$env:Pry__DataDirectory = Join-Path $PWD 'data/dev'
dotnet run --project src/Pry.App/Pry.App.csproj
```

**项目结构**：

| 目录 | 说明 |
|---|---|
| `src/Pry.App` | Avalonia 桌面端 UI 与解耦式桌面桌宠（`DesktopPet/`） |
| `src/Pry.Api` | 内嵌/独立本机 HTTP + SSE 后端服务（数据、记忆、模型与备份权威） |
| `src/Pry.Client` | 类型安全的 HTTP / SSE 客户端 |
| `src/Pry.Contracts` | 跨边界 DTO 与协议契约 |
| `src/Pry.Core` | 持续叙事引擎、SQLite 存储、记忆系统与推理适配 |
| `src/Pry.Resources` | 默认角色、模型与内置表情配置 |
| `tests/` | Core / Api / Client / App 四套 xUnit 自动化测试 |
| `docs/` | 架构文档、API 契约与上游开源项目研究记录（入口见 [docs/README.md](docs/README.md)） |

本地打 Release ZIP 包：`.\scripts\package-release.ps1 -Version 0.1.0`（输出到 `artifacts/releases/v0.1.0/`）。

---

## 致谢与开源协议

- **代码许可（AGPL-3.0-only）**：本仓库的程序源代码与普通技术文档采用 [GNU Affero General Public License v3.0（仅版本 3）](LICENSE)（详见 [NOTICE](NOTICE)）。持续叙事运行时架构深受 [HDS-Interlude](https://github.com/ISEKAI-MomoiCore/HDS-Interlude)（AGPL-3.0）启发并与作者沟通沿用同协议，特此致谢；全部第三方组件声明见 [licenses/THIRD-PARTY-NOTICES.md](licenses/THIRD-PARTY-NOTICES.md)。
- **原创角色与美术资产（独立许可，不受 AGPL 传染）**：普莱及本项目随附的原创角色设计、立绘、头像、桌宠图形与动画、Logo 等美术资产版权归 **LemPhyth** 所有（All Rights Reserved），**不适用 AGPL-3.0**。
  - 日常非商业同人与二创可近似按 **CC BY-NC 4.0（署名、非商业）** 的习惯自由创作，完整边界见 [原创素材许可](ASSETS_LICENSE.md) 与 [非商业二次创作指南](FAN_CONTENT_POLICY.md)。
- **默认内置表情素材署名（EmoteLab）**：随默认表情包提供的普莱表情（`src/Pry.Resources/Stickers/` 及 `Pry-v0.1.0-stickers-pry.zip`）使用 **EmoteLab** 及其内置资源制作，属于第三方工具输出内容，并非作者独立原创美术，不适用 AGPL-3.0 与上述二创授权；使用受 [EmoteLab 最终用户许可协议（EULA）](https://emotelab.app/eula) 约束，禁止拆包提取作为独立素材再分发，严禁用于生成式 AI 模型训练、微调或开发。**Pry 发送表情时只传纯文本标签、绝不将表情图片发给任何模型**（详见 [STICKERS_NOTICE.md](src/Pry.Resources/Stickers/STICKERS_NOTICE.md) 与 [licenses/THIRD-PARTY-NOTICES.md](licenses/THIRD-PARTY-NOTICES.md)）。

完整版本变更记录见 [CHANGELOG.md](CHANGELOG.md)。
