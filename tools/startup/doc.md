# 桌面启动组件

## 用途

- 在不修改 MFAAvalonia EXE/DLL 的前提下，通过 .NET StartupHook 注册桌面诊断与启动扩展。
- 启动组件在前端读取界面配置前执行同目录兼容迁移。

## 模块

- `UserDataMigration.RetireChristmasStage` 只移除未改动的「圣诞45体」预置和明确关联的独立 `CustomStageStart`。关卡过期不能删除 `TaskItems` 内的 `DailyStaminaStart`；仅清除该行的关卡引用并标为待重选，保留勾选、顺序、资源设置和独立记录。
- `RestoreChristmasRows` 只对有旧清理标记且未处理过修复的实例，从同目录最近的迁移前备份重建误删行。核对未删体力行的标识，手动补回或证据不足时不插入。不得还原整份配置或在用户后续删行时再次补回。
- `StartupHook.cs` 在任何前端路径读取前处理安装目录兼容，然后注册错误日志导出、日志留存、定时任务引导及模拟器连接兼容入口。除安装目录无法兼容外，附属步骤失败只写日志，不弹窗、不阻断前端启动。
- `InstallRootCompatibility.cs` 在 Windows 盘符根目录运行时，将当前进程基目录表示为 `D:\.\`，避免 MFAAvalonia 去尾斜杠后将 `D:` 传给 Agent。普通目录及有效 UNC 不改动，不更改工作目录。无法安全解析时恢复原值、记录日志，并在交互启动时异步提示使用独立文件夹。
- `UserDataMigration.SplitDailyTimes` 在前端绑定前拆分启动游戏的旧多时间输入，保留顺序、开关和首个非重复的三个时间。已分行的不覆盖，旧配置保留在迁移备份。
- `UserDataMigration.SplitDailyAffairs` 在前端读取配置前将旧体力行拆为日常本与体力行，分别沿用原勾选，迁移三项门票模式并保留关卡标识。同步 `CurrentTasks` 和 `TaskItems`，完成后不得因用户取消勾选、删除或排序而重新插入。开发与发布共用本迁移。
- `UserDataMigration.cs` 备份并转换本安装目录的旧商城和派遣选项，补齐缺失的更新默认配置，并复制旧 `resource/image/UserStages/` 中尚未迁入的截图。`ShopOptionsMigration.cs` 按已保存的商品 ID 拆分清单并转换旧材料折扣开关，保留空清单和已有独立设置。
- `ErrorLogExport.cs` 导出最近三天的前端日志、原生追踪和故障截图。
- `NativeTraceRetention.cs` 管理安装目录 `debug/` 顶层的原生轮转日志。
- `DesktopWindowCompatibility.cs` 在 MFAAvalonia 2.16.2 主窗口显示前跳过首次教程，并移除标题栏更新文字的渐变动画，避免画刷类型转换异常。
- `UpdateNotificationSettings.cs` 在启动检查前为原生资源更新通知补充「不再提示」。按通知标题及原生按钮识别新版提示。点击后在当前配置保存关闭自动检测和自动更新，清除标题栏提示，并标记旧更新策略已迁移。
- `BattleAxisIO.cs` 和注册入口受 `TKFM_BATTLE_ASSIST` 编译符号控制。默认不编译轴文件转换和分享服务，运行时设置不能启用。
- `ScheduleBootstrap.cs` 在前端连接设备前加载定时、后台和角色卡池导航扩展。
- `EmulatorConnectionDefaults.cs` 补齐跟随 ADB 模式的 MuMu 启动参数。
- `AdbRefreshGuard.cs` 在 Windows 独立后台线程观察本前端启动的 adb.exe（可经一层系统 cmd.exe）。启动首分钟每 400ms 采样，超时 4 秒；预检连续失败后 15 秒内缩至 1.2 秒，设备列表恢复即撤销加速。首分钟之后超时 20 秒。仅处理指定 IPv4 目标 connect/disconnect、devices [-l] 及限定的 Android ID、开机状态、机型只读查询。无法确认进程归属、路径或命令时不干预；不重启共享服务、不自动重试。
- `SharedAdbRecovery.cs` 仅管理 Windows 回环 5037。启动即后台只读预检，不依赖界面线程，不直接重启。按实例默认关闭自动恢复，明确开启后才可自动重启服务；自动模式连续两次失败才恢复。核实唯一监听 PID、路径和 ADB 服务命令，先请求退出再限时强退；使用选定 adb.exe 重启并重连原 IPv4 目标。进程内互斥、冷却 5 分钟，不接管自定义服务。
- `EmulatorInventory.cs` 读取 Windows 安装记录，调用 MuMu 和雷电的只读管理命令枚举实例。用户补录的管理程序由前端传入，单次查询有超时。
- MuMu 的 `info` 与指定实例的 `adb` 查询都读取 `adb_host_ip` / `adb_host` 和 `adb_port`。保留回环地址，桥接仅接受标准私网 IPv4 和有效端口；不用任意主机名、公网地址或其他实例的结果。

## 约束

- 同目录启动迁移前将有效的全局配置、根设置及非空任务实例按原路径快照到 `backup/settings/`，相同内容跳过，保留前一版 `.bak`。不自动恢复账号和定时任务，不随诊断导出。

- 自动迁移只在有待写入的配置或截图时备份相关原文件至 `backup/userdata-*`。图片保留原文件，目标同名图片优先保留，冲突写入启动日志。迁移只访问本安装目录，不跟随链接或联接。
- 手动跨安装目录导入入口已移除。自动迁移使用独立的 `.tkfm-userdata-migration.lock` 避免同时改写，失败写启动日志。
- 启动诊断异常必须写入 `logs/tkfm-startup.log` 后继续，不能因为诊断或扩展初始化失败而阻止主界面启动。
- 开发启动和发布构建使用 `tools/install_startup.py` 安装 `TkfmStartup.dll`，并清理旧 `TkfmFirstRun` Hook 配置。

## 发布冒烟测试

- `pwsh -File tools/smoke/run_update_smoke.ps1 -Package <Windows x64 包目录>` 启动隔离副本，用固定版本和发布说明显示标题栏更新入口与通知。测试以纯色前景重新应用样式，检查两个控件确实进入可见布局，并捕获渐变画刷异常。
- 发布流程对同一构建的 Windows x64 包执行一次。探针仅注入测试副本，使用临时配置关闭实际更新检测与自动启动，并为连接探测指定无法匹配任何窗口的控制器。
