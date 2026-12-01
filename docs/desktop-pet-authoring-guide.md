# 桌面桌宠制作与适配规范

Pry 的桌面桌宠采用**渲染层与主程序彻底解耦**的设计：所有聊天、拖拽、置顶、穿透锁定、右键菜单、音效与同步逻辑均由 `DesktopPetWindow` 统一托管，而桌宠外观本身可以通过**免写代码的自定义桌宠包（支持静态图、动态 GIF/WebP、PNG 逐帧序列与 Sprite Sheet 精灵图）**或**C# 插件接口**自由替换。

---

## 1. 两种制作路线

| 路线 | 适合谁 | 支持能力 | 是否需要改代码 / 编译 |
|---|---|---|---|
| **路线 A：自定义桌宠包（`pet.json`）** | 画师、像素美术、逐帧动画作者、普通玩家 | 单图、动态 GIF/WebP、PNG/WebP 序列帧、自动排序帧目录、Sprite Sheet 精灵图、8 种交互状态切换、像素锐利缩放、开关程序化晃动 | **不需要**，直接导入即可用 |
| **路线 B：C# 矢量 / 程序化桌宠** | .NET / Avalonia 开发者 | 实现 `IDesktopPetProvider` 与 `IDesktopPetStageControl`，完全自定义 Skia/Avalonia 矢量绘制与自定义点击热区 | 需要编译进 `Pry.App` |

绝大多数创作者（尤其是使用 Aseprite、Clip Studio Paint、Procreate、Live2D/Spine 导出逐帧序列或 GIF 的作者）直接使用 **路线 A** 即可获得流畅的逐帧桌宠体验。

---

## 2. 舞台坐标系与美术素材建议

桌宠在收起状态（`CompactIdle`）是一个固定锚点窗口，不会在展开/收起对话条时跳位：

- **锚点逻辑舞台尺寸**：`152 × 196` 逻辑像素（中心锚点位于 `X = 76, Y = 114`，上方预留了悬浮操作按钮与未读角标空间）。
- **默认角色绘制尺寸**：最大边 `114` 逻辑像素（可在 `pet.json` 中通过 `renderSize` 调整，合法范围 `56 ~ 148`），程序会自动按原图纵横比等比缩放并居中对齐。
- **推荐导出规格**：
  - **普通手绘 / Q 版立绘**：推荐正方形或接近正方形的**透明底 PNG / WebP**，单帧 `256 × 256` 到 `512 × 512` 像素（高分屏 150%～200% 缩放下依旧清晰，内存占用又低）。
  - **像素风桌宠**：推荐原尺寸导出（如 `32 × 32`、`48 × 48`、`64 × 64` 透明底 PNG），并在 `pet.json` 里设置 `"pixelArt": true`，程序会使用最近邻插值（`BitmapInterpolationMode.None`）放大，边缘笔直锐利绝不发糊。
  - **逐帧帧率与帧数**：推荐 `8 ~ 15 FPS`（轻量流畅，单动作最多解码 `240` 帧）。当活跃动作包含多帧时，窗口会自动提升刷新节拍以匹配动画帧率；静止单图时自动降回省电节拍。
  - **手绘动作 vs 程序化晃动**：
    - 如果你只画了 1 张静态图或少量关键帧，保持默认 `"enableProceduralMotion": true`，Pry 会自动叠加呼吸浮动、拖拽倾倒、悬停轻放大、戳一戳果冻弹跳等物理动效；
    - 如果你已经画了完整的逐帧待机/点击/思考动画、不希望程序再额外晃动或压扁画面，请设置 `"enableProceduralMotion": false`。

---

## 3. 自定义桌宠包结构与 `pet.json` 规范（Schema v2）

