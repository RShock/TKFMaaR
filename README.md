<!-- markdownlint-disable MD033 MD041 -->
<p align="center">
  <img alt="TKFMaaR" src="assets/logo.png" width="256" height="256" />
</p>

<div align="center">

# TKFMaaR

基于 [MaaFramework](https://github.com/MaaXYZ/MaaFramework) 的「天下布魔」日常自动化助手

RShock 维护版本，当前源码版本 **2.9.4**，在原 TKFMaa 项目基础上独立维护。

</div>

## 安装与使用

1. 从 [RShock/TKFMaaR Releases](https://github.com/RShock/TKFMaaR/releases/latest) 下载对应架构的 Windows 完整压缩包并解压。x64 电脑选择 `TKFMaaR-win-x86_64-v<版本号>.zip`，ARM64 电脑选择 `TKFMaaR-win-aarch64-v<版本号>.zip`。
2. 建议使用独立文件夹（如 `D:\TKFMaaR`）。若旧版在磁盘根目录报 `basePath` 错误，请将完整包解压到独立文件夹，无需另装 Python。运行 `DependencySetup_依赖库安装_win.bat`。
3. 运行 `MFAAvalonia.exe`

发布包包含 Python 3.12、MaaFramework 5.14.3 与 MFAAvalonia 2.16.2。启动时默认自动检查 `RShock/TKFMaaR` 的新版本，可在设置中关闭；发现更新后确认即可下载、在原目录安装并自动重启。通知中的「不再提示」会关闭自动检测和自动更新，仍可在更新设置中选择「手动更新」。

1.0 的部分版本曾错误关闭并锁定自动检查，无法通过远程发布自动解除；这些用户须手动下载并安装一次 1.1 或更新版本。安装后会恢复检查开关，之后保留用户自己的开关选择。

更新继续使用原安装目录，发布包不包含 `config/`、根 `appsettings.json` 或用户自定义关卡截图；启动时会备份并自动迁移同一安装目录的旧版商城、派遣设置和自定义关卡截图。自定义关卡截图保存在 `userdata/resource/image/UserStages/`，由第二资源包直接加载。设置快照和关卡保护见[更新与用户配置](docs/zh_cn/tasks/updates_and_userdata.md)。

## 注意事项

将模拟器分辨率设为 1920×1080。每轮任务连接 ADB 后检查设备原始分辨率，尺寸不符或无法读取时会记录错误并停止队列。 设备 DPI 与 480 不符时会记录警告，队列继续执行。

闪退的话设置里更换一下截图方式~
有问题可以提issue，最近没啥时间，有时间会尝试优化的❤️

## 主要功能

- [x] 启动游戏
- [x] 商城购买
- [x] 领取体力
- [x] 炼金订单
- [x] 每日派遣
- [x] [完成日常本](docs/zh_cn/tasks/daily_affairs.md)（扫荡、出征或卖出门票）
- [x] 消耗体力（随缘更新~）
- [x] 调教
- [x] 全境征才（为这顿醋包的饺子:)）
- [x] 奖励领取
- [x] 领取协会奖励（可设为仅周末）

## 免责声明

- 本项目仅用于节省本人日常重复操作时间，由于布魔加载时长不稳定所以**不保证稳定性**，使用中可能出现未预期的行为。
- 本项目**不修改游戏内存、不劫持网络通信、不绕过游戏安全机制**，仅模拟屏幕点击操作。
- 使用本软件产生的任何后果（包括但不限于账号异常、封禁、数据丢失）由使用者自行承担。开发者不对此负责。
- 如果您认为本项目的公开发布不妥，请通过 GitHub Issues 联系，我会立即处理。

## 致谢

- **[MaaFramework](https://github.com/MaaXYZ/MaaFramework)** — 自动化测试框架
- **[TKFMtool](https://github.com/BGFFw/TKFMtool.git)** — 全境征才参考
