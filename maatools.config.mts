import type {FullConfig} from "@nekosu/maa-tools";

const config: FullConfig = {
    cwd: import.meta.dirname,
    maaVersion: "5.14.3",
    // MaaFramework recursively prunes old PNG, JPG and log files under its log directory.
    maaLogDir: "debug/maa-tools",
    interfacePath: "assets/interface.json",
    check: {
        override: {
            // 忽略 mpe-config 带来的报错
            // ignore warning caused by mpe-config
            // 'mpe-config': 'ignore'
        },
    },
};

export default config;
