using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace MystiaStewardCompanion.Save;

internal sealed partial class RuntimeManagedCodePreparation
{
    /// <summary>
    /// 只读审核显式纯托管类型的完整签名和 IL 闭包。自身 TypeDef 不得越出固定目录；
    /// 返回实际涉及的 AssemblyRef，交给外层以真实框架 TPA、文件身份及模块初始化器继续审核。
    /// 全程只解析 PE 元数据，不 ResolveMember/GetTypes、不创建目标实例，也不执行目标方法。
    /// </summary>
    private HashSet<AssemblyReferenceHandle> ReadPureTypeReferences(PEReader pe, MetadataReader metadata) =>
        new PureDomainReader(pe, metadata, _pureTypeNames).Read();

    /// <summary>
    /// 该解析器按“未知即拒绝”工作：即使新代码只增加一个未列入目录的托管辅助类，
    /// 也必须先显式复核目录，不能通过遍历所有自有类型自动扩大准备范围。
    /// </summary>
    private sealed class PureDomainReader : ISignatureTypeProvider<EntityHandle, object?>
    {
        private const int MaximumMethodIlBytes = 64 * 1024;
        private const int MaximumTotalIlBytes = 256 * 1024;
        private const int MaximumSignatureBytes = 512;
        private const int MaximumReferenceDepth = 64;
        private static readonly Dictionary<ushort, OpCode> IlOpCodes = BuildIlOpCodes();
        private readonly PEReader _pe;
        private readonly MetadataReader _metadata;
        private readonly HashSet<string> _names;
        private readonly Dictionary<string, TypeDefinitionHandle> _typesByName = new(StringComparer.Ordinal);
        private readonly HashSet<TypeDefinitionHandle> _types = new();
        private readonly HashSet<AssemblyReferenceHandle> _references = new();
        private readonly HashSet<EntityHandle> _activeReferences = new();
        private int _totalIlBytes;

        internal PureDomainReader(PEReader pe, MetadataReader metadata, HashSet<string> names)
        {
            _pe = pe;
            _metadata = metadata;
            _names = names;
        }

        internal HashSet<AssemblyReferenceHandle> Read()
        {
            if (_names.Count == 0 || _names.Count > 128) throw Rejected("纯托管类型目录数量无效");
            // 这里只枚举 TypeDef 的名称和嵌套关系，不通过运行时类型加载器解析任何类型。
            foreach (var handle in _metadata.TypeDefinitions)
            {
                var name = DefinitionName(handle, 0);
                if (!_names.Contains(name)) continue;
                if (!_typesByName.TryAdd(name, handle)) throw Rejected("纯托管类型名称存在歧义：" + name);
                _types.Add(handle);
            }
            if (_types.Count != _names.Count) throw Rejected("纯托管类型目录存在缺失项");
            foreach (var handle in _types) ReadType(handle);
            return _references;
        }

        private void ReadType(TypeDefinitionHandle handle)
        {
            var definition = _metadata.GetTypeDefinition(handle);
            var declaringType = definition.GetDeclaringType();
            if (!declaringType.IsNil) ReadTypeToken(declaringType);
            if (!definition.BaseType.IsNil) ReadTypeToken(definition.BaseType);
            foreach (var item in definition.GetInterfaceImplementations())
                ReadTypeToken(_metadata.GetInterfaceImplementation(item).Interface);
            ReadConstraints(definition.GetGenericParameters());
            foreach (var fieldHandle in definition.GetFields()) ReadField(fieldHandle);
            foreach (var methodHandle in definition.GetMethods())
            {
                var method = _metadata.GetMethodDefinition(methodHandle);
                CheckSignature(method.Signature);
                method.DecodeSignature(this, (object?)null);
                ReadConstraints(method.GetGenericParameters());
                // 未调用的原生/抽象定义只核验签名，留给外层方法筛选计为 skipped。
                // IL 一旦引用它们，ReadMethod 会立即拒绝整批准备。
                if (IsManagedBody(method)) ReadBody(method);
            }
            // 显式接口实现也携带方法身份；其声明和实现不能绕开同一类型/依赖闭包。
            foreach (var implementationHandle in definition.GetMethodImplementations())
            {
                var implementation = _metadata.GetMethodImplementation(implementationHandle);
                ReadMethod(implementation.MethodDeclaration, requireBody: false);
                ReadMethod(implementation.MethodBody, requireBody: true);
            }
        }

