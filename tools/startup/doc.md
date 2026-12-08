# 桌面启动组件

## 用途

- 在不修改 MFAAvalonia EXE/DLL 的前提下，通过 .NET StartupHook 注册桌面诊断与启动扩展。
- 启动组件在前端读取界面配置前运行，但不迁移、导入或重写用户配置。

## 模块

- `StartupHook.cs` 注册错误日志导出、日志留存、定时任务引导及模拟器连接兼容入口；附属步骤失败只写日志，不弹窗、不阻断前端启动。
- `ErrorLogExport.cs` 导出最近三天的前端日志、原生追踪和故障截图。
- `NativeTraceRetention.cs` 管理安装目录 `debug/` 顶层的原生轮转日志。
- `ScheduleBootstrap.cs` 在前端连接设备前加载定时、后台和角色卡池导航扩展。
- `EmulatorConnectionDefaults.cs` 补齐跟随 ADB 模式的 MuMu 启动参数。
- `EmulatorInventory.cs` 读取 Windows 安装记录，调用 MuMu 和雷电的只读管理命令枚举实例。用户补录的管理程序由前端传入，单次查询有超时。

## 约束

- 用户配置、实例和自定义关卡截图仍由前端及资源扩展直接读写，不在启动阶段做版本迁移。
- 不再创建或处理 `.tkfm-import-request`、首次迁移标记和导入锁，也不显示旧版导入或迁移错误窗口。
- 启动诊断异常必须写入 `logs/tkfm-startup.log` 后继续，不能因为诊断或扩展初始化失败而阻止主界面启动。
- 开发启动和发布构建使用 `tools/install_startup.py` 安装 `TkfmStartup.dll`，并清理旧 `TkfmFirstRun` Hook 配置。
