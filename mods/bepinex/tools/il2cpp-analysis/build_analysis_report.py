"""Build deterministic manifests and a legacy/new completeness comparison."""

from __future__ import annotations

import argparse
import csv
import hashlib
import json
from pathlib import Path, PureWindowsPath
import platform
import re
import struct
import subprocess
import sys
import zipfile


KEY_METHODS = {
    "NightScene.UI.CookingUtility.WorkSceneCookingSelectionPannel$$OnOutputSelected": "0x5872B0",
    "NightScene.UI.CookingUtility.WorkSceneCookingSelectionPannel$$OnPanelClose": "0x5875E0",
    "NightScene.UI.CookingUtility.WorkSceneCookingSelectionPannel$$UpdateAllVisual": "0x589FB0",
    "NightScene.UI.CookingUtility.WorkSceneCookingSelectionPannel$$UpdateRecipeField": "0x58A570",
}
TOKEN_PATTERN = re.compile(r'Token = "(0x[0-9A-Fa-f]+)"')
RVA_PATTERN = re.compile(r'RVA = "(0x[0-9A-Fa-f]+)"')
# 只将两份 IDA 脚本定义的技术计数写入汇总。旧版或第三方导出可能另含安装路径及本地身份。
IDA_IMPORT_COUNTS = """
    declaration_errors address_count functions_added functions_failed script_method_count
    unique_script_method_address_count names_applied names_failed signatures_applied signatures_failed
    strings_applied metadata_applied metadata_signatures_failed metadata_methods_applied final_function_count
""".split()
IDA_EXPORT_COUNTS = """
    hexrays_available import_count export_count segment_count string_count name_count function_count
    pseudocode_ok pseudocode_failed disassembly_fallback_ok disassembly_fallback_failed
    disassembly_text_decode_fallback_count call_xref_count post_export_function_count
    post_export_added_function_count post_export_missing_function_count function_set_stable
    pseudocode_file_count pseudocode_shard_count disassembly_file_count disassembly_shard_count body_file_counts_verified
""".split()
VERSION_TEXT = re.compile(r"[0-9][A-Za-z0-9.+-]*")


def parse_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--game-root", required=True, type=Path)
    parser.add_argument("--analysis-root", required=True, type=Path)
    parser.add_argument("--legacy-root", type=Path, help="可选的历史分析导出目录")
    parser.add_argument("--toolchain-lock", required=True, type=Path)
    parser.add_argument("--steam-appmanifest", type=Path)
    return parser.parse_args()


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def count_files(path: Path, pattern: str) -> int:
    return sum(1 for item in path.rglob(pattern) if item.is_file()) if path.is_dir() else 0


def count_files_excluding(path: Path, pattern: str, excluded_part: str) -> int:
    if not path.is_dir():
        return 0
    return sum(
        1
        for item in path.rglob(pattern)
        if item.is_file() and excluded_part not in item.relative_to(path).parts
    )


def collect_declaration_values(path: Path, pattern: re.Pattern[str]) -> set[str]:
    if not path.is_dir():
        return set()
    return {
        value.upper()
        for source in path.rglob("*.cs")
        for value in pattern.findall(source.read_text(encoding="utf-8-sig"))
    }


def relative_csharp_paths(path: Path) -> set[str]:
    return {
        source.relative_to(path).as_posix()
        for source in path.rglob("*.cs")
    } if path.is_dir() else set()


def metadata_version(path: Path) -> tuple[str, int]:
    with path.open("rb") as source:
        magic, version = struct.unpack("<II", source.read(8))
    return f"0x{magic:08X}", version


def unity_version(path: Path) -> str:
    match = re.search(rb"20\d\d\.\d+\.\d+[abfp]\d+", path.read_bytes())
    if not match:
        raise RuntimeError(f"Unable to detect Unity version in {path}")
    return match.group(0).decode("ascii")


def parse_build_id(path: Path | None) -> str | None:
    if not path or not path.is_file():
        return None
    match = re.search(r'"buildid"\s+"(\d+)"', path.read_text(encoding="utf-8"))
    return match.group(1) if match else None


