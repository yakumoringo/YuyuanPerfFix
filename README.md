# 芋圆性能修复补丁（YuyuanPerfFix）

《深空当铺》（Probably Stolen）的 Harmony 性能修复模组。当前版本 **0.13.50**，版本以 [`manifest.xml`](manifest.xml) 中的 `ModVersion` 为准。

本模组优化库存操作、店铺界面、液体结算、读档与存档等热点；不添加物品，也不需要开新档。功能与开关的完整说明见[创意工坊简介源文](docs/workshop/创意工坊简介.md)。

## 目录与文档导航

| 路径 | 内容 |
| --- | --- |
| `src/` | 现行 C# 源码与 `PerfDoctor.csproj`；构建产物写入 `src/bin/` 与 `src/obj/`（均为本地产物，不入库） |
| `manifest.xml` | 模组清单；仓库版本与构建版本都取自其中的 `ModVersion` |
| `artifacts/current/` | **唯一上传载荷**：`YuyuanPerfFix.dll` 与 `manifest.xml` |
| `artifacts/versions/` | 历史版本快照位置（本次迁移没有可迁入的历史版本） |
| `assets/` | 工坊封面源图 `1.png` 与生成的 `preview.png` |
| `tools/` | 工坊文案、VDF 生成与校验工具；说明见[上传说明](tools/README-上传说明.md) |
| [`docs/workshop/`](docs/workshop/创意工坊简介.md) | 中英文工坊简介唯一源文及生成的 BBCode、预览 |
| [`docs/changelog/`](docs/changelog/更新日志.md) | 更新记录与按版本保存的历史条目 |
| [`docs/handoff/`](docs/handoff/交接报告-20261226-探针迁出.md) | 0.13.50 探针迁出的交接报告（迁移前工作区记录） |
| [`docs/migration/`](docs/migration/README.md) | 迁入文件的逐文件来源、字节数、SHA-256 与排除报告 |
| [`docs/archive/`](docs/archive/README.md) | 历史代码、旧规范与归档说明；仅作追溯，**不是现行规则、构建输入或上传来源** |
| `docs/agents/` | [Issue tracker 约定](docs/agents/issue-tracker.md)、[triage 标签](docs/agents/triage-labels.md)、[领域文档约定](docs/agents/domain.md) |
| [`AGENTS.md`](AGENTS.md) | 现行协作规则入口 |

`AGENTS.md` 是现行规则入口；`docs/archive/子项目规范与准则/README.md` 只是旧规范的历史副本，不再指导现行工作。旧工作区的 `[模组][有上传]YuyuanPerfFix` 目录保留为只读回退快照；本仓库是唯一新真源。

## 本地构建

需要 .NET SDK，以及本机《深空当铺》安装目录下的 `Probably Stolen_Data/Managed` 目录。`ManagedDir` **必须显式传入**，项目不保存任何默认路径；该目录须含 `Assembly-CSharp.dll`、`0Harmony.dll` 及所需的 UnityEngine 程序集。未传入、目录不存在或缺少任一所需 DLL 时，构建会立即给出错误。

在仓库根目录运行（把 `<游戏安装目录>` 换成实际目录后即可复制执行）：

```powershell
dotnet build src/PerfDoctor.csproj -c Release -p:ManagedDir="<游戏安装目录>/Probably Stolen_Data/Managed"
```

成功标准是 **0 warning、0 error**。产物为 `src/bin/Release/YuyuanPerfFix.dll`。构建输出不是上传载荷：审核通过后，由维护者将新的 DLL 和同步后的 `manifest.xml` 放入 `artifacts/current/`；不要保留第二份载荷副本。

## 工坊 VDF 与封面

在仓库根目录运行：

```powershell
python tools/make_bbcode.py
python tools/make_upload_vdf.py
python tools/make_upload_vdf.py --check
```

- 默认只在 `tools/` 生成 `upload_zh.vdf` 与 `upload_en.vdf`；这两个 VDF 已被 `.gitignore` 排除，不入库。
- 只有显式传入 `--stage-dir <目录>` 才会额外写一份副本；`--check` 只读校验字段、`contentfolder`、封面、版本与工坊条目 ID `3844738571`，不修改文件。
- 改了简介、标题、更新说明、版本、封面或载荷后，须重新生成 VDF，不能手改 VDF。完整命令与限制见[上传说明](tools/README-上传说明.md)。

封面生成是可选的：`python tools/make_preview.py` 需要 Pillow，并从 `WINDIR` 指向的 Windows 字体目录读取微软雅黑（Microsoft YaHei，`msyhbd.ttc`、`msyh.ttc`）。仓库不分发字体；缺字体或 Pillow 时会给出明确错误，但不影响 C# 构建或 VDF 的生成、检查。

## 人工上传边界

游戏 AppID 为 `4348910`，已有工坊条目为 `3844738571`。审查通过且 `artifacts/current/` 指向当前版本后，由**用户本人**手动执行上传：

1. 在 `tools/upload_zh.bat`（中文）与 `tools/upload_en.bat`（英文）中二选一；两份脚本是替代关系，不要都运行。
2. 核对脚本显示的载荷路径、VDF 与条目 ID，确认后再按提示操作；账号名可以输入，密码与 Steam Guard 由本人直接在 SteamCMD 中输入。
3. 在 SteamCMD 输出中看到 `Success. Updated item 3844738571` 后，再检查工坊页面的版本、封面、简介与可见性。仅有退出码不代表上传成功。

> **Agent 禁区：** Agent 不得运行 `tools/upload_zh.bat`、`tools/upload_en.bat` 或 SteamCMD，不得上传或部署。上传只能由用户本人手动确认并执行。详见 [`AGENTS.md`](AGENTS.md) 与[上传说明](tools/README-上传说明.md)。

## 许可

本仓库采用 [MIT License](LICENSE) 许可。
