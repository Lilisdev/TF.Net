using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace TfNet.Testing;

/// <summary>
/// Reads a built library with System.Reflection.Metadata (no loading, no reflection on internals) for the
/// architecture tests of TfNet.Peer and TfNet.Client; TfNet.Client.Tests links this file.
/// </summary>
internal static class MetadataScan
{
    /// <summary>Public key tokens of the .NET shared framework assemblies.</summary>
    public static readonly HashSet<string> FrameworkTokens = ["b03f5f7f11d50a3a", "cc7b13ffcd2ddd51", "7cec85d7bea7798e", "adb9793829ddae60"];

    /// <summary>Every assembly a library references: name and hex public key token ("" when unsigned).</summary>
    public static List<(string Name, string Token)> References(string libraryPath)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        return [.. md.AssemblyReferences.Select(md.GetAssemblyReference).Select(r => (md.GetString(r.Name), Convert.ToHexStringLower(md.GetBlobBytes(r.PublicKeyOrToken))))];
    }

    /// <summary>The attribute type names on the assembly itself.</summary>
    public static List<string> AssemblyAttributes(string libraryPath)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        return [.. md.GetAssemblyDefinition().GetCustomAttributes().Select(h => AttributeTypeName(md, md.GetCustomAttribute(h)))];
    }

    /// <summary>Namespaces of the top-level types a library defines.</summary>
    public static List<string> TypeNamespaces(string libraryPath)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        return [.. md.TypeDefinitions.Select(md.GetTypeDefinition).Where(t => t.GetDeclaringType().IsNil).Select(t => md.GetString(t.Namespace)).Distinct()];
    }

    /// <summary>Full names of the top-level types a library defines.</summary>
    public static List<string> TypeNames(string libraryPath)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        var provider = new NameProvider(md);
        return [.. md.TypeDefinitions.Where(h => md.GetTypeDefinition(h).GetDeclaringType().IsNil).Select(h => provider.GetTypeFromDefinition(md, h, 0))];
    }

    public static List<TypeDefinition> TypesIn(string libraryPath, string ns)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        return [.. md.TypeDefinitions.Select(md.GetTypeDefinition).Where(t => InNamespace(md, t, ns))];
    }

    static bool InNamespace(MetadataReader md, TypeDefinition type, string ns)
    {
        while (type.GetDeclaringType() is { IsNil: false } outer) type = md.GetTypeDefinition(outer);
        var name = md.GetString(type.Namespace);
        return name == ns || name.StartsWith(ns + ".", StringComparison.Ordinal);
    }

    /// <summary>Every type a namespace's types mention: base types, interfaces, fields, signatures, locals, IL operands, generic arguments, attributes.</summary>
    public static List<string> Scan(string libraryPath, string ns, Func<string, bool> forbidden)
    {
        using var pe = new PEReader(File.OpenRead(libraryPath));
        var md = pe.GetMetadataReader();
        var provider = new NameProvider(md);
        var hits = new SortedSet<string>(StringComparer.Ordinal);

        void Check(string where, string typeName)
        {
            foreach (var part in NameProvider.Split(typeName))
                if (forbidden(part)) hits.Add($"{where}: {part}");
        }

        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            if (!InNamespace(md, type, ns)) continue;
            var typeName = provider.GetTypeFromDefinition(md, typeHandle, 0);
            if (!type.BaseType.IsNil) Check(typeName + " base", provider.Resolve(type.BaseType));
            foreach (var i in type.GetInterfaceImplementations()) Check(typeName + " interface", provider.Resolve(md.GetInterfaceImplementation(i).Interface));
            foreach (var a in type.GetCustomAttributes()) Check(typeName + " attribute", AttributeTypeName(md, md.GetCustomAttribute(a)));
            foreach (var g in type.GetGenericParameters())
                foreach (var c in md.GetGenericParameter(g).GetConstraints()) Check(typeName + " constraint", provider.Resolve(md.GetGenericParameterConstraint(c).Type));
            foreach (var f in type.GetFields())
            {
                var field = md.GetFieldDefinition(f);
                Check($"{typeName}.{md.GetString(field.Name)} field", field.DecodeSignature(provider, null));
            }
            foreach (var p in type.GetProperties())
            {
                var sig = md.GetPropertyDefinition(p).DecodeSignature(provider, null);
                Check($"{typeName} property", sig.ReturnType);
                foreach (var t in sig.ParameterTypes) Check($"{typeName} property", t);
            }
            foreach (var e in type.GetEvents()) Check($"{typeName} event", provider.Resolve(md.GetEventDefinition(e).Type));
            foreach (var m in type.GetMethods())
            {
                var method = md.GetMethodDefinition(m);
                var where = $"{typeName}.{md.GetString(method.Name)}";
                var sig = method.DecodeSignature(provider, null);
                Check(where + " return", sig.ReturnType);
                foreach (var t in sig.ParameterTypes) Check(where + " parameter", t);
                foreach (var a in method.GetCustomAttributes()) Check(where + " attribute", AttributeTypeName(md, md.GetCustomAttribute(a)));
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (!body.LocalSignature.IsNil)
                {
                    foreach (var local in md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(provider, null)) Check(where + " local", local);
                }
                foreach (var operand in ILOperands(body.GetILReader()))
                    Check(where + " IL", provider.ResolveToken(operand));
            }
        }
        return [.. hits];
    }

    /// <summary>Decodes IL instruction by instruction (one- and two-byte opcodes) and yields every metadata token operand.</summary>
    static IEnumerable<int> ILOperands(BlobReader il)
    {
        var tokens = new List<int>();
        while (il.RemainingBytes > 0)
        {
            ILOpCode op = (ILOpCode)il.ReadByte();
            if ((byte)op == 0xFE) op = (ILOpCode)(0xFE00 | il.ReadByte());
            switch (OperandSize(op))
            {
                case OperandKind.Token: tokens.Add(il.ReadInt32()); break;
                case OperandKind.None: break;
                case OperandKind.Byte: il.ReadByte(); break;
                case OperandKind.UInt16: il.ReadUInt16(); break;
                case OperandKind.Int32: il.ReadInt32(); break;
                case OperandKind.Int64: il.ReadInt64(); break;
                case OperandKind.Switch:
                    var count = il.ReadInt32();
                    for (int i = 0; i < count; i++) il.ReadInt32();
                    break;
            }
        }
        return tokens;
    }

    enum OperandKind { None, Byte, UInt16, Int32, Int64, Token, Switch }

    static OperandKind OperandSize(ILOpCode op) => op switch
    {
        ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj or ILOpCode.Jmp or ILOpCode.Ldftn or ILOpCode.Ldvirtftn
            or ILOpCode.Ldfld or ILOpCode.Ldflda or ILOpCode.Stfld or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld
            or ILOpCode.Box or ILOpCode.Unbox or ILOpCode.Unbox_any or ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Newarr
            or ILOpCode.Ldelema or ILOpCode.Ldelem or ILOpCode.Stelem or ILOpCode.Ldobj or ILOpCode.Stobj or ILOpCode.Cpobj
            or ILOpCode.Initobj or ILOpCode.Sizeof or ILOpCode.Mkrefany or ILOpCode.Refanyval or ILOpCode.Constrained
            or ILOpCode.Ldtoken or ILOpCode.Ldstr or ILOpCode.Calli => OperandKind.Token,
        ILOpCode.Switch => OperandKind.Switch,
        ILOpCode.Ldc_i8 => OperandKind.Int64,
        ILOpCode.Ldc_r8 => OperandKind.Int64,
        ILOpCode.Ldc_i4 or ILOpCode.Ldc_r4 or ILOpCode.Br or ILOpCode.Brfalse or ILOpCode.Brtrue or ILOpCode.Beq or ILOpCode.Bge or ILOpCode.Bgt
            or ILOpCode.Ble or ILOpCode.Blt or ILOpCode.Bne_un or ILOpCode.Bge_un or ILOpCode.Bgt_un or ILOpCode.Ble_un or ILOpCode.Blt_un
            or ILOpCode.Leave => OperandKind.Int32,
        ILOpCode.Ldarg or ILOpCode.Ldarga or ILOpCode.Starg or ILOpCode.Ldloc or ILOpCode.Ldloca or ILOpCode.Stloc => OperandKind.UInt16,
        ILOpCode.Ldarg_s or ILOpCode.Ldarga_s or ILOpCode.Starg_s or ILOpCode.Ldloc_s or ILOpCode.Ldloca_s or ILOpCode.Stloc_s or ILOpCode.Ldc_i4_s
            or ILOpCode.Br_s or ILOpCode.Brfalse_s or ILOpCode.Brtrue_s or ILOpCode.Beq_s or ILOpCode.Bge_s or ILOpCode.Bgt_s or ILOpCode.Ble_s
            or ILOpCode.Blt_s or ILOpCode.Bne_un_s or ILOpCode.Bge_un_s or ILOpCode.Bgt_un_s or ILOpCode.Ble_un_s or ILOpCode.Blt_un_s
            or ILOpCode.Leave_s or ILOpCode.Unaligned => OperandKind.Byte,
        _ => OperandKind.None,
    };

    public static string AttributeTypeName(MetadataReader md, CustomAttribute attribute)
    {
        var ctor = attribute.Constructor;
        return ctor.Kind switch
        {
            HandleKind.MemberReference => new NameProvider(md).Resolve(md.GetMemberReference((MemberReferenceHandle)ctor).Parent),
            HandleKind.MethodDefinition => new NameProvider(md).GetTypeFromDefinition(md, md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType(), 0),
            _ => "",
        };
    }

    /// <summary>Turns metadata types into full names; generic instances list their arguments after '&lt;'.</summary>
    sealed class NameProvider(MetadataReader md) : ISignatureTypeProvider<string, object?>
    {
        public static IEnumerable<string> Split(string name) => name.Split(['<', '>', ',', '[', ']', '*', '&', ' '], StringSplitOptions.RemoveEmptyEntries);

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode;
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var t = reader.GetTypeDefinition(handle);
            var name = reader.GetString(t.Name);
            return t.GetDeclaringType() is { IsNil: false } outer ? GetTypeFromDefinition(reader, outer, 0) + "+" + name : Join(reader.GetString(t.Namespace), name);
        }
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var t = reader.GetTypeReference(handle);
            var name = reader.GetString(t.Name);
            return t.ResolutionScope.Kind == HandleKind.TypeReference
                ? GetTypeFromReference(reader, (TypeReferenceHandle)t.ResolutionScope, 0) + "+" + name
                : Join(reader.GetString(t.Namespace), name);
        }
        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr<" + signature.ReturnType + "," + string.Join(",", signature.ParameterTypes) + ">";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType + "<" + modifier + ">";

        static string Join(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

        public string Resolve(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(md, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(md, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(md, null, (TypeSpecificationHandle)handle, 0),
            _ => "",
        };

        /// <summary>The types an IL token refers to: the type, or a member's declaring type and signature, or a method instantiation's arguments.</summary>
        public string ResolveToken(int token)
        {
            if ((token >>> 24) == 0x70) return ""; // ldstr: a user string, not a type
            var handle = MetadataTokens.EntityHandle(token);
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                case HandleKind.TypeReference:
                case HandleKind.TypeSpecification:
                    return Resolve(handle);
                case HandleKind.MemberReference:
                    var member = md.GetMemberReference((MemberReferenceHandle)handle);
                    var parent = member.Parent.Kind is HandleKind.TypeReference or HandleKind.TypeDefinition or HandleKind.TypeSpecification ? Resolve(member.Parent) : "";
                    var signature = member.GetKind() == MemberReferenceKind.Field
                        ? member.DecodeFieldSignature(this, null)
                        : Describe(member.DecodeMethodSignature(this, null));
                    return parent + "<" + signature + ">";
                case HandleKind.MethodDefinition:
                    var method = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return GetTypeFromDefinition(md, method.GetDeclaringType(), 0) + "<" + Describe(method.DecodeSignature(this, null)) + ">";
                case HandleKind.FieldDefinition:
                    var field = md.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return GetTypeFromDefinition(md, field.GetDeclaringType(), 0) + "<" + field.DecodeSignature(this, null) + ">";
                case HandleKind.MethodSpecification:
                    var spec = md.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return ResolveToken(MetadataTokens.GetToken(spec.Method)) + "<" + string.Join(",", spec.DecodeSignature(this, null)) + ">";
                case HandleKind.StandaloneSignature:
                    return Describe(md.GetStandaloneSignature((StandaloneSignatureHandle)handle).DecodeMethodSignature(this, null)); // calli
                default:
                    throw new InvalidOperationException($"Unexpected IL token kind {handle.Kind}");
            }
        }

        static string Describe(MethodSignature<string> s) => s.ReturnType + "," + string.Join(",", s.ParameterTypes);
    }
}
