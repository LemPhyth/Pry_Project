# Pry 开发文档索引

本页列出仓库内保留的有效架构、接口、规范与研究文档（历史波次派单与旧评估报告已移入本机归档压缩包，不再留存仓库）。

## 核心文档

| 文档 | 说明 |
|---|---|
| [`README.md`](../README.md) | 构建、运行、发行包说明与许可概览 |
| [`plans/PROJECT_PLAN.md`](plans/PROJECT_PLAN.md) | `v0.1.0` 发布基线与后续迭代项 |
| [`plans/Pry_HDS_Rewrite_Architecture_Plan_v4.md`](plans/Pry_HDS_Rewrite_Architecture_Plan_v4.md) | HDS 启发持续叙事架构设计（v4） |
| [`architecture.md`](architecture.md) | `Pry.App` / `Pry.Client` / `Pry.Contracts` / `Pry.Api` / `Pry.Core` 分层职责 |
| [`api-v1.md`](api-v1.md) | HTTP / JSON / SSE 本地接口契约 |
| [`role-driven-companion.md`](role-driven-companion.md) | 角色驱动陪伴、互动与桌宠设计需求 |
| [`built-in-stickers-guide.md`](built-in-stickers-guide.md) | 添加与制作内置表情规范（目录/自动发现/纯文本零图机制/EmoteLab 合规） |
| [`desktop-pet-authoring-guide.md`](desktop-pet-authoring-guide.md) | 桌宠制作与适配规范（静态图/GIF/逐帧序列/Sprite Sheet `pet.json` 与矢量插件） |
| [`sticker-library.md`](sticker-library.md) | 表情库早期字段概览（以 `built-in-stickers-guide.md` 为准） |
| [`narrative-storage-contract.md`](narrative-storage-contract.md) | Narrator v2 持久化与状态契约 |
| [`memory-message-deletion-separation.md`](memory-message-deletion-separation.md) | 删消息与删记忆分离、`orphaned` 与撤销语义 |
| [`legacy-chain-deprecation.md`](legacy-chain-deprecation.md) | `HDS-010` 旧主链退役与快照锚点登记 |

## 护栏、许可与研究参考

| 文档 | 说明 |
|---|---|
| [`upstream-license-compatibility.md`](upstream-license-compatibility.md) | 上游项目许可核查、AGPL-3.0-only 边界与白名单（受自动化测试校验） |
| [`resource-limit-ledger.md`](resource-limit-ledger.md) | 全仓资源限额总盘与声明点对照（受自动化测试校验） |
| [`agent-engineering-standards.md`](agent-engineering-standards.md) | Agent 工程协作与交付验证规范 |
| [`decision-request-protocol.md`](decision-request-protocol.md) | 产品裁决请求四段式规范 |
| [`engineering-pitfalls.md`](engineering-pitfalls.md) | 工程踩坑与防复发记录 |
| [`research/README.md`](research/README.md) | 上游开源项目研究报告索引（含 HDS-Interlude、MaiBot、Satori 等源码阅读笔记） |
