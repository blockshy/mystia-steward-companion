using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using MystiaStewardCompanion.Tools.ReadyToRun;

// 显式消费一对已构建的真实IL/R2R，所有负例仅改独占temp副本；从不执行被改字节。
if(args.Length!=3)throw new ArgumentException("参数：原IL.dll R2R.dll 独占输出目录");
var source=Path.GetFullPath(args[0]); var candidate=Path.GetFullPath(args[1]); var output=Path.GetFullPath(args[2]);
if(Directory.Exists(output))throw new InvalidOperationException("拒绝覆盖已有负例证据目录");
Directory.CreateDirectory(output);
var baseline=ReadyToRunAudit.Verify(source,candidate);
if(!baseline["Passed"]!.GetValue<bool>())throw new InvalidOperationException("真实正例失败");
// 全部方法共享同一份不可变字节；预取避免MemoryStream按RVA读取时反复复制区段。
var bytes=File.ReadAllBytes(candidate); using var stream=new MemoryStream(bytes); using var pe=new PEReader(stream,PEStreamOptions.PrefetchEntireImage); var metadata=pe.GetMetadataReader();
int checks=1; var rejected=new List<string>();
int At(int rva){foreach(var section in pe.PEHeaders.SectionHeaders)if(rva>=section.VirtualAddress&&rva<section.VirtualAddress+section.SizeOfRawData)return section.PointerToRawData+rva-section.VirtualAddress;throw new InvalidOperationException("RVA不在原始数据中");}
void Reject(string label,Action<byte[]> mutate)
{
    var changed=(byte[])bytes.Clone(); mutate(changed);var path=Path.Combine(output,label+".dll");File.WriteAllBytes(path,changed);
    var failed=false; string result;
    try{var audit=ReadyToRunAudit.Verify(source,path);failed=!audit["Passed"]!.GetValue<bool>();audit.Remove("Methods");result=audit.ToJsonString();}
    catch(Exception exception){failed=true;result=JsonSerializer.Serialize(new{Error=exception.GetType().Name+": "+exception.Message});}
    if(!failed)throw new InvalidOperationException("变异未被拒绝："+label);
    File.WriteAllText(Path.Combine(output,label+".json"),result);rejected.Add(label);checks++;
}
var bodies=metadata.MethodDefinitions.Select(h=>(Handle:h,Definition:metadata.GetMethodDefinition(h))).Where(x=>x.Definition.RelativeVirtualAddress>0)
    .Select(x=>(x.Handle,x.Definition,Body:pe.GetMethodBody(x.Definition.RelativeVirtualAddress))).ToArray();
var method=bodies.First(x=>x.Body.GetILBytes()!.Length>4);var methodOffset=At(method.Definition.RelativeVirtualAddress);
int HeaderSize(int offset)=>(bytes[offset]&3)==2?1:(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset))>>12)*4;
Reject("il-body",value=>value[methodOffset+HeaderSize(methodOffset)]^=1);
var fat=bodies.First(x=>(bytes[At(x.Definition.RelativeVirtualAddress)]&3)==3);var fatOffset=At(fat.Definition.RelativeVirtualAddress);
Reject("maxstack",value=>value[fatOffset+2]^=1);
Reject("initlocals",value=>value[fatOffset]^=0x10);
var locals=bodies.First(x=>!x.Body.LocalSignature.IsNil);var localsOffset=At(locals.Definition.RelativeVirtualAddress);
Reject("locals-signature-token",value=>Array.Clear(value,localsOffset+8,4));
var exceptionBody=bodies.First(x=>x.Body.ExceptionRegions.Length>0);var exceptionOffset=At(exceptionBody.Definition.RelativeVirtualAddress);
var sectionOffset=(exceptionOffset+HeaderSize(exceptionOffset)+exceptionBody.Body.GetILBytes()!.Length+3)&~3;
var regionOffset=sectionOffset+4;var tryLengthOffset=regionOffset+((bytes[sectionOffset]&0x40)!=0?8:4);
Reject("exception-region",value=>value[tryLengthOffset]^=1);
var signatureOffset=pe.PEHeaders.MetadataStartOffset+metadata.GetHeapMetadataOffset(HeapIndex.Blob)+MetadataTokens.GetHeapOffset(method.Definition.Signature);
var prefixSize=(bytes[signatureOffset]&0x80)==0?1:(bytes[signatureOffset]&0xc0)==0x80?2:4;
Reject("method-signature",value=>value[signatureOffset+prefixSize]^=0x20);
var guidOffset=pe.PEHeaders.MetadataStartOffset+metadata.GetHeapMetadataOffset(HeapIndex.Guid)+(MetadataTokens.GetHeapOffset(metadata.GetModuleDefinition().Mvid)-1)*16;
Reject("mvid",value=>value[guidOffset]^=1);
var field=metadata.FieldDefinitions.Select(h=>metadata.GetFieldDefinition(h)).First(x=>x.GetRelativeVirtualAddress()>0);
Reject("static-initializer-data",value=>value[At(field.GetRelativeVirtualAddress())]^=1);
var native=pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory;var nativeOffset=At(native.RelativeVirtualAddress);
Reject("r2r-signature",value=>value[nativeOffset]^=1);
Reject("r2r-version",value=>value[nativeOffset+4]^=1);
var peHeader=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3c));
Reject("machine",value=>value[peHeader+4]^=1);
// 未生成R2R和混用输入必须失败；原文件始终保持不变，不用修改真实构建输出来测试。
if(ReadyToRunAudit.Verify(source,source)["Passed"]!.GetValue<bool>())throw new InvalidOperationException("原IL不能冒充R2R");checks++;
if(ReadyToRunAudit.Verify(candidate,candidate)["Passed"]!.GetValue<bool>())throw new InvalidOperationException("R2R不能冒充原IL输入");checks++;
var final=ReadyToRunAudit.Verify(source,candidate);
if(!final["Passed"]!.GetValue<bool>()||final["CandidateSha256"]!.GetValue<string>()!=baseline["CandidateSha256"]!.GetValue<string>())throw new InvalidOperationException("测试期间原件变化");checks++;
var summary=new{Checks=checks,Rejected=rejected,OriginalSha256=baseline["OriginalSha256"]!.GetValue<string>(),CandidateSha256=baseline["CandidateSha256"]!.GetValue<string>(),ExecutedTargets=false};
File.WriteAllText(Path.Combine(output,"summary.json"),JsonSerializer.Serialize(summary,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine(JsonSerializer.Serialize(summary));