def parse_legacy_stats(path: Path) -> dict[str, int | bool | str]:
    result: dict[str, int | bool | str] = {}
    if not path.is_file():
        return result
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if ":" not in line:
            continue
        key, value = (part.strip() for part in line.split(":", 1))
        if value.isdigit():
            result[key] = int(value)
        elif value in {"True", "False"}:
            result[key] = value == "True"
        else:
            result[key] = value
    return result


def legacy_zip_pseudocode_paths(path: Path) -> set[str] | None:
    if not path.is_file():
        return None
    try:
        with zipfile.ZipFile(path) as archive:
            return {name for name in archive.namelist() if name.startswith("pseudocode/") and name.endswith(".c")}
    except zipfile.BadZipFile:
        # 残缺的历史附件不影响当前导出。未知与已成功读取的空 ZIP 使用不同的返回值。
        return None


def load_json(path: Path) -> dict[str, object]:
    return json.loads(path.read_text(encoding="utf-8")) if path.is_file() else {}


def ida_statistics(report: dict[str, object], counts: list[str]) -> dict[str, object]:
    """挑选已知计数、版本与映像基址；报告缺失的测量值保持缺失。"""
    result = {key: report[key] for key in counts if isinstance(report.get(key), int)}
    for key, pattern in (("image_base", re.compile(r"0[xX][0-9A-Fa-f]+")),
                         ("ida_version", VERSION_TEXT), ("hexrays_version", VERSION_TEXT)):
        value = report.get(key)
        if isinstance(value, str) and pattern.fullmatch(value):
            result[key] = value
    return result


def toolchain_summary(lock: dict[str, object]) -> dict[str, object]:
    """只摘录公共工具的版本和归档摘要；旧锁的安装位置、下载源及未知厂商字段不属于输入身份。"""
    result = {}
    for name in ("il2cppDumper", "cpp2Il", "ilspyCmd", "bepInEx", "unityBaseLibraries", "ida"):
        info = lock.get("tools", {}).get(name)
        if not isinstance(info, dict):
            continue
        selected = {}
        digest = re.compile(r"[0-9A-Fa-f]{64}")
        for key, pattern in (("version", VERSION_TEXT), ("unityVersion", VERSION_TEXT),
                             ("sha256", digest), ("nupkgSha256", digest)):
            value = info.get(key)
            if isinstance(value, str) and pattern.fullmatch(value):
                selected[key] = value
        if type(info.get("build")) is int:
            selected["build"] = info["build"]
        result[name] = selected
    return result


def decompilation_summary(report: dict[str, object]) -> dict[str, object]:
    """汇总程序集结果，保留退出码和推断标志；详细日志与工具绝对路径只留在阶段原件。"""
    fields = ("inferredFromGeneratedLayout", "assemblyCount", "projectSuccessCount", "projectFailureCount",
              "fallbackEnabled", "fallbackFailureCount")
    summary = {key: report[key] for key in fields if key in report}
    # 两类报告分别来自实际反编译和布局推断。Windows 或 Linux 生成的输入都只保留程序集名称。
    for key in ("projectFailures", "fallbackAssemblies", "fallbackFailures"):
        if key in report:
            summary[key] = [PureWindowsPath(name).name for name in report[key]]
    if "results" in report:
        summary["results"] = [
            {"assembly": PureWindowsPath(item["assembly"]).name,
             **{key: item[key] for key in ("projectReturnCode", "fallbackReturnCode") if key in item}}
            for item in report["results"]
        ]
    return summary


def command_output(command: list[str]) -> str:
    return subprocess.run(
        command,
        check=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    ).stdout.strip()


