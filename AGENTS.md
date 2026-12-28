## Agent skills

### Issue tracker

GitHub Issues in `yakumoringo/YuyuanPerfFix`, managed with the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

The five canonical triage roles map 1:1 to the same GitHub label names. See `docs/agents/triage-labels.md`.

### Domain docs

`single-context`: one root `GLOSSARY.md` and `docs/adr/`. See `docs/agents/domain.md`.

### 上传与部署边界

- Agent **不得**运行 `tools/upload_zh.bat`、`tools/upload_en.bat` 或 SteamCMD，不得上传或部署；上传只能由用户本人手动确认并执行。
- 上传载荷、构建产物与素材的说明见 [tools/README-上传说明.md](tools/README-上传说明.md)；`artifacts/current/` 是唯一上传载荷。
