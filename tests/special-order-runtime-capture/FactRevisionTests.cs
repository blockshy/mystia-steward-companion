using System.Reflection;
using MystiaStewardCompanion.Save;

/// <summary>
/// 直接调用生产捕获归并方法，验证每订单修订来自真实变更入口。这里不模拟Harmony安装
/// 或原生执行，只确认连续事件归并、无关订单稳定、状态观察及失败撤销不会漏掉版本。
/// </summary>
internal static class FactRevisionTests
{
    internal static void Run()
    {
        var active=RuntimeNightBusinessLifecycle.IsActive;RuntimeNightBusinessLifecycle.IsActive=true;
        var now=DateTime.UtcNow;
        NormalOrderRuntimeCapture.ClearOrders("facts-test");SpecialOrderRuntimeCapture.ClearOrders("facts-test");
        foreach(var type in new[]{typeof(NormalOrderRuntimeCapture),typeof(SpecialOrderRuntimeCapture)})
            type.GetField("_lastAttachAttemptUtc",BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,now);
        var normal=new CapturedRuntimeNormalOrder("ptr:fa1",1,"普客",10,20,now,now,"fixture")
            {OrderObject=new object(),ControllerObject=new object(),OrderLifecycleSequence=9101};
        var rare=new CapturedRuntimeSpecialOrder(1,2000,"稀客",30,40,false,false,now,now,"ptr:fa2","fixture")
            {OrderObject=new object(),ControllerObject=new object(),OrderLifecycleSequence=9201};
        try
        {
            Invoke(typeof(NormalOrderRuntimeCapture),"AddOrder",normal);
            Invoke(typeof(SpecialOrderRuntimeCapture),"AddOrder",rare);
            var n1=Normal(9101).FactRevision;var r1=Rare(9201).FactRevision;
            Check(n1>0&&r1>0,"初次捕获未分配修订");
            Invoke(typeof(NormalOrderRuntimeCapture),"AddOrder",normal with{RuntimeKey="ptr:fb1",OrderLifecycleSequence=9102});
            Invoke(typeof(SpecialOrderRuntimeCapture),"AddOrder",rare with{RuntimeKey="ptr:fb2",OrderLifecycleSequence=9202});
            var n2=Normal(9102).FactRevision;var r2=Rare(9202).FactRevision;
            for(var i=0;i<3;i++)
            {
                Invoke(typeof(NormalOrderRuntimeCapture),"AddOrder",normal);
                Invoke(typeof(SpecialOrderRuntimeCapture),"UpdateExistingOrder",rare);
            }
            Check(Normal(9101).FactRevision>n1&&Rare(9201).FactRevision>r1,"同帧连续事件未更新最终修订");
            Check(Normal(9102).FactRevision==n2&&Rare(9202).FactRevision==r2,"单项事件改写了其它订单修订");
            Check(NormalOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(1)).Count==2&&SpecialOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(1)).Count==2,"同帧归并产生重复订单");
            var ne=NormalOrderRuntimeCapture.FactEpoch;var re=SpecialOrderRuntimeCapture.FactEpoch;
            var nv=NormalOrderRuntimeCapture.ChangeVersion;var rv=SpecialOrderRuntimeCapture.ChangeVersion;
            Invoke(typeof(NormalOrderRuntimeCapture),"NoteParseFailure","fixture","expected");
            Invoke(typeof(SpecialOrderRuntimeCapture),"NoteParseFailure","fixture","expected",null);
            Check(NormalOrderRuntimeCapture.FactEpoch>ne&&SpecialOrderRuntimeCapture.FactEpoch>re,"失败未撤销镜像epoch");
            Check(NormalOrderRuntimeCapture.ChangeVersion>nv&&SpecialOrderRuntimeCapture.ChangeVersion>rv,"失败未通知事件刷新");
            ne=NormalOrderRuntimeCapture.FactEpoch;re=SpecialOrderRuntimeCapture.FactEpoch;
            NormalOrderRuntimeCapture.ClearOrders("facts-end");SpecialOrderRuntimeCapture.ClearOrders("facts-end");
            Check(NormalOrderRuntimeCapture.FactEpoch>ne&&SpecialOrderRuntimeCapture.FactEpoch>re,"清空未撤销镜像epoch");
            Console.WriteLine("PASS: per-order fact revisions coalesce events, isolate identities and notify failure/clear invalidation.");
        }
        finally
        {
            NormalOrderRuntimeCapture.ClearOrders("facts-finally");SpecialOrderRuntimeCapture.ClearOrders("facts-finally");
            RuntimeNightBusinessLifecycle.IsActive=active;
        }
    }
    private static CapturedRuntimeNormalOrder Normal(long life)=>NormalOrderRuntimeCapture.SnapshotForLifecycle(life,TimeSpan.FromHours(1)).Single();
    private static CapturedRuntimeSpecialOrder Rare(long life)=>SpecialOrderRuntimeCapture.SnapshotForLifecycle(life,TimeSpan.FromHours(1)).Single();
    private static void Invoke(Type type,string method,params object?[] args)=>type.GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,args);
    private static void Check(bool value,string message){if(!value)throw new InvalidOperationException(message);}
}