# 优先采用工具实际报告；缺少报告时仅按输出布局推断并显式标记来源。
# 目录和 IL 文件存在只能支持布局统计，不能替代原反编译进程的执行日志。
def load_or_infer_decompilation_report(
    report_path: Path,
    assembly_directory: Path,
    source_directory: Path,
    fallback_directory: Path | None = None,
) -> dict[str, object]:
    report = load_json(report_path)
    if report:
        return report

    assembly_names = sorted(path.name for path in assembly_directory.glob("*.dll"))
    partial_root = source_directory / "_partial"
    project_failures = sorted(
        name
        for name in assembly_names
        if (
            (partial_root / Path(name).stem).is_dir()
            or not (source_directory / Path(name).stem).is_dir()
        )
    )
    fallback_names = sorted(
        path.stem
        for path in fallback_directory.glob("*.il")
    ) if fallback_directory and fallback_directory.is_dir() else []
    failed_stems = {Path(name).stem for name in project_failures}
    fallback_failure_names = sorted(failed_stems - set(fallback_names))
    report = {
        "inferredFromGeneratedLayout": True,
        "assemblyDirectory": str(assembly_directory),
        "assemblyCount": len(assembly_names),
        "projectSuccessCount": len(assembly_names) - len(project_failures),
        "projectFailureCount": len(project_failures),
        "projectFailures": project_failures,
        "fallbackEnabled": fallback_directory is not None,
        "fallbackAssemblies": fallback_names,
        "fallbackFailureCount": len(fallback_failure_names),
        "fallbackFailures": fallback_failure_names,
    }
    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return report


def read_legacy_index(
    function_index: Path, pseudocode_paths: set[str] | None, stats: dict[str, int | bool | str],
) -> tuple[dict[str, str], set[str] | None]:
    """按历史 CSV 中可验证的列读取关键方法与缺失集合，缺列、坏行或缺归档时不发布虚假的零值。"""
    methods: dict[str, str] = {}
    if not function_index.is_file():
        return methods, None
    image_base = stats.get("image_base")
    if isinstance(image_base, str) and re.fullmatch(r"0[xX][0-9A-Fa-f]+", image_base):
        image_base = int(image_base, 16)
    with function_index.open("r", encoding="utf-8-sig", newline="") as source:
        reader = csv.DictReader(source)
        fields = reader.fieldnames or []
        if "address" not in fields:
            return methods, None
        failed: set[str] | None = set() if "pseudocode_file" in fields and pseudocode_paths is not None else None
        count = 0
        for row in reader:
            count += 1
            address = row.get("address") or ""
            if not re.fullmatch(r"(?:0[xX])?[0-9A-Fa-f]+", address):
                failed = None
                continue
            name = row.get("name", "")
            if name in KEY_METHODS:
                # 优先采用 CSV 明示值，也可按该历史导出的基址换算；不能借用当前游戏的基址。
                rva = row.get("rva")
                if not rva and type(image_base) is int and 0 <= image_base <= int(address, 16):
                    rva = f"0x{int(address, 16) - image_base:X}"
                methods[name] = rva or "unknown"
            if row.get("pseudocode_file") is None:
                failed = None
            elif failed is not None and row["pseudocode_file"] not in pseudocode_paths:
                failed.add(f"0X{int(address, 16):X}")
        # 只有表头也可能是中断导出的残件。独立计数与表行数矛盾时不能认定剩余地址未收录。
        expected = stats.get("function_count")
        if (type(expected) is int or count == 0) and count != expected:
            failed = None
    return methods, failed


def new_key_methods(function_index: Path) -> dict[str, dict[str, str]]:
    found: dict[str, dict[str, str]] = {}
    if not function_index.is_file():
        return found
    with function_index.open("r", encoding="utf-8", newline="") as source:
        for row in csv.DictReader(source):
            name = row.get("name", "")
            if name in KEY_METHODS:
                found[name] = row
    return found


def new_body_kinds(function_index: Path) -> dict[str, str] | None:
    kinds: dict[str, str] = {}
    if not function_index.is_file():
        return None
    with function_index.open("r", encoding="utf-8", newline="") as source:
        reader = csv.DictReader(source)
        if not {"address", "body_kind"}.issubset(reader.fieldnames or []):
            return None
        for row in reader:
            address = row.get("address") or ""
            kind = row.get("body_kind")
            if not re.fullmatch(r"(?:0[xX])?[0-9A-Fa-f]+", address) or kind not in {"pseudocode", "disassembly", "unavailable"}:
                return None
            kinds[f"0X{int(address, 16):X}"] = kind
    return kinds


def csv_addresses(path: Path, encoding: str = "utf-8") -> set[str]:
    if not path.is_file():
        return set()
    with path.open("r", encoding=encoding, newline="") as source:
        return {
            row["address"].upper()
            for row in csv.DictReader(source)
            if row.get("address")
        }


