# 角色卡池扫描

在桌面助手左侧「截图」下方打开「扫描角色卡池」。点击「开始扫描」即可扫描主页当前实例的卡池。扫描期间可以停止，导出文件可通过「打开导出目录」查看。设备忙碌时需等当前任务结束。

扫描从游戏主界面进入「角色」，也支持已打开的角色页与筛选面板。完成后导出结果并返回游戏主界面。

```mermaid
flowchart TD
    Entry[主界面或角色页] --> Filter[恢复默认并核对筛选和排序]
    Filter --> Start[定位列表最左端]
    Filter -->|筛选状态无法确认| Stop[停止并记录原因]
    Start --> Read[点选当前卡片并确认细边框]
    Read --> Fields[读取卡片右上角必杀技与下方名字]
    Fields -->|本屏还有未读卡片| Read
    Fields -->|本屏处理完毕| Swipe[向左滑动并核对重叠卡片]
    Swipe -->|仍有未读卡片| Read
    Swipe -->|两次滑动确认末尾| Save[导出 JSON 并返回主界面]
    Start -->|无法确认边界| Stop
    Read -->|无法确认选中位置| Stop
    Fields -->|名称未确认| Mark[记录序号和 OCR 候选后继续读取]
    Swipe -->|无法确认连续性| Stop
```

- 扫描按必杀技等级排序，关闭优先排序最爱角色，只开启 SSR，并确认 SR、R、N 均关闭。
- 下方卡条的 `SKILL` 图标用于定位。青色上沿和紫色下沿同时出现时才接受选中状态。编队中的卡带半透明遮罩，技能仍可读。
- 名字使用卡条下方固定区域的局部 OCR。先查简繁正式名称及已记录别名，未精确命中时允许最多 3 次字符操作。新增或删除各计 1 次，替换计 2 次。最近候选须唯一，两帧须同指一个角色 ID。通常读取三帧，分歧时最多复读到六帧。必杀技用 I 至 V 的实机镂空模板匹配，并在多帧中保留各等级的最高匹配分数。
- 必杀技Lv 排序会形成连续等级组。程序同时验证升序与降序，采用整段最一致的分组；模板漏读或把 III 误读为 I 时，按相邻卡片和组边界复核，无法形成连续分组则停止。
- 滑动距离以一屏内读取约 4 到 5 张卡为目标，实际新增数量取决于两侧卡片是否完整。相邻画面的重叠卡片用于核对顺序，同名卡片各保留一条。到达右边界并确认扫描连续后才写入结果。
- 导出目录为助手运行目录下的 `config/character-roster/`。普通扫描的 JSON 包含名字、网站 ID 和 `ultimate_level`。角色无法确认时保留序号与 OCR 候选继续扫描，完成后在「扫描结果」列出。最近一次完成的结果按实例保存，新扫描完成时覆盖，重启后可继续查看。`.tenkaassist.txt` 和 `.make-url.txt` 只包含角色与等级均已确认的卡片。已有角色少于 192 张的账号同样可用。
- 点击「复制 TenkaAssist 导入码」，可在 TenkaAssist 的「持有角色」页面粘贴。点击「打开打桩网」，在默认浏览器载入本轮卡池。链接将角色 ID 和必杀技等级按原顺序分别填入 `list` 和 `bond`，其余参数沿用示例配置。

实现入口为 `CharacterRosterStart`。页面导航在 `assets/resource/pipeline/character_roster.json`，筛选识别与扫描在 `agent/character_roster.py`，导入码和打桩网链接由 `agent/tenkaassist_roster.py` 生成，素材位于 `assets/resource/image/CharacterRoster/`。目录来源与修订见 `agent/tenkaassist_ssr.json`。

[TenkaAssist 持有角色页面](https://inittt.github.io/tenkaassist/have/) · [导入导出源码](https://github.com/inittt/tenkaassist/blob/8b57317d839bb653403ac177d3afa886caf4ef1f/have/have.js) · [TKFM Data Room](https://tkfmdata.com/)
