import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'../..');
const source=fs.readFileSync(path.join(root,'mods/bepinex/src/Save/RuntimeSpecialBusinessContextService.cs'),'utf8');
// 当前声明中的插值及注释花括号成对；找不到完整正式方法时构建立即失败，不能退回测试副本。
function body(text,start){const at=text.indexOf(start);assert(at>=0,start);let end=text.indexOf('{',at)+1,depth=1;for(;depth&&end<text.length;end++){if(text[end]==='{')depth++;if(text[end]==='}')depth--;}assert.equal(depth,0);return text.slice(at,end);}
function statement(text,start){const at=text.indexOf(start);assert(at>=0,start);return text.slice(at,text.indexOf(';',at)+1);}
const fields=['_status','_lastAction','_targetKind','_foodTargetTags','_targetFund','_targetLabel','_phase','_currentValue','_maxValue','_targetValue','_currentAnger','_maxAnger','_targetAnger','_targetTimeProgress','_targetTagTimeProgress','_koishiShieldBroken','KoishiRules','_koishiFoodPreferenceTags','_koishiFoodHateTags','_koishiBeveragePreferenceTags','_koishiLevelToDamage','_koishiRulesAvailable','_koishiRuleRevision','_koishiRulesError','_currentSpellCount','_targetSpellCount','_lastTargetUpdatedUtc','_targetRawChallengeType','_targetBusinessGeneration','_yuumaFoodTargetRevision','_yuyukoRetakeEvidenceSource','_changeVersion'];
function wrap(name,text,baseline){
  const selected=fields.map(field=>{const line=text.split(/\r?\n/).find(line=>line.includes('private static ')&&new RegExp('\\b'+field+'\\b').test(line));assert(line,field);return line.trim();}).join('\n');
  const methods=['NormalizeFoodTargetTagsLocked','TargetContextMatchesLocked','IsKoishiPhaseWithoutFoodTargetLocked','ReadTargetForChallenge','GetExpectedTargetKind','BuildSource','BuildCaptureStatus','FormatProgress'].map(name=>{const match=text.match(new RegExp('private static [^\\r\\n]+ '+name+'\\('));assert(match,name);return body(text,match[0]);}).join('\n');
  const records=statement(text,'private readonly record struct ChallengeTypeState(')+'\n'+body(text,'private sealed record SpecialBusinessTarget(');
  const cache=baseline?'':['_targetProjectionKey','_targetProjection','_sourceProjectionKey','_sourceProjection','_sourceProjectionTarget'].map(field=>text.split(/\r?\n/).find(line=>line.includes('private static ')&&new RegExp('\\b'+field+'\\b').test(line))).join('\n')+'\n'+statement(text,'private readonly record struct TargetProjectionKey(')+'\n'+statement(text,'private readonly record struct SourceProjectionKey(');
  return `internal static class ${name} {
private static readonly object SyncRoot=new();
${selected}\n${cache}\n${methods}\n${records}
internal static void Set(string field,object? value)=>typeof(${name}).GetField(field,System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.SetValue(null,value);
internal static void Rules(int value)=>KoishiRules.Commit(new[]{"鲜"},new[]{"肉"},new[]{"清酒"},new Dictionary<int,int>{{1,value}});
internal static (object Target,string Source) Read(string raw,string effective,string difficulty="None",bool available=true,bool cache=true){
 var target=ReadTargetForChallenge(raw,effective${baseline?'':',cache'});
 return (target,BuildSource(new(raw,effective,difficulty,"test",available),target${baseline?'':',cache'}));
}
}\n`;
}
// 提取字段由测试反射赋值；抑制编译器无法跟踪反射赋值产生的未赋值提示，不抑制行为错误。
let output='#pragma warning disable CS0649\nusing MystiaStewardCompanion.Core;\nusing MystiaStewardCompanion.Save;\n';
output+=wrap('ProjectionProbe',source,false);
const baseline=process.env.SPECIAL_CONTEXT_PROJECTION_BASELINE;
if(baseline)output+=wrap('BaselineProjectionProbe',fs.readFileSync(baseline,'utf8'),true);
output+=`internal static class ReferenceProjection {
internal static void Set(string key,object? value){${baseline?'BaselineProjectionProbe.Set(key,value);':''}}
internal static void Rules(int value){${baseline?'BaselineProjectionProbe.Rules(value);':''}}
internal static (object Target,string Source)? Read(string raw,string effective,string difficulty,bool available,bool cache)=>${baseline?'BaselineProjectionProbe.Read(raw,effective,difficulty,available,cache)':'null'};
}\n`;
const destination=process.argv[2];assert(destination);fs.mkdirSync(path.dirname(destination),{recursive:true});fs.writeFileSync(destination,output);
