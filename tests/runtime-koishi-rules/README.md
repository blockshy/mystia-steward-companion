# 恋恋等级表读取验证

从分支根使用锁定开发环境运行：

```powershell
dotnet run --project tests/runtime-koishi-rules/RuntimeKoishiRulesSmoke.csproj -c Release
```

工程以 .NET 6 / C# 10 直接链接生产 `RuntimeKoishiRuleReader` 与 `RuntimeConcreteCollectionReader`，使用具有 #783 具体字典、Enumerator 和 KeyValuePair 形状的受控集合。54 项断言覆盖完整复制、不可变且脱离原输入、稀疏等级、64 项边界、精确 Int32 类型、非法数值、重复键、Count 漂移及枚举/释放故障；失败必须返回空映射，不能继续使用旧结果。

该测试不会加载 Unity、安装 Harmony、读取真实存档或执行游戏回调。主线程闭包身份及实际 IL2CPP 读取仍需游戏内验收。规则发布、修订和清理的纯托管状态另由 `tests/native-evaluation` 验证，协议来源失效由 `tests/flutter-contracts` 验证。
