# 功能流程总览

任务文档使用统一结构：功能目标、前置条件、流程图、关键分支、选项、实现映射、限制和完成状态。
任务文档只描述流程与实现，不记录测试结果。

流程图展示当前代码中的页面流转，并不代表所有分支均已实测。
后续优化页面顺序、识别条件、重试或结束逻辑时，同步更新流程图和文字说明；复杂任务分别绘制主流程与子流程。
图中应保留加载、弹窗、无可处理内容、重试上限、结束确认和已实现的错误路径，不把计划中的恢复能力画成现有行为。

```mermaid
flowchart TD
    Main[主界面]
    Login[启动游戏任务：可先启动MuMu再启动游戏] --> Main
    Main --> Friend[好友体力]
    Main --> Rewards[任务奖励]
    Main --> GuildReward[领取协会奖励]
    Assist[帮打 · 实验功能默认关闭] --> Axis[我要写轴 · 编辑本地轴]
    Assist --> Community[我要抄作业 · 预览网上轴并一键应用]
    Sidebar[助手侧栏「扫描角色卡池」] --> Roster[独立扫描]
    Main --> Alchemy[炼金订单]
    Main --> Dispatch[每日派遣]
    Main --> Shop[商城购买]
    Main --> Training[调教]
    Main --> Recruitment[全境征才]
    Main --> Affairs[完成日常本]
    Main --> Stamina[消耗体力]
    Manual[手动进入常规活动关卡列表] --> AutoBattle[自动战斗]
```

总览表示各功能的主要入口关系，不表示任务执行顺序；各任务的返回与异常分支见对应详情图。

| 功能         | 入口节点                             | 风险 | 文档                                                                                                      |
| ------------ | ------------------------------------ | ---- | --------------------------------------------------------------------------------------------------------- |
| 启动游戏     | `GameLoginStart` / `GameLoginLaunch` | 低   | [启动游戏](game_login.md)                                                                                 |
| 切换账号     | `AccountSwitchStart`                 | 高   | [切换账号](account_switch.md)，仅工口服；可勾选本次账号，块块自动拖到正中，对勾确认后登录并最多尝试 10 次 |
| 商城购买     | `DailyShopStart`                     | 高   | [商城购买](daily_shop.md)                                                                                 |
| 领取体力     | `DailyFriendStaminaStart`            | 低   | [领取体力](daily_friend_stamina.md)                                                                       |
| 炼金订单     | `DailyAlchemyOrdersStart`            | 中   | [炼金订单](daily_alchemy_orders.md)                                                                       |
| 每日派遣     | `DailyDispatchStart`                 | 中   | [每日派遣](daily_dispatch.md)                                                                             |
| 完成日常本   | `DailyAffairsStart`                  | 高   | [每日政务：扫荡、出征、卖出门票](daily_affairs.md)                                                       |
| 消耗体力     | `DailyStaminaStart`                  | 高   | [消耗体力](daily_stamina.md)                                                                              |
| 调教         | `DailyTrainingStart`                 | 高   | [调教](daily_training.md)                                                                                 |
| 全境征才     | `DailyRecruitmentStart`              | 高   | [全境征才](daily_recruitment.md)                                                                          |
| 奖励领取     | `DailyTaskRewardsStart`              | 中   | [奖励领取](daily_task_rewards.md)，含[角色强化两次](daily_character_upgrade.md)                           |
| 领取协会奖励 | `DailyGuildRewardStart`              | 低   | [领取协会奖励](daily_guild_reward.md)                                                                     |
| 帮打         | `BattleAssistStart`                  | 中   | [帮打（默认关闭）](battle_assist.md)                                                                      |
| 扫描角色卡池 | `CharacterRosterStart`               | 低   | [扫描角色卡池](character_roster.md)                                                                       |
| 自动战斗     | `AutoBattleStart`                    | 高   | [自动战斗](auto_battle.md)                                                                                |

详细 OCR、ROI、节点名和素材路径只在对应任务文档的实现映射中维护。
实机验证与调试记录由维护者在本地单独保存。

加载等待、礼包关闭与主界面恢复见 [公共主界面恢复](common_navigation.md)。

所有模块的故障重启或暂停、失败继续策略和恢复边界见 [统一异常恢复](task_recovery.md)。

消耗体力内的图片录制、命名配置及选择入口见[自定义活动关卡](custom_stage.md)。

- [配置每日定时执行](daily_schedule.md)：在「启动游戏」设置中配置定时时间和任务执行范围。
