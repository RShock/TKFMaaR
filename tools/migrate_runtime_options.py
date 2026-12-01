"""Preserve task choices and use one controller for task and preview capture."""

import argparse
import copy
import json
import shutil
from pathlib import Path


def find_count(options):
    for option in options:
        if option.get("name") == "全境征才循环次数":
            return option
        nested = find_count(option.get("sub_options", []))
        if nested is not None:
            return nested
    return None


def migrate_daily_affairs_options(config):
    # Fill only missing options, including on configurations migrated by older versions.
    for task in config.get("TaskItems", []):
        if task.get("entry") not in {"DailyStaminaStart", "CustomStageStart"}:
            continue
        options = task.setdefault("option", [])
        existing = {option.get("name") for option in options}
        for name in ("每日政务战争演习", "每日政务情报搜集", "每日政务商业经营"):
            if name not in existing:
                options.append({"name": name, "index": 0})
    config["TkfmDailyAffairsOptionsV1"] = True


def migrate_account_switch_task(config):
    current_tasks = config.setdefault("CurrentTasks", [])
    account_entry = "切换账号<|||>AccountSwitchStart"
    if not any(item.endswith("<|||>AccountSwitchStart") for item in current_tasks):
        index = next(
            (i + 1 for i, item in enumerate(current_tasks) if item.startswith("启动游戏<|||>")),
            len(current_tasks),
        )
        current_tasks.insert(index, account_entry)

    tasks = config.setdefault("TaskItems", [])
    if not any(task.get("entry") == "AccountSwitchStart" for task in tasks):
        task = {"name": "切换账号", "entry": "AccountSwitchStart"}
        index = next(
            (i + 1 for i, item in enumerate(tasks) if item.get("entry") == "GameLoginStart"),
            len(tasks),
        )
        tasks.insert(index, task)


def migrate(config):
    # This also applies to instances whose task choices were already migrated.
    config["UseSeparateScreenshotTasker"] = False
    migrate_daily_affairs_options(config)
    migrate_account_switch_task(config)
    if config.get("TkfmGameOptionsV2") is True:
        return
    tasks = config.get("TaskItems", [])
    login = next((task for task in tasks if task.get("entry") == "GameLoginStart"), {})
    server = next((o for o in login.get("option", []) if o.get("name") == "选择服务器"), {})
    if config.get("Resource", "官服") == "官服" and server.get("index") == 1:
        config["Resource"] = "erolab服务器"
    for task in tasks:
        if task.get("entry") != "DailyRecruitmentStart":
            continue
        options = task.get("option", [])
        count = copy.deepcopy(find_count(options)) or {"name": "全境征才循环次数", "data": {"次数": "4"}}
        count.pop("pipeline_override", None)
        task["option"] = [
            o for o in options if o.get("name") not in {"全境征才立即招募", "全境征才循环次数"}
        ] + [count]
        overrides = task.get("pipeline_override", {})
        for node in ("DailyRecruitmentCycleGate", "DailyRecruitmentAfterSlots", "DailyRecruitmentCollectResults"):
            overrides.pop(node, None)
        overrides.get("DailyRecruitmentBudgetConfig", {}).get("attach", {}).pop("immediate", None)
    config["TkfmGameOptionsV2"] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--instances", type=Path, required=True)
    parser.add_argument("--backup", type=Path, required=True)
    args = parser.parse_args()
    changed = 0
    for path in sorted(args.instances.glob("*.json")):
        config = json.loads(path.read_text(encoding="utf-8-sig"))
        before = copy.deepcopy(config)
        migrate(config)
        if config == before:
            continue
        args.backup.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, args.backup / path.name)
        path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        changed += 1
    print(f"已迁移 {changed} 份实例配置（原配置已备份）")


if __name__ == "__main__":
    main()
