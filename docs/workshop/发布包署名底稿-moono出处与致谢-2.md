# 发布包署名底稿：moono 出处 / 作者 / 许可证，与致谢清单（-2 版：BRUTAL 与 moono 许可定性拆分）

> 迁入说明：本稿保留 2026-12-08 的取证内容；本机用户名与绝对路径已清理，旧工作区文件未随该仓库迁入。

> 取证时间 2026-12-08 00:29–00:30　｜　方式：只读本地文档与官方分发包副本，未联网
> -2 版修订 2026-12-08：把「BRUTAL（框架）」与「oni-moono（本体）」两个对象的许可定性拆开写；BRUTAL 条款事实取自 2026-12-08 的许可原文核对（LICENSE.txt 3023 B / sha256 `ab9134d9abe56c65dedd0e51de166dc56f64595b`），**不是**本地分发包内的材料。本次修订同样未联网。
> 口径：每条事实带 `文件:行`；查不到的写「未记载」，不做推测。

## 一、moono 字段表（建议安装说明照此填写）

| 字段 | 值 | 依据 |
|---|---|---|
| 项目名 | oni-moono | `README.md:5`（自述）+ 仓库地址 |
| 定位 | 非官方的《缺氧》Unity 层替代品（替换引擎与脚本运行时，不是模组加载器） | `README.md:5`；`芋圆的更好的加载器/01-moono原理拆解.md:17` |
| 作者 | GitHub 账号 `tigin-backwards` | `README.md:30`、`README.md:296`（仓库 releases / issues 链接） |
| 作者真实姓名 | 未记载 | 分发包与工作区文档均无 |
| 仓库 | https://github.com/tigin-backwards/oni-moono | 同上 |
| 许可证（oni-moono 本体） | **All rights reserved**（保留所有权利，非开源许可） | `README.md:311-313` |
| 上游框架 | BRUTAL, Copyright (c) 2024 Ahwoo Limited，按 BRUTAL License v1.0 使用；该许可 = MIT 基座 + 三条归因附加（2.1 Credits 屏声明 / 2.2 开场显示 Brutal logo / 2.3 随附 NOTICE.txt），代码可复用但须履行归因义务 | 框架归属：`README.md:315`、`NOTICE.txt:1-3`；条款内容：2026-12-08 许可原文核对（LICENSE.txt 3023 B，sha256 `ab9134d9abe56c65dedd0e51de166dc56f64595b`），非本地分发包 |
| BRUTAL 条款全文 | 本地分发包内**确无**条款全文，`NOTICE.txt:3` 仅给出 ahwoo.com/brutal 指向（此点不变）；条款内容已于 2026-12-08 经许可原文核对确认，不再标「未证」 | 本地：`NOTICE.txt:3`；外部：2026-12-08 许可原文核对（LICENSE.txt 3023 B / sha256 `ab9134d9abe56c65dedd0e51de166dc56f64595b`） |
| 附带第三方 | Mesa 20.3.5（`NOTICE.txt:9-31`）、SGI GLU / SGI Free Software License B v2.0（`NOTICE.txt:35-64`）、.NET nethost MIT（`NOTICE.txt:68-93`） | 同左 |
| 干净室声明 | 未使用 Unity 源码或反编译程序集，uGUI/TextMeshPro/Timeline 按规格重写 | `README.md:319-324` |
| AI 参与（上游） | 作者自述「artisanally crafted by Claude」 | `README.md:6` |
| 分发包内许可文件 | 仅 `NOTICE.txt`，**无 LICENSE 文件** | `oni-moono/player/` 实测目录 |

### 一·补、许可定性对照（两个对象分开看，不可互串）

| 对象 | 许可 | 授予与义务 | 能不能直接抄代码 |
|---|---|---|---|
| **oni-moono（moono 本体，tigin-backwards）** | **All rights reserved**，非开源许可（`README.md:311-313`） | README 未授予任何使用 / 复制 / 再分发权利；`README.md:319-324` 为干净室声明 | **不能**。只能学原理（如「换脚本运行时而非换加载器」的收益判断），代码须独立重写 |
| **BRUTAL（moono 的上游框架，Ahwoo Limited）** | **BRUTAL License v1.0**：MIT 基座 + 三条归因附加 | 授予段含 use / copy / modify / merge / publish / distribute / sublicense / sell；附加义务为 2.1 Credits 屏声明、2.2 开场显示 Brutal logo、2.3 随附 NOTICE.txt；其 README 原文「The licence is based on MIT with an added attribution requirement.」「Ours is not yet OSI approved because we have not submitted it yet.」 | **能**（可抄、可改、可再分发），但必须履行上述三条归因义务 |

