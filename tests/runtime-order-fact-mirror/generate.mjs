import {readFileSync,writeFileSync,mkdirSync} from 'node:fs';
import {resolve,dirname,join} from 'node:path';
import {fileURLToPath} from 'node:url';
import {createHash} from 'node:crypto';

// 保留整个生产方法，不能在测试里手写一份“优化后算法”。仅原生读取边界由替身实现。
const repo=resolve(dirname(fileURLToPath(import.meta.url)),'../..');
const baseline=process.env.MYSTIA_ORDER_BASELINE_ROOT;
const source=relative=>readFileSync(join(repo,relative),'utf8');
const old=relative=>readFileSync(join(baseline?resolve(baseline):repo,relative),'utf8');
function method(text,name){
  const declaration=new RegExp(`^[ \\t]*(?:private|internal|public)[^\\r\\n]*\\b${name}\\s*\\(`,'m');
  const match=declaration.exec(text);if(!match)throw new Error('方法缺失 '+name);
  const start=match.index,open=text.indexOf('{',start);
  let depth=0,state='code';
  for(let i=open;i<text.length;i++){
    const c=text[i],next=text[i+1];
    if(state==='line'){if(c==='\n')state='code';continue;}
    if(state==='block'){if(c==='*'&&next==='/'){state='code';i++;}continue;}
    if(state==='string'||state==='char'){if(c==='\\'){i++;continue;}if(c===(state==='string'?'"':"'"))state='code';continue;}
    if(c==='/'&&next==='/'){state='line';i++;continue;}if(c==='/'&&next==='*'){state='block';i++;continue;}
    if(c==='"'){state='string';continue;}if(c==="'"){state='char';continue;}
    if(c==='{')depth++;else if(c==='}'&&--depth===0)return text.slice(start,i+1);
  }
  throw new Error('方法边界无法解析 '+name);
}
const normalPath='mods/bepinex/src/Save/RuntimeNormalOrderSnapshotService.cs';
const rarePath='mods/bepinex/src/Save/NightBusinessReflectionProvider.cs';
const projectionPath='mods/bepinex/src/Save/RuntimeNormalOrderProjection.cs';
const patiencePath='mods/bepinex/src/Save/RuntimeOrderPatienceReader.cs';
// 冻结整条普客服务与投影链，不能让旧服务悄悄引用当前分组/首见实现。
const oldNormal=old(normalPath).replaceAll('RuntimeNormalOrderSnapshotService','BaselineNormalOrderSnapshotService')
  .replaceAll('RuntimeNormalOrderProjection','BaselineNormalOrderProjection');
const oldProjection=old(projectionPath).replaceAll('RuntimeNormalOrderProjection','BaselineNormalOrderProjection');
function rare(type,text,current){
  const names=['ReadRuntimeCapturedOrders','FindActiveGuestForCapturedOrder','TryReadActiveOrderLifecycle','IsCompatibleDesk'];
  return `namespace MystiaStewardCompanion.Save { internal sealed class ${type}: RareProbeBoundary {
    public ${type}(DataRepository repository):base(repository){}
    private readonly RuntimeOrderFactMirror<RareStaticFacts> _facts=new(32);
    public RuntimeOrderFactMirrorDiagnostics Diagnostics => _facts.Diagnostics;
    private readonly HashSet<RuntimeOrderFactKey> _liveFactKeys=new();
    private long _factGeneration,_factEpoch,_captureVersion,_factLease;
    private bool _loading;
    private sealed record RareStaticFacts(int? IdentityId,string? IdentityName,string FoodTag,string BeverageTag);
    public List<NightBusinessOrder> Read(IReadOnlyList<CapturedRuntimeSpecialOrder> orders,IReadOnlyList<NightBusinessGuest> guests,bool reconcile=false){
      if(_loading){_facts.Invalidate();throw new InvalidOperationException("rare probe reentry");}
      _loading=true;try{return ReadCore(orders,guests,reconcile);}finally{_loading=false;}
    }
    private List<NightBusinessOrder> ReadCore(IReadOnlyList<CapturedRuntimeSpecialOrder> orders,IReadOnlyList<NightBusinessGuest> guests,bool reconcile){
      _factGeneration=RuntimeNightBusinessLifecycle.Generation;_factEpoch=SpecialOrderRuntimeCapture.FactEpoch;
      _captureVersion=SpecialOrderRuntimeCapture.ChangeVersion;_factLease=_facts.Begin(_factGeneration,_factEpoch,reconcile);_liveFactKeys.Clear();
      var result=ReadRuntimeCapturedOrders(orders,guests).ToList();
      if(!IsFactReadCurrent()||!_facts.IsCurrent(_factLease)){_facts.Invalidate();throw new InvalidOperationException("rare read invalidated");}
      _facts.Retain(_factLease,_liveFactKeys);return result;
    }
    private bool IsFactReadCurrent()=>RuntimeNightBusinessLifecycle.IsActive&&RuntimeNightBusinessLifecycle.Generation==_factGeneration
      &&SpecialOrderRuntimeCapture.FactEpoch==_factEpoch&&SpecialOrderRuntimeCapture.ChangeVersion==_captureVersion;
    ${names.map(name=>method(text,name)).join('\n')}
  }}\n`;
}
function wrapSaveType(text){
  return text.replace(/^using [^\n]+;\r?\n/gm,'')
    .replace('namespace MystiaStewardCompanion.Save;','namespace MystiaStewardCompanion.Save {')+'\n}';
}
const body=`#nullable enable
using MystiaStewardCompanion.Core;
using System.Runtime.CompilerServices;
using static MystiaStewardCompanion.Save.RuntimeReflectionUtility;
internal static class TestEvidence { public const bool HasFrozenBaseline=${baseline?'true':'false'}; }
${wrapSaveType(oldNormal)}
${wrapSaveType(oldProjection)}
${wrapSaveType(old(patiencePath).replaceAll('RuntimeOrderPatienceReader','BaselineOrderPatienceProbe'))}
${wrapSaveType(source(patiencePath).replaceAll('RuntimeOrderPatienceReader','CurrentOrderPatienceProbe'))}
${rare('CurrentRareProjectionProbe',source(rarePath),true)}
${rare('BaselineRareProjectionProbe',old(rarePath),false)}
`;
const output=resolve(process.argv[2]);mkdirSync(output,{recursive:true});
writeFileSync(join(output,'OrderFactsExtracted.cs'),body);
writeFileSync(join(output,'order-fact-source-identity.json'),JSON.stringify({baselineRoot:baseline??null,
  files:[normalPath,rarePath,projectionPath,patiencePath].map(path=>({path,current:createHash('sha256').update(source(path)).digest('hex'),baseline:createHash('sha256').update(old(path)).digest('hex')}))},null,2));