def main() -> int:
    arguments = parse_arguments()
    game_root = arguments.game_root.resolve()
    analysis_root = arguments.analysis_root.resolve()
    legacy_root = arguments.legacy_root.resolve() if arguments.legacy_root else None
    if legacy_root is not None and not legacy_root.is_dir():
        raise NotADirectoryError(legacy_root)
    toolchain_lock = arguments.toolchain_lock.resolve()

    game_assembly = game_root / "GameAssembly.dll"
    game_data = game_root / "Touhou Mystia Izakaya_Data"
    metadata = game_data / "il2cpp_data" / "Metadata" / "global-metadata.dat"
    global_game_managers = game_data / "globalgamemanagers"
    scripting_assemblies_path = game_data / "ScriptingAssemblies.json"
    for required in (game_assembly, metadata, global_game_managers, scripting_assemblies_path, toolchain_lock):
        if not required.is_file():
            raise FileNotFoundError(required)

    scripting_assemblies = json.loads(scripting_assemblies_path.read_text(encoding="utf-8"))["names"]
    dummy_directory = analysis_root / "raw-metadata" / "DummyDll"
    dummy_names = sorted(path.name for path in dummy_directory.glob("*.dll"))
    manifest_names_with_dummy = sorted(set(scripting_assemblies) & set(dummy_names))
    manifest_names_without_dummy = sorted(set(scripting_assemblies) - set(dummy_names))
    dummy_names_without_manifest = sorted(set(dummy_names) - set(scripting_assemblies))
    metadata_magic, metadata_format_version = metadata_version(metadata)
    ida_stats = ida_statistics(load_json(analysis_root / "ida" / "export" / "export_stats.json"), IDA_EXPORT_COUNTS)
    ida_import_stats = ida_statistics(load_json(analysis_root / "ida" / "import_stats.json"), IDA_IMPORT_COUNTS)
    metadata_report = load_or_infer_decompilation_report(
        analysis_root / "reports" / "metadata-decompilation.json",
        dummy_directory,
        analysis_root / "managed-source" / "metadata",
    )
    interop_report = load_or_infer_decompilation_report(
        analysis_root / "reports" / "interop-decompilation.json",
        analysis_root / "interop-783" / "assemblies",
        analysis_root / "managed-source" / "interop-783",
        analysis_root / "managed-source" / "interop-783-il",
    )

    new_key_rows = new_key_methods(analysis_root / "ida" / "export" / "functions.csv")
    new_bodies = new_body_kinds(analysis_root / "ida" / "export" / "functions.csv")
    expected_functions = ida_stats.get("function_count")
    if new_bodies is not None and (type(expected_functions) is int or not new_bodies) and len(new_bodies) != expected_functions:
        new_bodies = None
    mapped_method_addresses = csv_addresses(analysis_root / "ida" / "method_map.csv")
    indexed_function_addresses = set(new_bodies or {})
    mapped_method_function_starts = mapped_method_addresses & indexed_function_addresses
    input_files = {
        "gameAssembly": {
            "path": game_assembly.relative_to(game_root).as_posix(),
            "size": game_assembly.stat().st_size,
            "sha256": sha256(game_assembly),
        },
        "globalMetadata": {
            "path": metadata.relative_to(game_root).as_posix(),
            "size": metadata.stat().st_size,
            "sha256": sha256(metadata),
            "magic": metadata_magic,
            "version": metadata_format_version,
        },
        "globalGameManagers": {
            "path": global_game_managers.relative_to(game_root).as_posix(),
            "size": global_game_managers.stat().st_size,
            "sha256": sha256(global_game_managers),
        },
        "scriptingAssemblies": {
            "path": scripting_assemblies_path.relative_to(game_root).as_posix(),
            "size": scripting_assemblies_path.stat().st_size,
            "sha256": sha256(scripting_assemblies_path),
        },
    }
    if arguments.steam_appmanifest and arguments.steam_appmanifest.is_file():
        input_files["steamAppManifest"] = {
            "path": arguments.steam_appmanifest.name,
            "size": arguments.steam_appmanifest.stat().st_size,
            "sha256": sha256(arguments.steam_appmanifest),
        }
    toolchain = load_json(toolchain_lock)
    manifest = {
        "schemaVersion": 1,
        "steamAppId": "1584090",
        "steamBuildId": parse_build_id(arguments.steam_appmanifest),
        "unityVersion": unity_version(global_game_managers),
        "hostEnvironment": {
            "dotnetSdk": command_output(["dotnet", "--version"]),
            "python": platform.python_version(),
            "pythonExecutable": Path(sys.executable).name,
        },
        "inputs": input_files,
        "toolchain": toolchain_summary(toolchain),
        "assemblies": {
            "scriptingManifestCount": len(scripting_assemblies),
            "nonEmptyDummyCount": len(dummy_names),
            "scriptingManifestWithDummyCount": len(manifest_names_with_dummy),
            "dummyAssembliesOutsideScriptingManifest": dummy_names_without_manifest,
            "cpp2IlBepInExDummyCount": count_files(
                analysis_root / "cpp2il" / "bepinex-783-dummy",
                "*.dll",
            ),
            "manifestEntriesWithoutDummy": manifest_names_without_dummy,
            "interopAssemblyCount": count_files(analysis_root / "interop-783" / "assemblies", "*.dll"),
        },
        "searchableSources": {
            "metadataCSharpFileCount": count_files(analysis_root / "managed-source" / "metadata", "*.cs"),
            "interopCSharpFileCount": count_files_excluding(
                analysis_root / "managed-source" / "interop-783",
                "*.cs",
                "_partial",
            ),
            "interopIlFallbackFileCount": count_files(analysis_root / "managed-source" / "interop-783-il", "*.il"),
        },
        "idaImport": ida_import_stats,
        "idaExport": ida_stats,
        "idaMethodMapCoverage": {
            "uniqueMappedMethodAddressCount": len(mapped_method_addresses),
            "mappedAddressesAtFunctionStartCount": len(mapped_method_function_starts) if new_bodies is not None else None,
            "mappedAddressesMissingFromFunctionIndexCount": len(
                mapped_method_addresses - indexed_function_addresses
            ) if new_bodies is not None else None,
        },
        "metadataDecompilation": decompilation_summary(metadata_report),
        "interopDecompilation": decompilation_summary(interop_report),
        "legacyComparison": None,
    }

    # 当次统计可独立生成。旧导出仅用于显式对照，避免将缺少输入误报为零或宣称已恢复函数体。
    report = f"""# IL2CPP 分析报告

## 输入与工具

- Steam App / Build：`1584090` / `{manifest['steamBuildId'] or 'unknown'}`
- Unity：`{manifest['unityVersion']}`；metadata：`{metadata_magic}` / v{metadata_format_version}
- .NET SDK：`{manifest['hostEnvironment']['dotnetSdk']}`；Python：`{manifest['hostEnvironment']['python']}`
- `GameAssembly.dll` SHA-256：`{input_files['gameAssembly']['sha256']}`
- `global-metadata.dat` SHA-256：`{input_files['globalMetadata']['sha256']}`

## 当前导出

| 项目 | 结果 |
| --- | ---: |
| 游戏清单内有 DummyDll 的程序集 | {len(manifest_names_with_dummy)} / {len(scripting_assemblies)} |
| DummyDll 总数（含框架） | {len(dummy_names)} |
| Cpp2IL 输入 / interop 输出程序集 | {manifest['assemblies']['cpp2IlBepInExDummyCount']} / {manifest['assemblies']['interopAssemblyCount']} |
| metadata / interop 成功反编译项目 | {metadata_report.get('projectSuccessCount', 'unknown')} / {interop_report.get('projectSuccessCount', 'unknown')} |
| metadata / interop C# 文件 | {manifest['searchableSources']['metadataCSharpFileCount']} / {manifest['searchableSources']['interopCSharpFileCount']} |
| interop CIL 后备文件 | {manifest['searchableSources']['interopIlFallbackFileCount']} |
| 落在函数起点的托管方法地址 | {len(mapped_method_function_starts) if new_bodies is not None else 'unknown'} / {len(mapped_method_addresses)} |
| IDA 函数 / Hex-Rays 伪代码 | {ida_stats.get('function_count', 'pending')} / {ida_stats.get('pseudocode_ok', 'pending')} |
| 反汇编后备 / 仍无函数体 | {ida_stats.get('disassembly_fallback_ok', 'pending')} / {ida_stats.get('disassembly_fallback_failed', 'pending')} |

## 关键方法

| 方法 | 参考 RVA | 当前 RVA | 当前函数体 |
| --- | --- | --- | --- |
"""
    for method, expected_rva in KEY_METHODS.items():
        current = new_key_rows.get(method, {})
        report += f"| `{method}` | {expected_rva} | {current.get('rva', 'unknown')} | {current.get('body_kind', 'unknown')} |\n"

    if legacy_root is not None:
        # 对照沿用旧版 CSV 与伪代码 ZIP 的布局；资料不全时保留各表的缺失状态。
        old_csv = legacy_root / "01_functions_index.csv"
        old_zip = legacy_root / "ida_ai.zip"
        old_archive = legacy_zip_pseudocode_paths(old_zip)
        old_stats = parse_legacy_stats(legacy_root / "08_export_stats.txt")
        old_methods, old_failed = read_legacy_index(old_csv, old_archive, old_stats)
        report += "\n## 历史导出对照\n\n"
        old_count = old_stats.get("function_count")
        report += f"- 历史 IDA 函数：{old_count if type(old_count) is int else 'unknown'}\n"
        if old_archive is not None:
            report += f"- 归档伪代码：{len(old_archive)} 个文件\n"
        if old_failed is not None and new_bodies is not None:
            comparison = {
                "oldFailedFunctionCount": len(old_failed),
                "oldFailuresNowPseudocode": sum(new_bodies.get(a) == "pseudocode" for a in old_failed),
                "oldFailuresNowDisassembly": sum(new_bodies.get(a) == "disassembly" for a in old_failed),
                "oldFailuresNowUnavailable": sum(new_bodies.get(a) == "unavailable" for a in old_failed),
                "oldFailuresMissingFromNewIndex": sum(a not in new_bodies for a in old_failed),
            }
            manifest["legacyComparison"] = comparison
            report += (f"- 旧索引缺少伪代码的 {len(old_failed)} 个地址在当前导出中对应 "
                       f"{comparison['oldFailuresNowPseudocode']} 个伪代码、"
                       f"{comparison['oldFailuresNowDisassembly']} 个反汇编、"
                       f"{comparison['oldFailuresNowUnavailable']} 个无函数体；"
                       f"{comparison['oldFailuresMissingFromNewIndex']} 个未收录。\n")
        else:
            report += "- 索引或历史伪代码归档不完整，无法统计函数体差异。\n"
        if old_methods:
            report += "\n| 方法 | 历史 RVA | 当前 RVA |\n| --- | --- | --- |\n"
            for method, old_rva in old_methods.items():
                report += f"| `{method}` | {old_rva} | {new_key_rows.get(method, {}).get('rva', 'unknown')} |\n"
        old_source = legacy_root / "Assembly-CSharp"
        new_source = analysis_root / "managed-source" / "metadata" / "Assembly-CSharp"
        if old_source.is_dir() and new_source.is_dir():
            old_paths, new_paths = relative_csharp_paths(old_source), relative_csharp_paths(new_source)
            report += f"\nAssembly-CSharp 文件数为 {len(old_paths)} / {len(new_paths)}，两侧共有 {len(old_paths & new_paths)} 个相对路径。\n"
            for label, pattern in [("metadata token", TOKEN_PATTERN), ("Native RVA", RVA_PATTERN)]:
                old_values = collect_declaration_values(old_source, pattern)
                new_values = collect_declaration_values(new_source, pattern)
                report += f"- {label}：旧 {len(old_values)}，新 {len(new_values)}，交集 {len(old_values & new_values)}。\n"
        report += "\n比较运行逻辑前，先核对两次输入的二进制摘要和游戏版本。\n"

    manifest_path = analysis_root / "analysis-manifest.json"
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    (analysis_root / "comparison-report.md").write_text(report, encoding="utf-8")
    print(manifest_path)
    print(analysis_root / "comparison-report.md")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