每个自定义桌宠包都是 `<数据目录>/desktop-pets/` 下的一个独立文件夹（开启便携模式后位于 `<软件目录>/PryData/desktop-pets/`，并在一键迁移时自动整体搬家）。随 `minimal-with-stickers` / `lite` 发行包附带的官方逐帧动图范例桌宠则位于软件目录 `Resources/DesktopPets/pry-chibi-sample/`（源码仓库对应 `src/Pry.Resources/DesktopPets/pry-chibi-sample/`），可直接参考其 `pet.json` 结构。

### 3.1 三种动画素材写法（可按状态自由混用）

Pry 支持以下三种动画写法，你可以为 `idle` 用 PNG 序列帧，同时为 `poke` 用 GIF，为 `thinking` 用精灵图：

#### 写法 1：单张图片或动态 GIF / 动态 WebP（最简单）

Pry 内置 SkiaSharp `SKCodec` 完整逐帧合帧解码器：直接放动态 `.gif` 或动态 `.webp` 即可**按原图每帧延时真实播放逐帧动画**，静态 `.png/.webp/.jpg` 则自动按单帧渲染。

```json
{
  "schemaVersion": 2,
  "id": "custom.mochi-cat",
  "name": "糯米猫",
  "description": "会眨眼摇尾巴的动态 GIF 桌宠",
  "author": "你的署名",
  "accentColor": "#FF9EC7",
  "enableProceduralMotion": true,
  "animations": {
    "idle": { "image": "idle.gif", "loop": true },
    "poke": { "image": "poke.gif", "loop": false },
    "chat": { "image": "chat.gif", "loop": true },
    "thinking": { "image": "thinking.gif", "loop": true }
  }
}
```

#### 写法 2：PNG / WebP 序列帧（显式列表或文件夹自动排序）

最适合 Clip Studio Paint / Procreate / Spine / Live2D 导出的逐帧透明 PNG 序列：

- **自动扫描子文件夹（推荐，省去手写几十个文件名）**：程序使用**自然数字排序**（`frame_2.png` 会自动排在 `frame_10.png` 之前！）。
- **显式帧列表**：需要精确控制播序或往返循环（如 `1, 2, 3, 2`）时使用 `frames`。

```text
my-frame-pet/
├── pet.json
├── idle/
│   ├── frame_01.png
│   ├── frame_02.png
│   └── ...
├── poke/
│   ├── poke_1.png
│   └── poke_2.png
└── thinking/
    └── ...
```

```json
{
  "schemaVersion": 2,
  "id": "custom.my-frame-pet",
  "name": "逐帧小猫娘",
  "description": "12 FPS 手绘逐帧动画桌宠",
  "author": "你的署名",
  "enableProceduralMotion": false,
  "renderSize": 124,
  "offsetY": -4,
  "flipOnExpandRight": true,
  "animations": {
    "idle":     { "folder": "idle", "fps": 10, "loop": true },
    "poke":     { "folder": "poke", "fps": 12, "loop": false },
    "thinking": { "folder": "thinking", "fps": 12, "loop": true },
    "reply":    { "frames": ["reply_1.png", "reply_2.png", "reply_3.png", "reply_2.png"], "fps": 10, "loop": false }
  }
}
```

#### 写法 3：Sprite Sheet 精灵图（横条图或网格图）

最适合 Aseprite / TexturePacker 导出的精灵图（尤其配合 `"pixelArt": true`）：

```json
{
  "schemaVersion": 2,
  "id": "custom.pixel-pry",
  "name": "像素普莱",
  "description": "64x64 像素风精灵图桌宠",
  "author": "你的署名",
  "pixelArt": true,
  "enableProceduralMotion": false,
  "renderSize": 118,
  "animations": {
    "idle": {
      "spriteSheet": "idle_sheet.png",
      "frameWidth": 64,
      "frameHeight": 64,
      "frameCount": 8,
      "columns": 4,
      "fps": 8,
      "loop": true
    },
    "poke": {
      "spriteSheet": "poke_sheet.png",
      "frameWidth": 64,
      "frameHeight": 64,
      "frameCount": 6,
      "fps": 12,
      "loop": false
    }
  }
}
```

