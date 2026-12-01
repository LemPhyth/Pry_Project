# 添加与制作内置表情规范

本规范面向两类读者：

1. **普通用户 / 极简框架包（`minimal`）用户**：想自行安装表情扩展包或往「内置」栏位添加自己喜欢的表情；
2. **开发者 / 表情包作者**：想在源码仓库或扩展包中新增、维护规范化的内置表情包。

---

## 1. 核心原理：表情绝不把图片发给模型（只发文字标签）

在 Pry 中发送表情时，**程序永远不会将表情的图片像素或文件字节发送给任何大语言模型或视觉模型**（即使当前开启了原生多模态视觉模型，也不会触发图像输入）：

- 模型收到的只是一段简洁的纯文本语义标记，格式为：
  ```text
  [表情：低电量（疲惫、没精神、电量不足、累瘫）]
  ```
- 聊天界面和桌宠在本地根据稳定的 `stickerId` 直接渲染对应图片。
- 该设计由 `src/Pry.Api/Narrative/NarrativeHost.cs` 实现，并由自动化测试 `tests/Pry.Api.Tests/BuiltInStickersTests.cs` 持续回归校验（验证视觉模型请求体中不含 `image_url` / `data:image`）。

**两条直接意义**：
1. **大幅节省 Token 消耗**：发一张表情只消耗几个汉字的文本 token，而不是几百上千个视觉 token。
2. **守住素材合规红线**：像 EmoteLab 等工具明确禁止将输出内容输入生成式 AI 训练或图像模型（参见 [EmoteLab EULA](https://emotelab.app/eula) 第 5.8 条），纯文本标签机制在技术上彻底隔离了图像数据进入模型通道。

---

## 2. 普通用户如何添加内置表情（无需改代码）

内置表情所在目录为软件根目录下的 `Resources/Stickers/`（源码仓库对应 `src/Pry.Resources/Stickers/`）。共有三种零门槛方式：

### 方式 A：安装独立官方表情包（适合下载了 `minimal` 极简包的用户）

1. 在 Releases 下载 `Pry-v*-stickers-pry.zip`。
2. 将压缩包里的 `Resources/` 文件夹直接解压合并到 Pry 软件根目录（与 `Pry.App.exe` 同级）。
3. 在 Pry 的 **表情管理** 中点击 **「重新扫描」**（或重启软件），54 个默认普莱表情就会出现在「内置」栏位。

### 方式 B：在软件界面一键导入到内置

1. 点击聊天输入框旁的表情图标 → **管理表情**。
2. 点击右上角 **「+ 导入到内置」**，可一次多选导入 `.png` / `.gif` / `.webp` / `.jpg` 图片。
3. 文件名会自动填为表情名称与默认情绪标签；通过该入口导入的内置表情元数据独立写入 `Resources/Stickers/builtin-custom.json`，不覆盖官方 `manifest.json`，并支持直接在右侧编辑语义标签或删除。

> 若软件安装在 `C:\Program Files` 等无写入权限的目录，请改用 **「+ 导入我的表情」**（写入用户数据目录），或将软件移到普通可写文件夹。

### 方式 C：直接把图片拖进目录（零配置自动发现）

1. 在 **表情管理** 点击 **「打开内置目录」** 打开 `Resources/Stickers/`。
2. 把任意 `.png` / `.gif` / `.webp` / `.jpg` 文件直接拖进去，文件名即为表情名称（例如 `摸鱼.png`、`超开心.gif`）。
3. 回到软件点击 **「重新扫描」**，Pry 会自动发现未写入清单的新图，按文件名生成稳定 ID（`builtin_auto_*`）和默认标签，立刻可用。

---

## 3. 开发者 / 作者维护官方 `manifest.json` 规范

如果你要制作可分发、带完整多标签语义的内置表情包（或向仓库提交新内置表情），请遵循以下规范：

### 3.1 目录与文件命名

- 源码目录：`src/Pry.Resources/Stickers/`（构建时自动复制到输出目录 `Resources/Stickers/`）。
- **强烈建议使用全小写 ASCII + 下划线的文件名**（如 `pry_low_battery.png`、`pry_thumbs_up.png`），**不要**把中文或 Emoji（如 `👍.png`）直接当作分发包里的物理文件名——这样可以彻底避免部分 Windows 解压工具在 GBK/UTF-8 编码切换时把文件名解成乱码或丢图。
- 中文显示名与丰富含义标签统一写在 `manifest.json` 的 `name` 和 `emotions` 字段中。
- 支持格式：`.png`、`.webp`、`.gif`、`.jpg` / `.jpeg`（单文件必须 `< 10 MB`，推荐单张静态图 `100~300 KB`、动图 `< 2 MB`）。
- 若要分发独立扩展包，按如下结构打包即可，用户解压覆盖软件根目录即用：
  ```text
  Pry-stickers-pack/
  ├── 安装说明.txt
  └── Resources/
      └── Stickers/
          ├── manifest.json
          ├── STICKERS_NOTICE.md
          └── *.png / *.gif / *.webp
  ```

### 3.2 `manifest.json` 完整字段说明

```json
[
  {
    "id": "pry_low_battery",
    "name": "低电量",
    "file": "pry_low_battery.png",
    "emotions": ["疲惫", "没精神", "电量不足", "累瘫"],
    "situations": ["加班累了", "熬夜犯困"],
    "avoidWhen": ["庆祝", "兴奋"],
    "intensity": 0.6,
    "enabled": true,
    "interactionRole": "reaction",
    "likelyBackchannel": false
  }
]
```

| 字段 | 必填 | 类型 | 说明 |
|---|---|---|---|
| `id` | 是 | `string` | 全局唯一且发布后**不可随意更改**的稳定 ASCII ID（建议 `^[a-z0-9_]+$`，如 `pry_smile`）；历史聊天记录按 `id` 引用表情。 |
| `name` | 是 | `string` | 界面显示名与发给模型的表情主名称（中文友好，如 `"低电量"`、`"灵光一闪"`）。 |
| `file` | 是 | `string` | 相对 `Resources/Stickers/` 的文件名，禁止包含 `..` 或绝对路径。若磁盘上缺失该文件，加载器会自动跳过（不会出现破图）。 |
| `emotions` | 是 | `string[]` | 2～5 个精准中文语义/情绪关键词；**会直接拼进发给模型的文字标签**，决定 AI 对这张表情的理解准确度。 |
| `situations` | 否 | `string[]` | 适用语境提示（供后续 AI 选图与搜索使用），可为空数组 `[]`。 |
| `avoidWhen` | 否 | `string[]` | 避免使用的语境，可为空数组 `[]`。 |
| `intensity` | 否 | `number` | 情绪强度 `0.0 ~ 1.0`（默认 `0.5`）。 |
| `enabled` | 否 | `bool` | 是否启用（默认 `true`）。 |
| `interactionRole` | 否 | `string` | 互动角色：`reaction`（情绪回应，默认）、`backchannel`（倾听附和/点头）、`topic`（抛话题/打招呼）。 |
| `likelyBackchannel` | 否 | `bool` | 是否适合作为轻声倾听反馈（如点头、吃瓜、喝茶、记笔记可设为 `true`）。 |

### 3.3 加载顺序与去重规则

`StickerCatalog.LoadAsync` 按以下顺序加载（先到先得，同 ID 与同文件路径自动去重）：

1. `Resources/Stickers/manifest.json`（官方/打包内置清单，界面只读保护）
2. `Resources/Stickers/builtin-custom.json`（用户在界面通过「+ 导入到内置」添加，可在界面编辑标签和删除）
3. `Resources/Stickers/` 目录中未出现在上述两份清单里的其余图片文件（零配置自动发现，ID 为 `builtin_auto_<sha256前12位>`）
4. `<数据目录>/stickers/manifest.json`（用户「我的表情」，升级程序不覆盖，随一键便携迁移一起搬家）

---

## 4. 素材版权与第三方工具合规要求

向仓库或发行包加入任何内置表情前，必须确认分发权限：

- **原创自绘表情**：默认归入根目录 [ASSETS_LICENSE.md](../ASSETS_LICENSE.md) 与 [FAN_CONTENT_POLICY.md](../FAN_CONTENT_POLICY.md)（独立保留版权，不受 AGPL-3.0 传染）。
- **第三方工具生成素材（例如默认普莱表情使用的 EmoteLab）**：
  - 必须在 `Resources/Stickers/STICKERS_NOTICE.md`、`licenses/THIRD-PARTY-NOTICES.md` 及 `README.md` 清晰署名工具名称与官方条款链接（例如 [EmoteLab EULA](https://emotelab.app/eula)）；
  - 必须明文将其从作者原创许可与二创授权中剥离，不主张独立创作所有权，并如实注明禁止提取再分发与禁止用于生成式 AI 训练等限制；
  - 切勿直接引用 `Sample/` 或未授权第三方图库，不得提交无权分发的素材。

---

## 5. 开发者新增内置表情后的验收清单

```powershell
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
dotnet build Pry.slnx -c Release
dotnet test tests/Pry.Api.Tests/Pry.Api.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~BuiltInStickersTests"
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify-repository.ps1
```

如增减了官方 `manifest.json` 数量，记得同步更新 `tests/Pry.Api.Tests/BuiltInStickersTests.cs` 中的内置表情数量断言，以及确认极简包 `scripts/package-release.ps1` 的 `Strip-BuiltInStickers` 仍能干净清空默认表情。
