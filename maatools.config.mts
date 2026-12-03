import { readFileSync } from "node:fs";
import type { FullConfig } from "@nekosu/maa-tools";

const requirements = readFileSync(new URL("./tools/requirements.txt", import.meta.url), "utf8");
const pins = [...requirements.matchAll(/^maafw==([0-9]+\.[0-9]+\.[0-9]+)$/gm)];
if (pins.length !== 1) {
    throw new Error("tools/requirements.txt must contain exactly one maafw==X.Y.Z pin");
}

const config: FullConfig = {
    cwd: import.meta.dirname,
    maaVersion: pins[0][1],
    // MaaFramework recursively prunes old PNG, JPG and log files under its log directory.
    maaLogDir: "debug/maa-tools",
    interfacePath: "assets/interface.json",
    check: {},
};

export default config;
