# 芋圆性能修复补丁 · 创意工坊发布素材

- 游戏 AppID：`4348910`；已有工坊条目：`3844738571`。
- 版本以 `artifacts/current/manifest.xml` 的 `ModVersion` 为准；该清单必须与仓库根 `manifest.xml` 一致。
- VDF 不指定 `visibility`，更新已有条目不主动改可见性；核对工坊页面后再由本人决定是否公开。

## 本地素材

| 路径 | 用途 |
|---|---|
| `artifacts/current/manifest.xml`、`artifacts/current/YuyuanPerfFix.dll` | 唯一上传载荷；`src/bin/Release` 的构建产物经人工审核后再同步到这里 |
| `assets/preview.png` | 封面，由 VDF 的 `previewfile` 引用 |
| `docs/workshop/创意工坊简介.md` | 中英文简介的唯一源文；同目录有生成后的两份 BBCode 与 HTML 预览 |
| `docs/workshop/创意工坊简介_中文_BBCode.txt`、`创意工坊简介_English_BBCode.txt` | 由 `tools/make_bbcode.py` 生成，供 `make_upload_vdf.py` 写入 VDF |
| `tools/upload_zh.vdf`、`tools/upload_en.vdf` | 本机生成的 VDF，已被 `.gitignore` 排除，不纳入版本控制 |
| `tools/make_upload_vdf.py` | 从当前载荷、封面、更新说明与两份 BBCode 整份生成 VDF；`--check` 只读校验 |
| `tools/upload_zh.bat`、`tools/upload_en.bat` | 本模组自己的中文／英文手动上传入口，二选一，仅允许用户本人在审查放行后运行 |

两个 VDF 指向同一个工坊条目。两份 bat 是替代关系，不要连续运行：执行 `upload_en.bat` 会把条目标题和简介改成英文，执行 `upload_zh.bat` 则提交中文标题和简介。需要英文翻译但想保留中文简介时，可把 `docs/workshop/创意工坊简介_English_BBCode.txt` 的内容粘贴到 Steam 条目编辑页的英文栏。

## 重新生成和核对

以下命令可在仓库根目录运行；脚本按自身位置定位仓库根，因此也可以从其他工作目录用相应的脚本路径调用：

```powershell
python tools/make_bbcode.py
python tools/make_upload_vdf.py
python tools/make_upload_vdf.py --check
```

- 默认只更新 `tools/` 下的两份本地 VDF，不写仓库外的目录。只有显式传入 `--stage-dir <目录>` 才会再向该目录写一份副本；该目录不存在时会创建。
- `--check` 只读比对当前 VDF 与载荷、封面、简介源文及版本，要求字段、`contentfolder`、`publishedfileid` 3844738571 都一致；不改写任何文件。与 `--stage-dir` 同用时还会核对那处副本。
- 生成器把 BBCode 用真实换行写入 `description`，并回读核对正文逐字一致。文本中禁用 ASCII 双引号和反斜杠：简介改用弯引号，路径用 `/`；源文含这些字符时脚本会报出位置并停止，不会转义后继续生成。确需保留线上简介时可加 `--no-desc`，再到 Steam 页面手动粘贴 BBCode。
- 改动简介源文、标题、更新说明、版本或载荷后必须重跑生成器，不能手改 VDF。

`make_preview.py` 是可选的封面生成器：它从 `WINDIR` 指向的 Windows 字体目录读取微软雅黑（Microsoft YaHei，`msyhbd.ttc` 和 `msyh.ttc`），并使用 Pillow。仓库不分发字体；缺少字体或 Pillow 时会给出明确错误，但不影响 C# 构建或 VDF 的生成、检查。若需要重建封面，运行 `python tools/make_preview.py`，输出到 `assets/preview.png`。

## 用户手动上传（审查放行后）

1. 双击 `tools/upload_zh.bat`（中文）或 `tools/upload_en.bat`（英文），二选一。脚本只检查对应语言的 VDF、`artifacts/current/` 的唯一载荷及条目 ID 3844738571，并显示路径与确认提示。
2. 路径正确、载荷为当前版本且审查已放行再确认。批处理只接收账号名；密码和 Steam Guard 由本人直接在 SteamCMD 输入，不写入脚本。
3. 在 SteamCMD 输出中核对 `Success. Updated item 3844738571`；仅有进程退出码不代表上传成功。然后核对工坊页面的版本、封面、简介和可见性。

脚本从 `STEAMCMD_EXE`、`PATH` 或各盘根目录的 `STEAMCMD` 文件夹查找 SteamCMD。若安装在其他位置，用环境变量 `STEAMCMD_EXE` 指定到 `steamcmd.exe` 的完整路径。

Agent 不得运行上传批处理，不代登录、不代输密码或 Steam Guard，不代签协议。
