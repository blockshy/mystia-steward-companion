# IL2CPP 源码与 IDA 分析工作流

分析目标是将游戏的类型声明、BepInEx 能读取的包装类型和原生执行行为对应起来。使用合法取得的游戏副本，在独立目录生成只读分析资料。源码仓仅保存[生成脚本和分析工具锁](../mods/bepinex/tools/il2cpp-analysis)，游戏二进制、反编译输出和 IDA 数据库由执行者自行保管。

## 输入和生成

准备 Linux Bash 环境、根锁要求的 .NET SDK、Python 3.10 或更新版本，以及 `curl`、`file`、`sha256sum`、`strings`、`unzip`。按分析工具锁准备有许可证的 Linux IDA 与 Hex-Rays。输入使用同一份 Windows x64 游戏的 `GameAssembly.dll`、数据目录里的 `il2cpp_data/Metadata/global-metadata.dat`、`globalgamemanagers` 和 `ScriptingAssemblies.json`。生成器检查文件和架构，按锁恢复开源工具和 Unity 基础库。

从仓库根运行。将 `MYSTIA_GAME_ROOT` 指向游戏副本，`MYSTIA_IDA_ROOT` 指向包含 `idat` 的安装目录，`MYSTIA_ANALYSIS_OUTPUT` 指向独占的新目录或空目录。三个路径均按执行 Bash 的系统填写。省略第三个参数时，生成入口也可从 `IDA_HOME` 或 `PATH` 上的 `idat` 定位 IDA。

```bash
bash mods/bepinex/tools/il2cpp-analysis/generate-analysis.sh \
  "${MYSTIA_GAME_ROOT:?set game root}" \
  "${MYSTIA_ANALYSIS_OUTPUT:?set analysis output}" \
  "${MYSTIA_IDA_ROOT:?set IDA installation directory}"
python3 -m json.tool "$MYSTIA_ANALYSIS_OUTPUT/analysis-manifest.json"
```

检查进程退出码、`analysis-manifest.json`、`comparison-report.md` 和阶段日志。清单列出输入文件标识、程序集覆盖和导出统计。默认报告只描述本次导出。需要比较旧版时，设置 `MYSTIA_LEGACY_ANALYSIS_ROOT`，或在直接运行 `build_analysis_report.py` 时传入 `--legacy-root`。比较前先核对 Steam Build、Unity 版本和输入文件 SHA-256。

分享结果时优先摘录汇总数据。原始工具输出和阶段日志可能包含安装路径、数据库位置或许可证信息，请保存在本地。

## 从声明定位到原生行为

| 资料（相对输出目录） | 可回答的问题 |
| --- | --- |
| `raw-metadata/`、`managed-source/metadata/` | 类型、字段、属性、方法签名、token、RVA。DummyDll 的方法体是占位内容。 |
| `interop-783/assemblies/`、`managed-source/interop-783/` | BepInEx #783 中实际可反射的包装类型、泛型参数、成员可见性与静态性。ILSpy 无法生成完整 C# 时，查 `reports/interop-decompilation.json` 和 `managed-source/interop-783-il/` 的精确 CIL。 |
| `ida/method_map.csv`、`ida/export/functions.csv` | 用声明的 RVA 定位 Native 函数，按索引的 `body_path` 查看伪代码或反汇编。检查调用顺序、条件分支、异常、副作用及调用者。 |
| `ida/export/export_stats.json`、`logs/` | 核对反编译失败、反汇编回退、导出范围和完整性。索引中的 `chunk_count` 包含非连续 tail chunks。 |

例如验证订单或厨具操作时，先确认静态属性或字段的声明及其包装类型，再从原生函数核对扣料、计次或回调的时点，最后用相同 Build 的隔离测试和真实游戏日志分别验证输入、输出与现场时序。Cpp2IL 的 `dll_il_recovery` 占位 IL、局部反编译文件、伪代码局部变量名均不足以独立证明副作用。实机证据应记录构建身份、触发条件和实际结果，隐去用户配置及存档。