> **兼容旧版 v1 写法**：只写顶层 `"idleImage": "idle.png"`（以及可选的 `"chatImage"`、`"thinkingImage"`、`"pokeImage"`）依然 100% 有效，且同样支持自动逐帧解码动态 GIF/WebP。

---

### 3.2 `pet.json` 顶层字段完整说明

| 字段 | 类型 | 默认值 | 说明 |
|---|---|---|---|
| `schemaVersion` | `int` | `1` | 推荐新桌宠包写 `2`。 |
| `id` | `string` | 自动生成 | 唯一 ID（建议 `custom.<英文短名>`），不可与内置桌宠（`pry.ribbon-star`、`pry.star-charm`）重名。 |
| `name` | `string` | 文件夹名 | 设置与右键菜单中展示的桌宠名称。 |
| `description` | `string` | `"用户自定义桌宠包"` | 简短介绍。 |
| `author` | `string` | `"用户自定义"` | 作者署名。 |
| `accentColor` | `string` | `"#FCE14B"` | 主题强调色（Hex）。 |
| `animations` | `object` | `null` | 按状态名映射的动画片段字典（见下节）。至少需提供有效的 `idle`（或顶层 `idleImage`）。 |
| `idleImage` / `chatImage` / `thinkingImage` / `pokeImage` | `string` | `null` | v1 快捷字段；当 `animations` 未定义对应状态时自动作为回退。 |
| `pixelArt` | `bool` | `false` | 设为 `true` 时使用最近邻无模糊放大（像素风必开）。 |
| `enableProceduralMotion` | `bool` | `true` | 是否叠加呼吸浮动、拖拽倾倒、打字晃动与果冻缩放；全手绘逐帧动画建议设为 `false`。 |
| `renderSize` | `double` | `114` | 桌宠最大显示边长（逻辑像素，范围 `56 ~ 148`）。 |
| `offsetX` / `offsetY` | `double` | `0` | 相对舞台中心的微调偏移（范围 `-48 ~ 48` 逻辑像素）。 |
| `flipOnExpandRight` | `bool` | `false` | 当聊天条改为「向右展开」时，是否自动水平镜像翻转桌宠朝向。 |
| `showSendArrow` | `bool` | `true` | 展开输入有草稿/思考中时，是否在桌宠下方显示发送箭头/停止小徽章。 |

### 3.3 单个动画片段（`DesktopPetAnimationSpec`）字段说明

| 字段 | 类型 | 默认值 | 说明 |
|---|---|---|---|
| `image` | `string` | `null` | 单张图片或动态 GIF/WebP 的相对路径。 |
| `frames` | `string[]` | `null` | 显式有序帧文件相对路径列表。 |
| `folder` | `string` | `null` | 相对子目录路径（填 `"."` 表示桌宠包根目录），自动按自然数字序加载全部图片帧。 |
| `spriteSheet` | `string` | `null` | 精灵图相对路径，需配合 `frameWidth` 与 `frameHeight` 使用。 |
| `frameWidth` / `frameHeight` | `int` | `0` | 精灵图单帧像素宽高。 |
| `frameCount` | `int?` | 自动计算 | 精灵图总有效帧数（当网格最后一行有空位时务必指定，避免播到空白格）。 |
| `columns` | `int?` | 自动计算 | 精灵图每行列数（缺省按 `图宽 / frameWidth` 自动推算）。 |
| `fps` | `double` | `8.0` | 播放帧率（范围 `0.5 ~ 60`）；动态 GIF/WebP 优先使用文件自带帧延时，仅在延时缺失时回退此值。 |
| `loop` | `bool` | `true` | 是否循环播放；`false` 表示切换进入该状态时从第 0 帧播到尾帧后定格，直到状态结束。 |

> **安全边界**：所有文件路径必须严格位于当前桌宠包目录内部，含 `..` 路径穿越或外部绝对路径会被自动拒绝。

---

### 3.4 交互状态与触发优先级

