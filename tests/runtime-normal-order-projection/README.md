# 普客非空投影回归

`dotnet run --project tests/runtime-normal-order-projection/RuntimeNormalOrderProjectionSmoke.csproj -c Release` 执行纯托管生产投影，与随测试保留的 [LINQ 基线](LegacyNormalOrderProjection.cs)逐字段比较。固定种子6000组覆盖已知/未知值、生命周期/图片/耐心冲突、角色优先级、稳定标签/来源顺序、输入及输出所有权；另验证经营换代、空场、离场重现和实例隔离。默认业务审计已纳入此入口。

`--measure-old` 与 `--measure-new` 各在独立进程中测一次首次非空归并，预热后再测10000次相同8来源输入。正式比较需交替旧新、至少三轮、与构建及其他性能测试串行。计时不含输入构造和JSON输出；这是托管归并墙钟及该线程累计分配，不是原生订单采集耗时、存活堆、游戏帧率或Unity实测。测试不会创建游戏对象或写入生产首次观察表。