        private void ReadConstraints(GenericParameterHandleCollection parameters)
        {
            foreach (var parameterHandle in parameters)
                foreach (var constraintHandle in _metadata.GetGenericParameter(parameterHandle).GetConstraints())
                    ReadTypeToken(_metadata.GetGenericParameterConstraint(constraintHandle).Type);
        }

        private void ReadField(FieldDefinitionHandle handle)
        {
            var field = _metadata.GetFieldDefinition(handle);
            ReadTypeToken(field.GetDeclaringType());
            CheckSignature(field.Signature);
            field.DecodeSignature(this, (object?)null);
        }

        private static bool IsManagedBody(MethodDefinition method) => method.RelativeVirtualAddress != 0
            && (method.Attributes & (MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) == 0
            && (method.ImplAttributes & (MethodImplAttributes.InternalCall | MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask)) == 0;

        private void ReadMethod(EntityHandle handle, bool requireBody)
        {
            EnterReference(handle);
            try
            {
                switch (handle.Kind)
                {
                    case HandleKind.MethodDefinition:
                        var method = _metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                        ReadTypeToken(method.GetDeclaringType());
                        if (requireBody && !IsManagedBody(method)) throw Rejected("纯托管 IL 引用非托管、抽象或无方法体的自有方法");
                        CheckSignature(method.Signature);
                        method.DecodeSignature(this, (object?)null);
                        break;
                    case HandleKind.MemberReference:
                        ReadMember((MemberReferenceHandle)handle, expectedMethod: true, requireBody);
                        break;
                    case HandleKind.MethodSpecification:
                        var specification = _metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                        CheckSignature(specification.Signature);
                        specification.DecodeSignature(this, (object?)null);
                        ReadMethod(specification.Method, requireBody);
                        break;
                    default: throw Rejected("未知方法元数据 token");
                }
            }
            finally { _activeReferences.Remove(handle); }
        }

        private void ReadMember(MemberReferenceHandle handle, bool expectedMethod, bool requireBody)
        {
            var member = _metadata.GetMemberReference(handle);
            var isMethod = member.GetKind() == MemberReferenceKind.Method;
            if (isMethod != expectedMethod) throw Rejected("成员引用种类与 IL 操作数不一致");
            EntityHandle owner;
            if (member.Parent.Kind == HandleKind.MethodDefinition)
            {
                if (!isMethod) throw Rejected("字段引用不能以方法为父级");
                ReadMethod(member.Parent, requireBody);
                owner = _metadata.GetMethodDefinition((MethodDefinitionHandle)member.Parent).GetDeclaringType();
            }
            else owner = ReadTypeToken(member.Parent);
            CheckSignature(member.Signature);
            if (isMethod) member.DecodeMethodSignature(this, (object?)null);
            else member.DecodeFieldSignature(this, (object?)null);
            if (!isMethod || !requireBody || owner.Kind != HandleKind.TypeDefinition || owner.IsNil) return;

            // 泛型自有类型的调用可能编码为 MemberRef(TypeSpec)，不能只处理 MethodDef。
            // 对所有同名候选保守检查；任何原生/抽象重载都会关闭本批，避免猜测重载绑定。
            var name = _metadata.GetString(member.Name);
            var found = false;
            foreach (var candidateHandle in _metadata.GetTypeDefinition((TypeDefinitionHandle)owner).GetMethods())
            {
                var candidate = _metadata.GetMethodDefinition(candidateHandle);
                if (_metadata.GetString(candidate.Name) != name) continue;
                found = true;
                if (!IsManagedBody(candidate)) throw Rejected("自有成员引用包含非托管或无方法体候选");
            }
            if (!found) throw Rejected("自有成员引用无法在声明类型中证明");
        }

        private EntityHandle ReadTypeToken(EntityHandle handle)
        {
            EnterReference(handle);
            try
            {
                switch (handle.Kind)
                {
                    case HandleKind.TypeDefinition:
                        if (!_types.Contains((TypeDefinitionHandle)handle)) throw Rejected("纯托管闭包引用目录外自有类型：" + DefinitionName((TypeDefinitionHandle)handle, 0));
                        return handle;
                    case HandleKind.TypeReference:
                        return ReadTypeReference((TypeReferenceHandle)handle);
                    case HandleKind.TypeSpecification:
                        var specification = _metadata.GetTypeSpecification((TypeSpecificationHandle)handle);
                        CheckSignature(specification.Signature);
                        return specification.DecodeSignature(this, (object?)null);
                    default: throw Rejected("未知类型元数据 token");
                }
            }
            finally { _activeReferences.Remove(handle); }
        }

        private EntityHandle ReadTypeReference(TypeReferenceHandle handle)
        {
            var original = handle;
            var names = new List<string>();
            var visited = new HashSet<TypeReferenceHandle>();
            while (true)
            {
                if (visited.Count >= MaximumReferenceDepth || !visited.Add(handle)) throw Rejected("类型引用嵌套超限或成环");
                var reference = _metadata.GetTypeReference(handle);
                names.Add(_metadata.GetString(reference.Name));
                var scope = reference.ResolutionScope;
                if (scope.Kind == HandleKind.TypeReference && !scope.IsNil) { handle = (TypeReferenceHandle)scope; continue; }
                if (scope.Kind == HandleKind.AssemblyReference && !scope.IsNil)
                {
                    _metadata.GetAssemblyReference((AssemblyReferenceHandle)scope);
                    _references.Add((AssemblyReferenceHandle)scope);
                    return original;
                }
                if (scope.Kind != HandleKind.ModuleDefinition || scope.IsNil) throw Rejected("类型引用包含未知或附加模块作用域");
                names.Reverse();
                var ns = _metadata.GetString(reference.Namespace);
                var fullName = (ns.Length == 0 ? "" : ns + ".") + string.Join("+", names);
                if (!_typesByName.TryGetValue(fullName, out var own)) throw Rejected("本模块 TypeRef 越出纯托管目录：" + fullName);
                return own;
            }
        }

        private string DefinitionName(TypeDefinitionHandle handle, int depth)
        {
            if (depth >= MaximumReferenceDepth || handle.IsNil) throw Rejected("类型声明嵌套无效");
            var definition = _metadata.GetTypeDefinition(handle);
            var name = _metadata.GetString(definition.Name);
            var parent = definition.GetDeclaringType();
            if (!parent.IsNil) return DefinitionName(parent, depth + 1) + "+" + name;
            var ns = _metadata.GetString(definition.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private void ReadBody(MethodDefinition method)
        {
            var body = _pe.GetMethodBody(method.RelativeVirtualAddress);
            var il = body.GetILBytes() ?? throw Rejected("方法体 IL 缺失");
            if (il.Length > MaximumMethodIlBytes || il.Length > MaximumTotalIlBytes - _totalIlBytes) throw Rejected("纯托管 IL 超过固定审核上限");
            _totalIlBytes += il.Length;
            if (!body.LocalSignature.IsNil)
            {
                var signature = _metadata.GetStandaloneSignature(body.LocalSignature);
                CheckSignature(signature.Signature);
                signature.DecodeLocalSignature(this, (object?)null);
            }
            var starts = new HashSet<int>();
            var branches = new List<int>();
            var offset = 0;
            var prefixPending = false;
            while (offset < il.Length)
            {
                starts.Add(offset);
                ushort code = il[offset++];
                if (code == 0xfe) { RequireBytes(il, offset, 1); code = (ushort)(0xfe00 | il[offset++]); }
                if (!IlOpCodes.TryGetValue(code, out var operation) || operation.OpCodeType == OpCodeType.Nternal)
                    throw Rejected("未知或保留 IL 指令");
                if (operation == OpCodes.Calli || operation == OpCodes.Ldftn || operation == OpCodes.Ldvirtftn)
                    throw Rejected("纯托管准备不接受函数指针或间接调用");
                prefixPending = operation.OpCodeType == OpCodeType.Prefix;
                switch (operation.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                        RequireBytes(il, offset, 1);
                        var shortDelta = unchecked((sbyte)il[offset++]);
                        branches.Add(checked(offset + shortDelta));
                        break;
                    case OperandType.InlineBrTarget:
                        var delta = ReadInt32(il, ref offset);
                        branches.Add(checked(offset + delta));
                        break;
                    case OperandType.InlineSwitch:
                        var count = ReadInt32(il, ref offset);
                        if (count < 0 || count > (il.Length - offset) / 4) throw Rejected("switch 表越界");
                        var switchEnd = checked(offset + count * 4);
                        for (var index = 0; index < count; index++) branches.Add(checked(switchEnd + ReadInt32(il, ref offset)));
                        break;
                    case OperandType.InlineMethod:
                        ReadMethod(MetadataTokens.EntityHandle(ReadInt32(il, ref offset)), requireBody: true);
                        break;
                    case OperandType.InlineField:
                        ReadFieldToken(MetadataTokens.EntityHandle(ReadInt32(il, ref offset)));
                        break;
                    case OperandType.InlineType:
                        ReadTypeToken(MetadataTokens.EntityHandle(ReadInt32(il, ref offset)));
                        break;
                    case OperandType.InlineTok:
                        ReadGeneralToken(MetadataTokens.EntityHandle(ReadInt32(il, ref offset)));
                        break;
                    case OperandType.InlineString:
                        var stringToken = ReadInt32(il, ref offset);
                        if ((uint)stringToken >> 24 != 0x70) throw Rejected("字符串 token 种类错误");
                        _metadata.GetUserString(MetadataTokens.UserStringHandle(stringToken & 0x00ffffff));
                        break;
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar: SkipBytes(il, ref offset, 1); break;
                    case OperandType.InlineVar: SkipBytes(il, ref offset, 2); break;
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR: SkipBytes(il, ref offset, 4); break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: SkipBytes(il, ref offset, 8); break;
                    default: throw Rejected("未知或间接调用 IL 操作数");
                }
            }
            if (prefixPending) throw Rejected("IL 以未完成前缀结束");
            foreach (var target in branches) if (!starts.Contains(target)) throw Rejected("IL 分支没有指向指令起点");
            foreach (var region in body.ExceptionRegions)
            {
                CheckRegion(starts, il.Length, region.TryOffset, region.TryLength);
                CheckRegion(starts, il.Length, region.HandlerOffset, region.HandlerLength);
                if (region.Kind == ExceptionRegionKind.Catch) ReadTypeToken(region.CatchType);
                else if (region.Kind == ExceptionRegionKind.Filter)
                {
                    if (!starts.Contains(region.FilterOffset)) throw Rejected("异常筛选器边界无效");
                }
                else if (region.Kind != ExceptionRegionKind.Finally && region.Kind != ExceptionRegionKind.Fault)
                    throw Rejected("未知异常区域种类");
            }
        }

        private void ReadFieldToken(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.FieldDefinition && !handle.IsNil) ReadField((FieldDefinitionHandle)handle);
            else if (handle.Kind == HandleKind.MemberReference && !handle.IsNil) ReadMember((MemberReferenceHandle)handle, expectedMethod: false, requireBody: false);
            else throw Rejected("未知字段元数据 token");
        }

        private void ReadGeneralToken(EntityHandle handle)
        {
            if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification) ReadTypeToken(handle);
            else if (handle.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification) ReadMethod(handle, requireBody: true);
            else if (handle.Kind == HandleKind.FieldDefinition) ReadFieldToken(handle);
            else if (handle.Kind == HandleKind.MemberReference)
            {
                if (_metadata.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Method) ReadMethod(handle, requireBody: true);
                else ReadFieldToken(handle);
            }
            else throw Rejected("未知 ldtoken 元数据种类");
        }

        private void EnterReference(EntityHandle handle)
        {
            if (handle.IsNil || _activeReferences.Count >= MaximumReferenceDepth || !_activeReferences.Add(handle))
                throw Rejected("元数据引用为空、递归超限或成环");
        }

        private void CheckSignature(BlobHandle handle)
        {
            var size = _metadata.GetBlobReader(handle).Length;
            // 同时限制签名解码器的嵌套输入规模，避免异常 PE 用深层组合类型耗尽主线程栈。
            if (size == 0 || size > MaximumSignatureBytes) throw Rejected("签名长度超出纯托管审核界限");
        }

        private static void CheckRegion(HashSet<int> starts, int ilLength, int offset, int length)
        {
            if (offset < 0 || length <= 0 || offset > ilLength - length || !starts.Contains(offset)
                || offset + length != ilLength && !starts.Contains(offset + length)) throw Rejected("异常区域没有对齐 IL 边界");
        }

        private static int ReadInt32(byte[] il, ref int offset)
        {
            RequireBytes(il, offset, 4);
            var result = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
            offset += 4;
            return result;
        }

        private static void RequireBytes(byte[] il, int offset, int count)
        {
            if (offset < 0 || count < 0 || offset > il.Length - count) throw Rejected("IL 操作数越界");
        }

        private static void SkipBytes(byte[] il, ref int offset, int count) { RequireBytes(il, offset, count); offset += count; }

        private static Dictionary<ushort, OpCode> BuildIlOpCodes()
        {
            var result = new Dictionary<ushort, OpCode>();
            // 唯一反射目标是 BCL 的 OpCodes 静态常量表；这里绝不读取被审核程序集的字段值。
            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                if (field.FieldType == typeof(OpCode) && field.GetValue(null) is OpCode operation)
                    result[unchecked((ushort)operation.Value)] = operation;
            return result;
        }

        private static InvalidOperationException Rejected(string reason) => new("纯托管准备闭包拒绝：" + reason);

        // 签名解码器先递归访问元素/实参/修饰符，再调用这些组合回调，因此所有嵌套类型都会受审。
        // 返回根类型身份专用于 MemberRef(TypeSpec) 的自有方法门禁；数组等合成类型无自有根。
        public EntityHandle GetArrayType(EntityHandle elementType, ArrayShape shape) => default;
        public EntityHandle GetByReferenceType(EntityHandle elementType) => elementType;
        public EntityHandle GetFunctionPointerType(MethodSignature<EntityHandle> signature) => throw Rejected("签名包含函数指针");
        public EntityHandle GetGenericInstantiation(EntityHandle genericType, ImmutableArray<EntityHandle> typeArguments) => genericType;
        public EntityHandle GetGenericMethodParameter(object? genericContext, int index) => default;
        public EntityHandle GetGenericTypeParameter(object? genericContext, int index) => default;
        public EntityHandle GetModifiedType(EntityHandle modifier, EntityHandle unmodifiedType, bool isRequired) => unmodifiedType;
        public EntityHandle GetPinnedType(EntityHandle elementType) => elementType;
        public EntityHandle GetPointerType(EntityHandle elementType) => elementType;
        public EntityHandle GetPrimitiveType(PrimitiveTypeCode typeCode) => default;
        public EntityHandle GetSZArrayType(EntityHandle elementType) => default;
        public EntityHandle GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => ReadTypeToken(handle);
        public EntityHandle GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => ReadTypeToken(handle);
        public EntityHandle GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => ReadTypeToken(handle);
    }
}
