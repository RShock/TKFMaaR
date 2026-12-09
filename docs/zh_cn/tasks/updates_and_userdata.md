# 更新与用户配置

## 同目录更新

- 桌面发布包沿用 MFAAvalonia 的 GitHub 更新器，在同一安装目录内更新前端、native runtime 和程序资源。
- 更新通知可选择「不再提示」。此操作会清除当前更新提示，并在当前配置中关闭自动检测和自动更新，重启后继续生效。可在「设置 → 更新设置」重新开启自动检测。
- 「设置 → 更新设置 → 手动更新」会检查并安装本项目的可用更新。该按钮在关闭自动更新后仍可使用。
- 发布包不包含 `config/`、根 `appsettings.json` 或用户自定义关卡截图，不会用发布默认值覆盖现有用户资料。
- 新版启动自动迁移同安装目录中的旧版商城和派遣选项，并补齐缺失的更新设置。检测到待迁移数据时，先将相关原文件备份到 `backup/userdata-*`。
- 手动跨安装目录导入入口已移除。同目录迁移失败时记录到 `logs/tkfm-startup.log`，助手继续启动。

## 用户截图

- 自定义活动入口图、关卡图和附属页面标记保存在安装目录 `userdata/resource/image/UserStages/`。
- `assets/interface.json` 将 `./userdata/resource` 作为官服和 erolab 的第二资源包，现有 `UserStages/...` 相对引用保持不变。
- 图片编辑、预览和运行使用该持久目录。启动组件会复制同一安装目录下旧 `resource/image/UserStages/` 内尚未迁入的截图，保留旧文件和持久目录中已有的同名文件。
- 发布包通过 `userdata/resource/image/README.txt` 保留用户截图资源包的目录结构。

## v2.4.0 资源加载失败

已下载 Windows x64 正式包的用户如果遇到「资源加载失败」，退出助手，在 `MFAAvalonia.exe` 同级目录新建 `userdata/resource/image/`，然后重新打开助手。`image` 可以留空，已有配置和截图可保留。