无需 8 个状态全部画满，**最少只需提供 `idle`**，其余状态按下方回退链优雅降级：

| 优先级 | 状态键 | 触发时机 | 缺省回退 |
|---:|---|---|---|
| 1 | `drag` | 鼠标按住拖拽桌宠移动时 | `idle` |
| 2 | `thinking` | 普莱正在思考 / 生成回复时 | `chat` → `idle` |
| 3 | `poke` | 点击 / 双击桌宠触发互动或戳一戳时（约 0.85~1.05 秒脉冲） | `idle` |
| 4 | `reply` | 收到普莱新回复时（约 1.45 秒开心反应脉冲） | `idle` |
| 5 | `typing` | 对话条展开且用户正在打字 / 删除 / 粘贴时 | `chat` → `idle` |
| 6 | `chat` | 对话条已展开待输入时 | `idle` |
| 7 | `hover` | 收起状态且鼠标悬停在桌宠上时 | `idle` |
| 8 | `idle` | 默认待机状态（必填） | — |

---

## 4. 如何导入与调试你的桌宠包

在 Pry 中进入 **设置 → 外观与主题 → 普莱桌面桌宠**：

1. **单图 / 动态 GIF 一键导入**：点击 **「+ 导入图片 / GIF 桌宠」**，选中单个 `.png / .gif / .webp / .jpg`，程序会自动生成桌宠包并立即可用。
2. **多状态桌宠包 / 纯序列帧文件夹一键导入**：点击 **「+ 导入逐帧 / 桌宠包文件夹」**，选中你整理好的文件夹：
   - 如果文件夹内已有 `pet.json`，直接校验并整包导入；
   - 如果文件夹里只有一组序列帧图片（还没写 `pet.json`），Pry 会自动按自然数字排序生成一份可直接运行的 `10 FPS` 逐帧 `pet.json`！
3. **热改调试**：点击 **「打开自定义桌宠目录」** 直接修改 `pet.json` 或替换帧图，回到设置点击 **「刷新列表」** 并保存（或在桌宠右键菜单切换一次桌宠）即可预览新效果。

---

## 5. 开发者进阶：编写 C# 矢量 / 程序化桌宠（路线 B）

如需实现类似内置「普莱 · 猫耳蝴蝶结」的纯代码矢量或实时骨骼动效，只需在 `src/Pry.App/DesktopPet/` 实现两个接口并注册到 `DesktopPetRegistry`：

1. 实现 `IDesktopPetStageControl`（参考 `DesktopPetBowControl.cs` 与 `BuiltInAndCustomPetControls.cs`）：
   - `VisualControl`：返回 Avalonia `Control`（推荐尺寸 `DesktopPetGeometry.BowStageWidth × BowStageHeight`，即 `152 × 196`）；
   - `HitTestLocal(Point)`：返回 `DesktopPetHitZone.Star`（点击展开/发送）、`DesktopPetHitZone.Bow`（轻点互动/双击戳一戳）或 `None`（点击穿透给底层桌面窗口）；
   - `PreferredFrameIntervalMs`：可选覆盖帧率节拍（返回 `null` 表示沿用默认省电物理节拍）。
2. 实现 `IDesktopPetProvider` 并在 `DesktopPetRegistry` 中注册。
3. 严禁在桌宠渲染或交互代码中直接拼接原始异常 `.Message` 展示给用户（统一走 `NoticeContentFactory` / `PryErrorPresenter`）。

---

## 6. 版权与分享提醒

- 你可以自由制作、分享基于普莱的非商业同人桌宠包，遵循根目录 [FAN_CONTENT_POLICY.md](../FAN_CONTENT_POLICY.md) 与 [ASSETS_LICENSE.md](../ASSETS_LICENSE.md) 即可。
- 如使用他人素材或第三方生成工具（如 EmoteLab）制作桌宠，请在 `pet.json` 的 `author` / `description` 及随附说明中如实署名并遵守原权利人许可。
