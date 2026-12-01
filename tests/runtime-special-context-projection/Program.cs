using System.Text.Json;
using MystiaStewardCompanion.Save;

var checks=0;var comparisons=0;
void Check(bool value,string reason){checks++;if(!value)throw new InvalidOperationException(reason);}
void Set(string field,object? value){ProjectionProbe.Set(field,value);ReferenceProjection.Set(field,value);}
const string koishi=SpecialBusinessChallengeTypes.WackyCookingCompetition;
Set("_targetRawChallengeType",koishi);Set("_targetKind","koishi");Set("_targetBusinessGeneration",1L);
Set("_foodTargetTags",new[]{"辣","菌类","辣"});Set("_phase","Phase2");Set("_changeVersion",1L);
Set("_lastTargetUpdatedUtc",new DateTime(2026,11,10,0,0,0,DateTimeKind.Utc));
void Compare(string raw,string effective,string difficulty="None",bool available=true,bool cache=true){
 var candidate=ProjectionProbe.Read(raw,effective,difficulty,available,cache);
 var baseline=ReferenceProjection.Read(raw,effective,difficulty,available,cache);
 if(baseline.HasValue){Check(JsonSerializer.Serialize(candidate.Target)==JsonSerializer.Serialize(baseline.Value.Target)&&candidate.Source==baseline.Value.Source,"旧/新完整目标与诊断字段必须一致");comparisons++;}
}
var first=ProjectionProbe.Read(koishi,koishi);var repeated=ProjectionProbe.Read(koishi,koishi);
Check(ReferenceEquals(first.Target,repeated.Target)&&ReferenceEquals(first.Source,repeated.Source),"相同完整键复用私有纯投影及诊断字符串");
Check(JsonSerializer.Serialize(first.Target).Contains("\\u83CC\\u7C7B"),"目标保留原归一化标签");
for(var version=2;version<32;version++){
 Set("_changeVersion",(long)version);Set("_targetTimeProgress",version/40d);Set("_targetTagTimeProgress",version/35d);
 Set("_currentValue",version);Set("_targetValue",version+3);Set("_phase",version%3==0?"Phase1":version%3==1?"Phase2":"Phase3");
 Set("_koishiShieldBroken",version%2==0);Set("_lastAction","event "+version);
 ProjectionProbe.Rules(version);ReferenceProjection.Rules(version);
 Compare(koishi,koishi);Compare(koishi,koishi);Compare(koishi,koishi,"Hard");Compare(koishi,koishi,cache:false);
}
var beforeRule=ProjectionProbe.Read(koishi,koishi);ProjectionProbe.Rules(999);ReferenceProjection.Rules(999);
var afterRule=ProjectionProbe.Read(koishi,koishi);
// 旧诊断字符串未输出等级伤害映射，因此内容可以相同；规则修订仍必须使私有投影重新生成。
Check(!ReferenceEquals(beforeRule.Target,afterRule.Target)&&!ReferenceEquals(afterRule.Source,beforeRule.Source),"独立Koishi规则修订使目标和Source缓存失效");Compare(koishi,koishi);
var uncached=ProjectionProbe.Read(koishi,koishi,cache:false);
Check(!ReferenceEquals(uncached.Target,ProjectionProbe.Read(koishi,koishi,cache:false).Target),"读取失败或未知入口不得复用缓存");
var beforeStatus=ProjectionProbe.Read(koishi,koishi);Set("_status","hooks recovered");
Check(beforeStatus.Source!=ProjectionProbe.Read(koishi,koishi).Source,"Hook状态变化即使无目标版本也更新诊断");Compare(koishi,koishi);
RuntimeNightBusinessLifecycle.Generation=2;
Check(JsonSerializer.Serialize(ProjectionProbe.Read(koishi,koishi).Target).Contains("\"Source\":\"\""),"换代但没有本代目标时不得继承旧标签");Compare(koishi,koishi);
Set("_targetBusinessGeneration",2L);Compare(koishi,koishi);
Set("_targetRawChallengeType",SpecialBusinessChallengeTypes.StoryYuyuko);Set("_targetKind","yuyuko");
Compare(SpecialBusinessChallengeTypes.StoryYuyuko,SpecialBusinessChallengeTypes.StoryYuyuko);
Compare(SpecialBusinessChallengeTypes.StoryYuyuko,SpecialBusinessChallengeTypes.RetakeYuyuko);
Compare("unknown","unknown");Compare("NotChallenge","NotChallenge",available:false,cache:false);
// DTO仍由Snapshot复制各List/Dictionary，本测试只对服务私有目标和字符串进行同引用复用检查。
var warm=ProjectionProbe.Read(SpecialBusinessChallengeTypes.StoryYuyuko,SpecialBusinessChallengeTypes.RetakeYuyuko);
for(var index=0;index<100;index++)ProjectionProbe.Read(SpecialBusinessChallengeTypes.StoryYuyuko,SpecialBusinessChallengeTypes.RetakeYuyuko);
var allocated=GC.GetAllocatedBytesForCurrentThread();
for(var index=0;index<10000;index++)ProjectionProbe.Read(SpecialBusinessChallengeTypes.StoryYuyuko,SpecialBusinessChallengeTypes.RetakeYuyuko);
Check(GC.GetAllocatedBytesForCurrentThread()==allocated,"私有纯投影稳定10000次零托管分配；非完整Snapshot/FPS指标");
Console.WriteLine($"Special context projection: PASS ({checks} assertions; baselineComparisons={comparisons}; stable10000AllocatedBytes=0; no native execution)");

namespace MystiaStewardCompanion.Save { internal static class RuntimeNightBusinessLifecycle { internal static long Generation=1; } }
