using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

using System.Text.Json.Nodes;

namespace MystiaStewardCompanion.Tools.ReadyToRun;

/// <summary>离线验证R2R仅添加本机代码且保留完整IL语义；不加载程序集，不执行游戏代码。</summary>
public static class ReadyToRunAudit
{
    private sealed record NativeHeader(bool Present,string Machine,int Rva,int Size,string Signature,ushort MajorVersion,ushort MinorVersion);

    public static JsonObject Verify(string originalPath,string candidatePath)
    {
        // 本工具只读取PE字节，从不通过运行时加载被测程序集，也不调用任何游戏目标。
        var originalBytes = File.ReadAllBytes(originalPath);
        using var originalStream = new MemoryStream(originalBytes, writable: false);
        var candidateBytes = File.ReadAllBytes(candidatePath);
        using var candidateStream = new MemoryStream(candidateBytes, writable: false);
        // 每个方法都要按RVA读取方法体。MemoryStream默认按需读取会反复复制PE区段，
        // 因此对已冻结的内存字节一次预取；只改变读取成本，不省略任何方法或元数据校验。
        using var original = new PEReader(originalStream, PEStreamOptions.PrefetchEntireImage);
        using var candidate = new PEReader(candidateStream, PEStreamOptions.PrefetchEntireImage);
        var a = original.GetMetadataReader();
        var b = candidate.GetMetadataReader();
        var differences = new List<string>();
        void Equal<T>(T left, T right, string label) { if (!EqualityComparer<T>.Default.Equals(left, right)) differences.Add(label + ": " + left + " != " + right); }
        void Bytes(byte[] left, byte[] right, string label) { if (!left.AsSpan().SequenceEqual(right)) differences.Add(label + ": byte content differs"); }
        string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        string Identity(MetadataReader reader)
        {
            var definition = reader.GetAssemblyDefinition();
            return $"{reader.GetString(definition.Name)}|{definition.Version}|{reader.GetString(definition.Culture)}|{Convert.ToHexString(reader.GetBlobBytes(definition.PublicKey))}|{definition.Flags}|{definition.HashAlgorithm}";
        }
        var originalMetadata = original.GetMetadata().GetContent().ToArray();
        var candidateMetadata = candidate.GetMetadata().GetContent().ToArray();
        Equal(Identity(a), Identity(b), "Assembly identity");
        Equal(a.GetGuid(a.GetModuleDefinition().Mvid), b.GetGuid(b.GetModuleDefinition().Mvid), "MVID");
        Equal(a.MetadataVersion, b.MetadataVersion, "Metadata version");
        Equal(originalMetadata.Length, candidateMetadata.Length, "Metadata size");
        var tables = new List<object>();
        foreach (TableIndex table in Enum.GetValues(typeof(TableIndex)))
        {
            var countA = a.GetTableRowCount(table); var countB = b.GetTableRowCount(table);
            Equal(countA, countB, table + " row count");
            Equal(a.GetTableRowSize(table), b.GetTableRowSize(table), table + " row size");
            Equal(a.GetTableMetadataOffset(table), b.GetTableMetadataOffset(table), table + " metadata offset");
            if (countA != 0 || countB != 0) tables.Add(new { Table=table.ToString(), CountA=countA, CountB=countB, RowSize=a.GetTableRowSize(table) });
        }

        // ReadyToRun可能只重定位MethodDef和FieldRVA中的绝对RVA。只屏蔽这两个已知4字节列，
        // 再比较完整元数据区域，保证其余所有表、堆、token、字符串、签名和自定义属性逐字节相同。
        byte[] Normalize(MetadataReader reader, byte[] bytes)
        {
            var normalized = (byte[])bytes.Clone();
            foreach (var table in new[] {TableIndex.MethodDef, TableIndex.FieldRva})
            {
                var start = reader.GetTableMetadataOffset(table); var size = reader.GetTableRowSize(table);
                for (var row = 0; row < reader.GetTableRowCount(table); row++) Array.Clear(normalized, start + row * size, 4);
            }
            return normalized;
        }
        var normalizedA = Normalize(a, originalMetadata); var normalizedB = Normalize(b, candidateMetadata);
        Bytes(normalizedA, normalizedB, "All metadata excluding explicit RVA columns");
        int bodyCount = 0, noBodyCount = 0, changedRvas = 0, exceptionRegions = 0;
        var methodRows = new List<object>();
        foreach (var handle in a.MethodDefinitions)
        {
            var row = MetadataTokens.GetRowNumber(handle);
            var ma = a.GetMethodDefinition(handle); var mb = b.GetMethodDefinition(handle);
            var name = a.GetString(ma.Name);
            Equal(a.GetString(ma.Name), b.GetString(mb.Name), $"Method {row} name");
            Equal(ma.Attributes, mb.Attributes, $"Method {row} attributes");
            Equal(ma.ImplAttributes, mb.ImplAttributes, $"Method {row} implementation");
            Bytes(a.GetBlobBytes(ma.Signature), b.GetBlobBytes(mb.Signature), $"Method {row} signature");
            if ((ma.RelativeVirtualAddress == 0) != (mb.RelativeVirtualAddress == 0)) differences.Add($"Method {row} body presence differs");
            if (ma.RelativeVirtualAddress != mb.RelativeVirtualAddress) changedRvas++;
            if (ma.RelativeVirtualAddress == 0 || mb.RelativeVirtualAddress == 0) { noBodyCount++; continue; }
            var ba = original.GetMethodBody(ma.RelativeVirtualAddress); var bb = candidate.GetMethodBody(mb.RelativeVirtualAddress);
            bodyCount++;
            var ilA = ba.GetILBytes()!; var ilB = bb.GetILBytes()!;
            Bytes(ilA, ilB, $"Method {row} IL");
            Equal(ba.MaxStack, bb.MaxStack, $"Method {row} maxstack");
            Equal(ba.LocalVariablesInitialized, bb.LocalVariablesInitialized, $"Method {row} initlocals");
            Equal(MetadataTokens.GetToken(ba.LocalSignature), MetadataTokens.GetToken(bb.LocalSignature), $"Method {row} locals token");
            if (!ba.LocalSignature.IsNil && !bb.LocalSignature.IsNil)
                Bytes(a.GetBlobBytes(a.GetStandaloneSignature(ba.LocalSignature).Signature), b.GetBlobBytes(b.GetStandaloneSignature(bb.LocalSignature).Signature), $"Method {row} locals signature");
            Equal(ba.ExceptionRegions.Length, bb.ExceptionRegions.Length, $"Method {row} EH count");
            for (var i=0; i<Math.Min(ba.ExceptionRegions.Length,bb.ExceptionRegions.Length); i++)
            {
                var ea=ba.ExceptionRegions[i]; var eb=bb.ExceptionRegions[i]; exceptionRegions++;
                Equal(ea.Kind,eb.Kind,$"Method {row} EH {i} kind");
                Equal(ea.TryOffset,eb.TryOffset,$"Method {row} EH {i} try offset"); Equal(ea.TryLength,eb.TryLength,$"Method {row} EH {i} try size");
                Equal(ea.HandlerOffset,eb.HandlerOffset,$"Method {row} EH {i} handler offset"); Equal(ea.HandlerLength,eb.HandlerLength,$"Method {row} EH {i} handler size");
                Equal(ea.FilterOffset,eb.FilterOffset,$"Method {row} EH {i} filter"); Equal(MetadataTokens.GetToken(ea.CatchType),MetadataTokens.GetToken(eb.CatchType),$"Method {row} EH {i} catch token");
            }
            methodRows.Add(new {Token=$"0x{MetadataTokens.GetToken(handle):X8}", Name=name, OldRva=ma.RelativeVirtualAddress, NewRva=mb.RelativeVirtualAddress, IlSize=ilA.Length, IlSha256=Hash(ilA), MaxStack=ba.MaxStack, InitLocals=ba.LocalVariablesInitialized, ExceptionRegions=ba.ExceptionRegions.Length});
        }

        // FieldRVA初始化数据也可能重定位；实际字段类型的显式ClassLayout给出初始化块的长度。
        // 不猜测未知长度，遇到没有可证明长度的重定位字段即使其它元数据一致也判失败。
        var fieldRows = new List<object>();
        foreach (var handle in a.FieldDefinitions)
        {
            var fa=a.GetFieldDefinition(handle); var fb=b.GetFieldDefinition(handle);
            var ra=fa.GetRelativeVirtualAddress(); var rb=fb.GetRelativeVirtualAddress();
            if (ra==0 && rb==0) continue;
            Equal(ra==0,rb==0,"Field RVA presence " + MetadataTokens.GetToken(handle));
            var blob=a.GetBlobReader(fa.Signature);
            var signature=blob.ReadSignatureHeader();
            int size=0;
            var code=blob.ReadSignatureTypeCode();
            if(code==SignatureTypeCode.TypeHandle)
            {
                var type=blob.ReadTypeHandle();
                if(type.Kind==HandleKind.TypeDefinition) size=a.GetTypeDefinition((TypeDefinitionHandle)type).GetLayout().Size;
            }
            else size=code switch
            {
                SignatureTypeCode.Boolean or SignatureTypeCode.Byte or SignatureTypeCode.SByte => 1,
                SignatureTypeCode.Char or SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 => 2,
                SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Single => 4,
                SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Double => 8,
                SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr => original.PEHeaders.PEHeader!.Magic==PEMagic.PE32Plus?8:4,
                _ => 0
            };
            if(size<=0) differences.Add($"Cannot prove initialized field data size: {a.GetString(fa.Name)}");
            else Bytes(original.GetSectionData(ra).GetContent(0,size).ToArray(),candidate.GetSectionData(rb).GetContent(0,size).ToArray(),"Field data "+a.GetString(fa.Name));
            fieldRows.Add(new{Token=$"0x{MetadataTokens.GetToken(handle):X8}",Name=a.GetString(fa.Name),SignatureCode=code.ToString(),OldRva=ra,NewRva=rb,Size=size});
        }
        NativeHeader Header(PEReader reader)
        {
            var directory=reader.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory;
            if(directory.Size==0)return new(false,reader.PEHeaders.CoffHeader.Machine.ToString(),0,0,"",0,0);
            var bytes=reader.GetSectionData(directory.RelativeVirtualAddress).GetContent(0,Math.Min(directory.Size,16)).ToArray();
            return new(true,reader.PEHeaders.CoffHeader.Machine.ToString(),directory.RelativeVirtualAddress,directory.Size,
                $"0x{BinaryPrimitives.ReadUInt32LittleEndian(bytes):X8}",BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)),BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)));
        }
        var native=candidate.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory;
        if(native.Size<16)differences.Add("Candidate ReadyToRun header missing");
        else Equal(BinaryPrimitives.ReadUInt32LittleEndian(candidate.GetSectionData(native.RelativeVirtualAddress).GetContent(0,4).ToArray()),0x00525452U,"R2R signature");
        // 本发布链固定为Windows x64及.NET6 ReadyToRun格式5.4；任何新工具版本须显式复核。
        Equal(original.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size,0,"Source must be original IL");
        Equal(candidate.PEHeaders.CoffHeader.Machine,Machine.Amd64,"Candidate architecture");
        if(native.Size>=16) { var h=Header(candidate); Equal(h.MajorVersion,(ushort)5,"R2R major"); Equal(h.MinorVersion,(ushort)4,"R2R minor"); }
        var result=new{Passed=differences.Count==0, Original=Path.GetFullPath(originalPath),Candidate=Path.GetFullPath(candidatePath),
         OriginalSha256=Hash(originalBytes),CandidateSha256=Hash(candidateBytes),Identity=Identity(a),Mvid=a.GetGuid(a.GetModuleDefinition().Mvid),
         MetadataBytesEqual=originalMetadata.AsSpan().SequenceEqual(candidateMetadata),MetadataNormalizedEqual=normalizedA.AsSpan().SequenceEqual(normalizedB),
         MetadataBytes=originalMetadata.Length,OriginalMetadataSha256=Hash(originalMetadata),CandidateMetadataSha256=Hash(candidateMetadata),
         MethodDefinitions=a.MethodDefinitions.Count,BodyCount=bodyCount,NoBodyCount=noBodyCount,ChangedMethodRvas=changedRvas,ExceptionRegions=exceptionRegions,
         OriginalHeader=Header(original),CandidateHeader=Header(candidate),Tables=tables,Fields=fieldRows,Methods=methodRows,Differences=differences,
         Boundary="PE/metadata/IL只读，不执行目标或验证机器码行为；方法RVA列被单独忽略，其对应IL/局部变量/EH逐项比较；FieldRVA数据独立比较。"};
        return JsonSerializer.SerializeToNode(result)!.AsObject();

    }
}
