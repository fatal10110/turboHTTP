// Public API lister for the API baseline gate (#620). Tools~/ci/api_baseline.py builds it (the project
// is generated into .build/api-lister) and runs it over the shadow build's DLLs. It reads the metadata
// tables with System.Reflection.Metadata and loads nothing, so UnityEngine and the other references
// need not resolve. Output: one line per visible type, then one indented line per visible member,
// sorted, with C#-like signatures (parameter names and default values included, since renaming a
// parameter breaks named arguments and a changed default is baked into callers).
//
//   ApiLister --out <dir> <assembly.dll>...    writes <dir>/<AssemblyName>.txt for each DLL
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace TurboHTTP.Tools.ApiLister
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length < 3 || args[0] != "--out")
            {
                Console.Error.WriteLine("usage: ApiLister --out <dir> <assembly.dll>...");
                return 2;
            }

            Directory.CreateDirectory(args[1]);
            for (int i = 2; i < args.Length; i++)
            {
                using var stream = File.OpenRead(args[i]);
                using var pe = new PEReader(stream);
                MetadataReader md = pe.GetMetadataReader();
                string name = md.GetString(md.GetAssemblyDefinition().Name);
                var lines = new ApiWriter(md).Write();
                File.WriteAllText(Path.Combine(args[1], name + ".txt"), string.Concat(lines.ConvertAll(l => l + "\n")));
            }

            return 0;
        }
    }

    internal readonly struct GenericContext
    {
        public readonly ImmutableArray<string> TypeParameters;
        public readonly ImmutableArray<string> MethodParameters;

        public GenericContext(ImmutableArray<string> typeParameters, ImmutableArray<string> methodParameters)
        {
            TypeParameters = typeParameters;
            MethodParameters = methodParameters;
        }
    }

    /// <summary>Renders signature types as C#-like names (keywords for primitives, `Name&lt;T&gt;` for generics).</summary>
    internal sealed class NameProvider : ISignatureTypeProvider<string, GenericContext>
    {
        private static readonly Regex Arity = new Regex("`\\d+", RegexOptions.CultureInvariant);

        public string GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            switch (typeCode)
            {
                case PrimitiveTypeCode.Boolean: return "bool";
                case PrimitiveTypeCode.Byte: return "byte";
                case PrimitiveTypeCode.SByte: return "sbyte";
                case PrimitiveTypeCode.Char: return "char";
                case PrimitiveTypeCode.Int16: return "short";
                case PrimitiveTypeCode.UInt16: return "ushort";
                case PrimitiveTypeCode.Int32: return "int";
                case PrimitiveTypeCode.UInt32: return "uint";
                case PrimitiveTypeCode.Int64: return "long";
                case PrimitiveTypeCode.UInt64: return "ulong";
                case PrimitiveTypeCode.Single: return "float";
                case PrimitiveTypeCode.Double: return "double";
                case PrimitiveTypeCode.String: return "string";
                case PrimitiveTypeCode.Object: return "object";
                case PrimitiveTypeCode.Void: return "void";
                case PrimitiveTypeCode.IntPtr: return "System.IntPtr";
                case PrimitiveTypeCode.UIntPtr: return "System.UIntPtr";
                case PrimitiveTypeCode.TypedReference: return "System.TypedReference";
                default: return typeCode.ToString();
            }
        }

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            TypeDefinition t = reader.GetTypeDefinition(handle);
            string name = reader.GetString(t.Name);
            TypeDefinitionHandle declaring = t.GetDeclaringType();
            if (!declaring.IsNil)
                return GetTypeFromDefinition(reader, declaring, rawTypeKind) + "." + name;
            string ns = reader.GetString(t.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            TypeReference r = reader.GetTypeReference(handle);
            string name = reader.GetString(r.Name);
            if (r.ResolutionScope.Kind == HandleKind.TypeReference)
                return GetTypeFromReference(reader, (TypeReferenceHandle)r.ResolutionScope, rawTypeKind) + "." + name;
            string ns = reader.GetString(r.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        public string GetTypeFromSpecification(MetadataReader reader, GenericContext genericContext,
            TypeSpecificationHandle handle, byte rawTypeKind)
        {
            return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) =>
            elementType + "[" + new string(',', shape.Rank - 1) + "]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPinnedType(string elementType) => elementType;

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            Arity.Replace(genericType, "") + "<" + string.Join(", ", typeArguments) + ">";

        public string GetGenericTypeParameter(GenericContext genericContext, int index) =>
            index < genericContext.TypeParameters.Length ? genericContext.TypeParameters[index] : "!" + index;

        public string GetGenericMethodParameter(GenericContext genericContext, int index) =>
            index < genericContext.MethodParameters.Length ? genericContext.MethodParameters[index] : "!!" + index;

        public string GetFunctionPointerType(MethodSignature<string> signature) =>
            "delegate*<" + string.Join(", ", signature.ParameterTypes) + (signature.ParameterTypes.Length > 0 ? ", " : "")
            + signature.ReturnType + ">";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired)
        {
            // `in` parameters and `ref readonly` returns: modreq(InAttribute) on the by-ref type.
            if (isRequired && modifier == "System.Runtime.InteropServices.InAttribute" && unmodifiedType.EndsWith("&", StringComparison.Ordinal))
                return "in " + unmodifiedType.Substring(0, unmodifiedType.Length - 1);
            // `init` accessors: modreq(IsExternalInit) on the setter's void return.
            if (isRequired && modifier == "System.Runtime.CompilerServices.IsExternalInit")
                return unmodifiedType + " modreq(IsExternalInit)";
            return unmodifiedType;
        }
    }

    internal sealed class ApiWriter
    {
        private const string Indent = "  ";
        private readonly MetadataReader _md;
        private readonly NameProvider _names = new NameProvider();

        public ApiWriter(MetadataReader md)
        {
            _md = md;
        }

        public List<string> Write()
        {
            var types = new List<KeyValuePair<string, List<string>>>();
            foreach (TypeDefinitionHandle h in _md.TypeDefinitions)
            {
                if (!IsVisible(h))
                    continue;
                TypeDefinition t = _md.GetTypeDefinition(h);
                var ctx = new GenericContext(GenericNames(t.GetGenericParameters()), ImmutableArray<string>.Empty);
                var members = new List<string>();
                bool isEnum = BaseName(t, ctx) == "System.Enum";
                var accessors = new HashSet<MethodDefinitionHandle>();

                foreach (PropertyDefinitionHandle ph in t.GetProperties())
                    AddProperty(_md.GetPropertyDefinition(ph), ctx, members, accessors);
                foreach (EventDefinitionHandle eh in t.GetEvents())
                    AddEvent(_md.GetEventDefinition(eh), ctx, members, accessors);
                foreach (FieldDefinitionHandle fh in t.GetFields())
                    AddField(_md.GetFieldDefinition(fh), ctx, isEnum, members);
                foreach (MethodDefinitionHandle mh in t.GetMethods())
                {
                    if (!accessors.Contains(mh))
                        AddMethod(_md.GetMethodDefinition(mh), ctx, (t.Attributes & TypeAttributes.Interface) != 0, members);
                }

                members.Sort(StringComparer.Ordinal);
                var lines = new List<string> { TypeHeader(h, t, ctx) };
                foreach (string m in members)
                    lines.Add(Indent + m);
                types.Add(new KeyValuePair<string, List<string>>(DisplayName(h), lines));
            }

            types.Sort((a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
            var result = new List<string>();
            foreach (var t in types)
                result.AddRange(t.Value);
            return result;
        }

        private bool IsVisible(TypeDefinitionHandle h)
        {
            TypeDefinition t = _md.GetTypeDefinition(h);
            switch (t.Attributes & TypeAttributes.VisibilityMask)
            {
                case TypeAttributes.Public:
                    return true;
                case TypeAttributes.NestedPublic:
                case TypeAttributes.NestedFamily:
                case TypeAttributes.NestedFamORAssem:
                    return IsVisible(t.GetDeclaringType());
                default:
                    return false;
            }
        }

        private static string Access(int access)
        {
            // MethodAttributes and FieldAttributes share the member access encoding.
            switch (access)
            {
                case (int)MethodAttributes.Public: return "public";
                case (int)MethodAttributes.Family: return "protected";
                case (int)MethodAttributes.FamORAssem: return "protected internal";
                default: return null;
            }
        }

        private static string MethodAccess(MethodDefinition m) => Access((int)(m.Attributes & MethodAttributes.MemberAccessMask));

        private static int AccessRank(string access) => access == "public" ? 3 : access == "protected internal" ? 2 : access == "protected" ? 1 : 0;

        private ImmutableArray<string> GenericNames(GenericParameterHandleCollection parameters)
        {
            var names = ImmutableArray.CreateBuilder<string>(parameters.Count);
            foreach (GenericParameterHandle gh in parameters)
                names.Add(_md.GetString(_md.GetGenericParameter(gh).Name));
            return names.MoveToImmutable();
        }

        private string DisplayName(TypeDefinitionHandle h)
        {
            TypeDefinition t = _md.GetTypeDefinition(h);
            string name = _md.GetString(t.Name);
            int tick = name.IndexOf('`');
            if (tick >= 0)
            {
                // Nested types repeat their outer type's parameters; show only their own.
                int own = int.Parse(name.Substring(tick + 1), CultureInfo.InvariantCulture);
                var all = GenericNames(t.GetGenericParameters());
                var mine = new List<string>();
                for (int i = all.Length - own; i < all.Length; i++)
                    mine.Add(Variance(_md.GetGenericParameter(t.GetGenericParameters()[i])) + all[i]);
                name = name.Substring(0, tick) + "<" + string.Join(", ", mine) + ">";
            }

            TypeDefinitionHandle declaring = t.GetDeclaringType();
            if (!declaring.IsNil)
                return DisplayName(declaring) + "." + name;
            string ns = _md.GetString(t.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        private static string Variance(GenericParameter gp)
        {
            switch (gp.Attributes & GenericParameterAttributes.VarianceMask)
            {
                case GenericParameterAttributes.Covariant: return "out ";
                case GenericParameterAttributes.Contravariant: return "in ";
                default: return "";
            }
        }

        private string Constraints(GenericParameterHandleCollection parameters, GenericContext ctx, int skip)
        {
            var sb = new StringBuilder();
            int index = 0;
            foreach (GenericParameterHandle gh in parameters)
            {
                if (index++ < skip)
                    continue;
                GenericParameter gp = _md.GetGenericParameter(gh);
                var parts = new List<string>();
                GenericParameterAttributes special = gp.Attributes & GenericParameterAttributes.SpecialConstraintMask;
                bool isStruct = (special & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0;
                if ((special & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
                    parts.Add("class");
                if (isStruct)
                    parts.Add("struct");
                var types = new List<string>();
                foreach (GenericParameterConstraintHandle ch in gp.GetConstraints())
                {
                    string type = TypeName(_md.GetGenericParameterConstraint(ch).Type, ctx);
                    if (!(isStruct && type == "System.ValueType"))
                        types.Add(type);
                }

                types.Sort(StringComparer.Ordinal);
                parts.AddRange(types);
                if (!isStruct && (special & GenericParameterAttributes.DefaultConstructorConstraint) != 0)
                    parts.Add("new()");
                if (parts.Count > 0)
                    sb.Append(" where ").Append(_md.GetString(gp.Name)).Append(" : ").Append(string.Join(", ", parts));
            }

            return sb.ToString();
        }

        private string TypeName(EntityHandle h, GenericContext ctx)
        {
            switch (h.Kind)
            {
                case HandleKind.TypeDefinition: return _names.GetTypeFromDefinition(_md, (TypeDefinitionHandle)h, 0);
                case HandleKind.TypeReference: return _names.GetTypeFromReference(_md, (TypeReferenceHandle)h, 0);
                case HandleKind.TypeSpecification:
                    return _md.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(_names, ctx);
                default: return "?";
            }
        }

        private string BaseName(TypeDefinition t, GenericContext ctx) => t.BaseType.IsNil ? null : TypeName(t.BaseType, ctx);

        private string TypeHeader(TypeDefinitionHandle h, TypeDefinition t, GenericContext ctx)
        {
            TypeAttributes a = t.Attributes;
            TypeAttributes visibility = a & TypeAttributes.VisibilityMask;
            string access = visibility == TypeAttributes.NestedFamily ? "protected"
                : visibility == TypeAttributes.NestedFamORAssem ? "protected internal" : "public";
            string baseName = BaseName(t, ctx);
            string kind;
            bool showBase = false;
            if ((a & TypeAttributes.Interface) != 0)
                kind = "interface";
            else if (baseName == "System.Enum")
                kind = "enum";
            else if (baseName == "System.ValueType")
                kind = (HasAttribute(t.GetCustomAttributes(), "System.Runtime.CompilerServices.IsReadOnlyAttribute") ? "readonly " : "")
                    + (HasAttribute(t.GetCustomAttributes(), "System.Runtime.CompilerServices.IsByRefLikeAttribute") ? "ref " : "") + "struct";
            else if (baseName == "System.MulticastDelegate")
                kind = "delegate";
            else
            {
                bool isAbstract = (a & TypeAttributes.Abstract) != 0, isSealed = (a & TypeAttributes.Sealed) != 0;
                kind = (isAbstract && isSealed ? "static " : isAbstract ? "abstract " : isSealed ? "sealed " : "") + "class";
                showBase = baseName != null && baseName != "System.Object";
            }

            var bases = new List<string>();
            if (showBase)
                bases.Add(baseName);
            if (kind == "enum")
                bases.Add(EnumUnderlyingType(t, ctx));
            var interfaces = new List<string>();
            foreach (InterfaceImplementationHandle ih in t.GetInterfaceImplementations())
            {
                EntityHandle itf = _md.GetInterfaceImplementation(ih).Interface;
                if (itf.Kind == HandleKind.TypeDefinition && !IsVisible((TypeDefinitionHandle)itf))
                    continue;
                interfaces.Add(TypeName(itf, ctx));
            }

            interfaces.Sort(StringComparer.Ordinal);
            bases.AddRange(interfaces);
            int outer = t.GetDeclaringType().IsNil ? 0 : _md.GetTypeDefinition(t.GetDeclaringType()).GetGenericParameters().Count;
            return Obsolete(t.GetCustomAttributes()) + access + " " + kind + " " + DisplayName(h)
                + (bases.Count > 0 ? " : " + string.Join(", ", bases) : "")
                + Constraints(t.GetGenericParameters(), ctx, outer);
        }

        private string EnumUnderlyingType(TypeDefinition t, GenericContext ctx)
        {
            foreach (FieldDefinitionHandle fh in t.GetFields())
            {
                FieldDefinition f = _md.GetFieldDefinition(fh);
                if ((f.Attributes & FieldAttributes.Static) == 0)
                    return f.DecodeSignature(_names, ctx);
            }

            return "int";
        }

        private void AddField(FieldDefinition f, GenericContext ctx, bool isEnum, List<string> members)
        {
            FieldAttributes a = f.Attributes;
            string access = Access((int)(a & FieldAttributes.FieldAccessMask));
            if (access == null || (a & FieldAttributes.RTSpecialName) != 0)
                return;
            string name = _md.GetString(f.Name);
            string value = (a & FieldAttributes.HasDefault) != 0 ? " = " + Constant(f.GetDefaultValue()) : "";
            if (isEnum)
            {
                members.Add(Obsolete(f.GetCustomAttributes()) + name + value);
                return;
            }

            string mods = (a & FieldAttributes.Literal) != 0 ? "const "
                : ((a & FieldAttributes.Static) != 0 ? "static " : "") + ((a & FieldAttributes.InitOnly) != 0 ? "readonly " : "");
            members.Add(Obsolete(f.GetCustomAttributes()) + access + " " + mods + f.DecodeSignature(_names, ctx) + " " + name + value);
        }

        private static string Modifiers(MethodDefinition m, bool inInterface)
        {
            MethodAttributes a = m.Attributes;
            string s = (a & MethodAttributes.Static) != 0 ? "static " : "";
            if (inInterface || (a & MethodAttributes.Virtual) == 0)
                return s;
            bool newSlot = (a & MethodAttributes.NewSlot) != 0;
            if ((a & MethodAttributes.Abstract) != 0)
                return s + (newSlot ? "abstract " : "abstract override ");
            if (newSlot)
                return s + ((a & MethodAttributes.Final) != 0 ? "" : "virtual ");
            return s + ((a & MethodAttributes.Final) != 0 ? "sealed override " : "override ");
        }

        private void AddMethod(MethodDefinition m, GenericContext typeCtx, bool inInterface, List<string> members)
        {
            string access = MethodAccess(m);
            if (access == null)
                return;
            var ctx = new GenericContext(typeCtx.TypeParameters, GenericNames(m.GetGenericParameters()));
            MethodSignature<string> sig = m.DecodeSignature(_names, ctx);
            string name = _md.GetString(m.Name);
            bool ctor = name == ".ctor" || name == ".cctor";
            string generics = ctx.MethodParameters.Length > 0 ? "<" + string.Join(", ", ctx.MethodParameters) + ">" : "";
            bool extension = HasAttribute(m.GetCustomAttributes(), "System.Runtime.CompilerServices.ExtensionAttribute");
            members.Add(Obsolete(m.GetCustomAttributes()) + access + " " + Modifiers(m, inInterface) + (ctor ? "" : sig.ReturnType + " ")
                + name + generics + "(" + Parameters(m, sig.ParameterTypes, extension) + ")"
                + Constraints(m.GetGenericParameters(), ctx, 0));
        }

        private string Parameters(MethodDefinition m, ImmutableArray<string> types, bool extension)
        {
            var names = new string[types.Length];
            var rendered = new string[types.Length];
            for (int i = 0; i < types.Length; i++)
                rendered[i] = Param(types[i], false);
            foreach (ParameterHandle ph in m.GetParameters())
            {
                Parameter p = _md.GetParameter(ph);
                int i = p.SequenceNumber - 1;
                if (i < 0 || i >= types.Length)
                    continue;
                string prefix = (i == 0 && extension ? "this " : "")
                    + (HasAttribute(p.GetCustomAttributes(), "System.ParamArrayAttribute") ? "params " : "");
                names[i] = _md.GetString(p.Name);
                rendered[i] = prefix + Param(types[i], (p.Attributes & ParameterAttributes.Out) != 0) + " " + names[i]
                    + ((p.Attributes & ParameterAttributes.HasDefault) != 0 ? " = " + Constant(p.GetDefaultValue()) : "");
            }

            return string.Join(", ", rendered);
        }

        private static string Param(string type, bool isOut)
        {
            if (type.EndsWith("&", StringComparison.Ordinal))
                return (isOut ? "out " : "ref ") + type.Substring(0, type.Length - 1);
            return type;
        }

        private void AddProperty(PropertyDefinition p, GenericContext ctx, List<string> members, HashSet<MethodDefinitionHandle> accessors)
        {
            PropertyAccessors acc = p.GetAccessors();
            var parts = new List<KeyValuePair<string, MethodDefinition>>();
            if (!acc.Getter.IsNil)
            {
                accessors.Add(acc.Getter);
                parts.Add(new KeyValuePair<string, MethodDefinition>("get", _md.GetMethodDefinition(acc.Getter)));
            }

            if (!acc.Setter.IsNil)
            {
                accessors.Add(acc.Setter);
                MethodDefinition setter = _md.GetMethodDefinition(acc.Setter);
                bool init = setter.DecodeSignature(_names, ctx).ReturnType.Contains("IsExternalInit");
                parts.Add(new KeyValuePair<string, MethodDefinition>(init ? "init" : "set", setter));
            }

            string access = null;
            MethodDefinition first = default;
            foreach (var part in parts)
            {
                string a = MethodAccess(part.Value);
                if (AccessRank(a) > AccessRank(access))
                {
                    access = a;
                    first = part.Value;
                }
            }

            if (access == null)
                return;
            var shown = new List<string>();
            foreach (var part in parts)
            {
                string a = MethodAccess(part.Value);
                if (a != null)
                    shown.Add((a == access ? "" : a + " ") + part.Key + ";");
            }

            MethodSignature<string> sig = p.DecodeSignature(_names, ctx);
            string index = sig.ParameterTypes.Length > 0 ? "[" + string.Join(", ", sig.ParameterTypes) + "]" : "";
            bool inInterface = (_md.GetTypeDefinition(first.GetDeclaringType()).Attributes & TypeAttributes.Interface) != 0;
            members.Add(Obsolete(p.GetCustomAttributes()) + access + " " + Modifiers(first, inInterface) + sig.ReturnType + " "
                + _md.GetString(p.Name) + index + " { " + string.Join(" ", shown) + " }");
        }

        private void AddEvent(EventDefinition e, GenericContext ctx, List<string> members, HashSet<MethodDefinitionHandle> accessors)
        {
            EventAccessors acc = e.GetAccessors();
            foreach (MethodDefinitionHandle h in new[] { acc.Adder, acc.Remover, acc.Raiser })
            {
                if (!h.IsNil)
                    accessors.Add(h);
            }

            if (acc.Adder.IsNil)
                return;
            MethodDefinition adder = _md.GetMethodDefinition(acc.Adder);
            string access = MethodAccess(adder);
            if (access == null)
                return;
            bool inInterface = (_md.GetTypeDefinition(adder.GetDeclaringType()).Attributes & TypeAttributes.Interface) != 0;
            members.Add(Obsolete(e.GetCustomAttributes()) + access + " " + Modifiers(adder, inInterface) + "event "
                + TypeName(e.Type, ctx) + " " + _md.GetString(e.Name));
        }

        private string Obsolete(CustomAttributeHandleCollection attributes) =>
            HasAttribute(attributes, "System.ObsoleteAttribute") ? "[Obsolete] " : "";

        private bool HasAttribute(CustomAttributeHandleCollection attributes, string fullName)
        {
            foreach (CustomAttributeHandle h in attributes)
            {
                EntityHandle ctor = _md.GetCustomAttribute(h).Constructor;
                EntityHandle parent;
                if (ctor.Kind == HandleKind.MemberReference)
                    parent = _md.GetMemberReference((MemberReferenceHandle)ctor).Parent;
                else if (ctor.Kind == HandleKind.MethodDefinition)
                    parent = _md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType();
                else
                    continue;
                if ((parent.Kind == HandleKind.TypeReference || parent.Kind == HandleKind.TypeDefinition)
                    && TypeName(parent, default) == fullName)
                    return true;
            }

            return false;
        }

        private string Constant(ConstantHandle h)
        {
            if (h.IsNil)
                return "?";
            System.Reflection.Metadata.Constant c = _md.GetConstant(h);
            BlobReader br = _md.GetBlobReader(c.Value);
            CultureInfo inv = CultureInfo.InvariantCulture;
            switch (c.TypeCode)
            {
                case ConstantTypeCode.Boolean: return br.ReadBoolean() ? "true" : "false";
                case ConstantTypeCode.Char: return "'\\u" + ((int)br.ReadChar()).ToString("X4", inv) + "'";
                case ConstantTypeCode.SByte: return br.ReadSByte().ToString(inv);
                case ConstantTypeCode.Byte: return br.ReadByte().ToString(inv);
                case ConstantTypeCode.Int16: return br.ReadInt16().ToString(inv);
                case ConstantTypeCode.UInt16: return br.ReadUInt16().ToString(inv);
                case ConstantTypeCode.Int32: return br.ReadInt32().ToString(inv);
                case ConstantTypeCode.UInt32: return br.ReadUInt32().ToString(inv);
                case ConstantTypeCode.Int64: return br.ReadInt64().ToString(inv);
                case ConstantTypeCode.UInt64: return br.ReadUInt64().ToString(inv);
                case ConstantTypeCode.Single: return br.ReadSingle().ToString("R", inv);
                case ConstantTypeCode.Double: return br.ReadDouble().ToString("R", inv);
                case ConstantTypeCode.String: return Quote(br.ReadUTF16(br.Length));
                case ConstantTypeCode.NullReference: return "default";
                default: return "?";
            }
        }

        private static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char ch in s)
            {
                if (ch == '"' || ch == '\\')
                    sb.Append('\\').Append(ch);
                else if (ch < 0x20 || ch > 0x7e)
                    sb.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                else
                    sb.Append(ch);
            }

            return sb.Append('"').ToString();
        }
    }
}
