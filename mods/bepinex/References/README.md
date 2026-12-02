# Mod 构建引用

[references.lock.json](references.lock.json) 绑定 BepInEx #783、游戏 Build、原始文件身份、构建引用归档和各 DLL 的大小、SHA-256。Mod 仅引用锁中的 BepInEx、Harmony、Interop 和 Unity 基础库，运行时反射游戏类型。受限 DLL 单独分发。

## 恢复与校验

需要能读取锁定私有构建资产的 GitHub 凭据和 GitHub CLI。在仓库根运行。使用已有授权归档时，可将 `$archive` 设为该 ZIP 的绝对路径，从恢复步骤开始。

```powershell
$bundle = (Get-Content mods/bepinex/References/references.lock.json -Raw | ConvertFrom-Json).bundle
$download = (New-Item -ItemType Directory -Force -Path temp/build-references).FullName
$archive = Join-Path $download $bundle.asset
gh release download $bundle.tag --repo $bundle.repository --pattern $bundle.asset --dir $download
node scripts/restore-build-references.mjs --archive "$archive" --output mods/bepinex/References
corepack pnpm references:verify
```

恢复器先核验归档的大小和摘要，再检查全部七个 DLL 的平面路径、类型、大小和摘要。当前端与纯业务工作不需要私有资产时，可使用[公开验证子集](../../../docs/validation-guide.md)。需单独指定外部引用目录时，将 `MYSTIA_REFERENCE_DIR` 设为该目录并运行：

```powershell
node scripts/restore-build-references.mjs --archive "$archive" --output "$env:MYSTIA_REFERENCE_DIR"
node scripts/restore-build-references.mjs --verify --output "$env:MYSTIA_REFERENCE_DIR"
pwsh -File mods/bepinex/tools/build-release.ps1 -ReferenceDir "$env:MYSTIA_REFERENCE_DIR" -FlutterSdkRoot "$env:MYSTIA_FLUTTER_SDK_ROOT"
```

## 测试专用引用

- 真实 HTTP 宿主和配置迁移测试使用 BepInEx #783 原始分发包的 `BepInEx/core/SemanticVersioning.dll`。完整 Windows 构建自动恢复它。单独运行对应测试前执行 `pwsh -File scripts/restore-bepinex-test-runtime.ps1`，离线来源和目录覆盖见[协议测试说明](../../../tests/flutter-contracts/README.md#执行)。
- `tests/ui-pinning-runtime` 的 Harmony wrapper 测试另外需要同一分发包 `BepInEx/core/` 中的 `MonoMod.RuntimeDetour.dll` 和 `MonoMod.Utils.dll`。准备好后运行 `dotnet run --project tests/ui-pinning-runtime/UiPinningRuntimeSmoke.csproj -c Release`。测试专用运行库不进入正式 Mod 编译引用或发布载荷。

工具链与构建见[本地开发](../../../docs/local-development.md)，各测试的依赖范围见[验证指南](../../../docs/validation-guide.md)。
