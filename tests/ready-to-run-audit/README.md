# ReadyToRun离线语义审计

`mods/bepinex/tools/ready-to-run/ReadyToRunAudit.csproj`提供`verify <原IL.dll> <R2R.dll>`，成功输出JSON并退出0；可用`--report <新路径>`保存逐方法证据。只读PE字节，不通过反射加载目标程序集。

门禁核对程序集身份、MVID、全部元数据表/堆（仅MethodDef/FieldRVA中的RVA列允许重定位）、全部方法签名/IL/局部变量/EH/MaxStack/InitLocals及静态初始化数据。候选必须为AMD64、ReadyToRun 5.4，原输入必须未含R2R。它证明IL保留，不证明预编译机器码或真实Unity行为；发布仍需锁定编译器、准确运行时探针及用户游戏测试。

在满足[工具链要求](../../docs/local-development.md)的仓库根执行。将 `MYSTIA_ORIGINAL_IL` 和 `MYSTIA_R2R_ASSEMBLY` 指向同一构建的原 IL 和 ReadyToRun DLL，`MYSTIA_R2R_TEST_OUTPUT` 指向新的输出目录。

```powershell
dotnet build tests/ready-to-run-audit/ReadyToRunAuditSmoke.csproj -c Release
dotnet tests/ready-to-run-audit/bin/Release/net6.0/ReadyToRunAuditSmoke.dll "$env:MYSTIA_ORIGINAL_IL" "$env:MYSTIA_R2R_ASSEMBLY" "$env:MYSTIA_R2R_TEST_OUTPUT"
```

专项对IL、方法签名、局部变量、异常区域、栈深、初始化标志、MVID、静态初值、R2R标记/版本/架构分别构造字节负例，要求全部拒绝；不执行负例。目录必须不存在，全部副本/结果保留供审查，不清理或覆盖输入。纯业务CI不需要生成R2R；正式Windows发布链在离线编译后执行本专项。