> 依据口径：moono 一行全部出自源文件已有的 `README.md` 行号；BRUTAL 一行出自 2026-12-08 的许可原文核对与 BRUTAL 仓库 README 原文，**不是**本地分发包内的材料——本地包内只有 `NOTICE.txt:1-3` 的指路。BRUTAL 尚未提交 OSI 审批，但这不影响其授予条款按 MIT 基座生效。
> **定性边界**：moono 的 ARR 只形容 moono，不得拿来形容 BRUTAL；BRUTAL 的「可抄 + 归因」也只形容 BRUTAL，不得拿来形容 moono。

**要点三条（写进说明时最容易被追问）**
1. oni-moono 本体许可不是 MIT/Apache 之类：README 明写 All rights reserved（`README.md:311-313`）。引用其原理可以做，直接拷其代码不行——与 `README.md:319-324` 的干净室声明方向一致。**此定性只适用于 moono 本体。**
2. BRUTAL 不是 All Rights Reserved：它是 MIT 基座 + 三条归因附加（2.1 Credits 屏声明、2.2 开场显示 Brutal logo、2.3 随附 NOTICE.txt）。其代码可以抄，但须履行归因义务；依据是 2026-12-08 的许可原文核对，非本地分发包。
3. 工作区 `MonoShim/README.md` 全文 **未出现** moono 的出处、作者或许可证字样（已 grep 确认），所以 B 路线发布包要致谢 moono，事实只能取自旧工作区的 oni-moono 本地取证副本（由 `芋圆的更好的加载器/07-交接.md:50` 记录）与 `芋圆的更好的加载器/` 各文档。该取证副本未随本仓库迁入；本稿只保留结论与出处线索，不记录本机路径。

## 二、本项目贡献者清单

| 角色 | 署名 | 依据 |
|---|---|---|
| 作者 / 实测 / 取舍 / 发布 | 芋圆（用户本人） | `创意工坊上传/YuyuanPerfFix/manifest.xml:5`、`ModFixDoctor/manifest.xml:5`；`简介相关/创意工坊/创意工坊简介_中文_BBCode.txt:90` |
| AI 协作 | Claude / DeepSeek | `创意工坊简介_中文_BBCode.txt:88`、`:90`（反编译原生程序集、定位热点、写 Harmony 补丁与配置项） |
| 被致谢的模组作者 | Erodenn（Better Merchants）、207号公民（销赃职业扩展）、Van（赃物热度显示）、Akize（物品名显示） | `创意工坊简介_中文_BBCode.txt:94` |
| 游戏方 | Questing Goose Studio、tinyBuild（开发商 / 发行商）+ 官方模组 API 文档 | `创意工坊简介_中文_BBCode.txt:95` |
| 工具链 | w64devkit 2.12.0（skeeto） | `MonoShim/README.md:198-199`（`:197` 注明不进交付包） |

> 说明：`创意工坊简介_中文_BBCode.txt:66-69` 推荐的四个独立模组（chiqingsan / 啊啊啊啊 / 本地自用 Mod / Deep Seek Harness 的 PerfWatch）是「推荐」而非贡献者，不要写进致谢。

## 三、可粘贴草稿：「灵感来源与致谢」

```
本模组不是一个孤立的补丁，它站在几份公开工作的肩上：

灵感与前提
- oni-moono（github.com/tigin-backwards/oni-moono，作者 tigin-backwards）。
  一个非官方的《缺氧》Unity 层替代实现，我们从中学习了「换掉脚本运行时
  而非换加载器」的收益判断；其许可为 All rights reserved，本项目未包含其任何代码，
  相关机制为独立重写（干净室），详见其 README 的 License 与 Cleanroom 段落。
- oni-moono 基于 BRUTAL 框架（Copyright (c) 2024 Ahwoo Limited，BRUTAL License v1.0）。

本项目由 芋圆 完成实际测试、取舍与发布；代码在 AI（Claude / DeepSeek）协助下完成，
包括反编译原生程序集、定位热点、编写 Harmony 补丁与配置项。
也致谢 Erodenn、207号公民、Van、Akize 等模组作者的公开实现带来的启发，
以及 Questing Goose Studio / tinyBuild 提供的官方模组 API 文档。
```

（10 行正文／含空行 17 行；若要压到 5 行，删掉 BRUTAL 那一段与括号内工具链说明即可，moono 的许可与干净室两句必须留。）

## 四、未证 / 边界

- BRUTAL License v1.0 条款全文：本地分发包内确无全文（`NOTICE.txt:3` 只给链接），此点不变；条款内容已由 2026-12-08 的许可原文核对确认（LICENSE.txt 3023 B、sha256 `ab9134d9abe56c65dedd0e51de166dc56f64595b`、授予段与 2.1/2.2/2.3 三条义务），故不再列为「未证」。本次修订未联网，未重新下载原文。
- oni-moono 的许可定性不变：All rights reserved，非开源，只可学原理、不可直接拷其代码（`README.md:311-313`）。
- tigin-backwards 的真实姓名 / 组织：未记载。
- moono 的具体版本号：本地副本与文档均未标注版本；如需写版本，得回仓库 releases 页核对（本次未联网）。
