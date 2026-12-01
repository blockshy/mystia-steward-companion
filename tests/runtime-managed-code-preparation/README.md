# 有限托管方法准备专项

本专项直接链接生产 `RuntimeManagedCodePreparation` 两个 partial，不引用游戏、Unity 或 IL2CPP。
生产只准备普客订单纯归并的四个方法，IL/签名闭包严格限定为该归并类型、
`NormalBusinessOrder` 数据类型与 CLR 框架；动作/厨具/原生包装入口不在准备名单。
从分支根加载锁定开发入口后构建两个宿主：

```powershell
dotnet build tests/runtime-managed-code-preparation/RuntimeManagedCodePreparationSmoke.csproj -c Release
dotnet tests/runtime-managed-code-preparation/bin/Release/net6.0/RuntimeManagedCodePreparationSmoke.dll
dotnet build tests/runtime-managed-code-preparation/blocked/RuntimeManagedCodePreparationBlockedSmoke.csproj -c Release
dotnet tests/runtime-managed-code-preparation/blocked/bin/Release/net6.0/RuntimeManagedCodePreparationBlockedSmoke.dll missing
dotnet tests/runtime-managed-code-preparation/blocked/bin/Release/net6.0/RuntimeManagedCodePreparationBlockedSmoke.dll initializer
dotnet tests/runtime-managed-code-preparation/blocked/bin/Release/net6.0/RuntimeManagedCodePreparationBlockedSmoke.dll ambiguous
dotnet tests/runtime-managed-code-preparation/blocked/bin/Release/net6.0/RuntimeManagedCodePreparationBlockedSmoke.dll foreign-context
```

第一宿主覆盖未许可与跨线程不推进、每 Tick 最多一个元数据单元或方法、跨阶段暂停恢复、
完成幂等、构造/方法体零执行、泛型/抽象/原生/外模块/重复/缺失方法拒绝、目录所有权、
TPA 未知拒绝与精确框架路径正例、名称/版本/公钥标记匹配、审核文件防替换、
准备器自身自定义ALC拒绝，以及方法调用/签名/字段/泛型实参/catch类型/原生调用的纯域越界。

第二宿主四个参数必须各起新进程，分别验证缺失外部依赖、已经加载但带模块初始化器的依赖、
不同加载上下文中的重复同身份依赖，以及仅另一上下文存在唯一同身份依赖。
四者都要求零 prepared 且初始化器哨兵文件不出现。收窄实现会在非框架依赖被发现时
更早拒绝，不需要先触达其模块初始化器或解析实际绑定。
`fixture` 是负例库，不作为单独可执行测试；其模块初始化器仅用于证明门禁生效。

生产不调用 `Assembly.Load`、`Invoke`、`RunClassConstructor` 或目标实例构造。
负例宿主使用 `Assembly.LoadFrom` 仅构造“已加载但未激活”的外部模块情形；这段代码不进入 Mod。
TPA 文件指纹只固定本次审核输入，不代表发行商签名验证。PrepareMethod 仍可能分配、触发 GC，
一次 JIT 不可中断；只能在菜单许可时执行，不能把本专项当作真实游戏帧率改善证据。

游戏当前使用 CoreCLR 6.0.7。发布前还需用该准确运行时在独立控制台执行这些宿主，并核对实际
Mod 的 prepared/skipped/failed/auditedModules。四方法准备不涵盖其他冷入口，也不能被表述成
已提前编译所有订单/厨具逻辑；实际游戏首帧仍由实机JIT与Native计时判定。
