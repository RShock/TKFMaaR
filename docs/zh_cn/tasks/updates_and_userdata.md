# 更新与用户配置

## 同目录更新

- 桌面发布包沿用 MFAAvalonia 的 GitHub 更新器，在同一安装目录内更新前端、native runtime 和程序资源。
- 发布包不包含 `config/`、根 `appsettings.json` 或用户自定义关卡截图，不会用发布默认值覆盖现有用户资料。
- 新版启动直接读取现有配置，不再运行配置迁移、跨目录导入或迁移状态检查，也不会弹出旧版导入或迁移失败窗口。
- 原有的 `.tkfm-import-request`、`.tkfm-first-run-*` 和 `.tkfm-userdata.json` 不再由启动组件处理。

## 用户截图

- 自定义活动入口图、关卡图和附属页面标记保存在安装目录 `userdata/resource/image/UserStages/`。
- `assets/interface.json` 将 `./userdata/resource` 作为官服和 erolab 的第二资源包，现有 `UserStages/...` 相对引用保持不变。
- 图片编辑、预览和运行都读写该持久目录；启动组件不再从旧 `resource/image/UserStages/` 自动复制图片。
- 发布包通过 `userdata/resource/image/README.txt` 保留用户截图资源包的目录结构。

## v2.4.0 资源加载失败

已下载 Windows x64 正式包的用户如果遇到「资源加载失败」，退出助手，在 `MFAAvalonia.exe` 同级目录新建 `userdata/resource/image/`，然后重新打开助手。`image` 可以留空，已有配置和截图可保留。
