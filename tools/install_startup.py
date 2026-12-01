"""Install the desktop startup hook without changing frontend binaries."""

import argparse
import json
import shutil
from pathlib import Path

LEGACY_HOOKS = ("TkfmFirstRun",)
STARTUP_HOOK = "TkfmStartup"
STARTUP_VERSION = "1.0.0"


def remove_dependency(deps: dict, name: str) -> None:
    prefix = f"{name}/"
    for target in deps.get("targets", {}).values():
        for library_name, library in list(target.items()):
            if library_name.startswith(prefix):
                del target[library_name]
                continue
            dependencies = library.get("dependencies") if isinstance(library, dict) else None
            if isinstance(dependencies, dict):
                dependencies.pop(name, None)
    libraries = deps.get("libraries", {})
    for library_name in list(libraries):
        if library_name.startswith(prefix):
            del libraries[library_name]


def install_startup(runtime: Path, assembly: Path):
    runtime = runtime.resolve()
    if not assembly.is_file():
        raise FileNotFoundError(f"缺少启动模块：{assembly}")
    for name in ("MFAAvalonia.runtimeconfig.json", "MFAAvalonia.deps.json"):
        if not (runtime / name).is_file():
            raise FileNotFoundError(f"缺少前端启动配置：{runtime / name}")

    for legacy in LEGACY_HOOKS:
        (runtime / f"{legacy}.dll").unlink(missing_ok=True)
    (runtime / f"{STARTUP_HOOK}.dll").unlink(missing_ok=True)
    shutil.copy2(assembly, runtime / f"{STARTUP_HOOK}.dll")

    migration = (runtime / "migration").resolve()
    if migration.is_dir() and migration.parent == runtime and not migration.is_symlink():
        shutil.rmtree(migration)
    for name in (
        ".tkfm-first-run-migration.json",
        ".tkfm-first-run-migration.lock",
        ".tkfm-first-run-import.lock",
        ".tkfm-import-request",
        ".tkfm-userdata.json",
    ):
        (runtime / name).unlink(missing_ok=True)

    deps_path = runtime / "MFAAvalonia.deps.json"
    deps = json.loads(deps_path.read_text(encoding="utf-8-sig"))
    for legacy in LEGACY_HOOKS:
        remove_dependency(deps, legacy)
    remove_dependency(deps, STARTUP_HOOK)

    installed = False
    for target in deps["targets"].values():
        frontend = next((value for key, value in target.items() if key.startswith("MFAAvalonia/")), None)
        if frontend is None:
            continue  # Some frontend packages also contain an empty portable target.
        frontend.setdefault("dependencies", {})[STARTUP_HOOK] = STARTUP_VERSION
        target[f"{STARTUP_HOOK}/{STARTUP_VERSION}"] = {
            "runtime": {f"{STARTUP_HOOK}.dll": {}}
        }
        installed = True
    if not installed:
        raise ValueError("前端依赖配置中找不到 MFAAvalonia 主程序")
    deps["libraries"][f"{STARTUP_HOOK}/{STARTUP_VERSION}"] = {
        "type": "project",
        "serviceable": False,
        "sha512": "",
    }
    deps_path.write_text(json.dumps(deps, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    config_path = runtime / "MFAAvalonia.runtimeconfig.json"
    config = json.loads(config_path.read_text(encoding="utf-8-sig"))
    props = config["runtimeOptions"].setdefault("configProperties", {})
    hooks = [item for item in props.get("STARTUP_HOOKS", "").split(";") if item]
    hooks = [hook for hook in hooks if hook not in LEGACY_HOOKS and hook != STARTUP_HOOK]
    hooks.append(STARTUP_HOOK)
    props["STARTUP_HOOKS"] = ";".join(hooks)
    config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--assembly", type=Path, required=True)
    args = parser.parse_args()
    install_startup(args.runtime, args.assembly)