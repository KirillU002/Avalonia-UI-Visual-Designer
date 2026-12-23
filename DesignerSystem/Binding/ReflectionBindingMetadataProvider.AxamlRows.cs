using FormDesigner.DesignerSystem.AxamlRoundTrip;
using System;
using System.Reflection;
using System.Reflection.Metadata;

namespace FormDesigner.DesignerSystem.Binding;

public sealed partial class ReflectionBindingMetadataProvider
{
    private const string CoreLibrary = "System.Private.CoreLib";

    private static bool PublicInstanceMethod(MetadataReader reader, MethodDefinitionHandle handle) =>
        !handle.IsNil && (reader.GetMethodDefinition(handle).Attributes &
            (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) == MethodAttributes.Public;

    // The existing display signature intentionally flattens Nullable<T> and
    // loses assembly identity. Read the small supported subset from the same
    // PE snapshot, without resolving or loading any referenced assembly.
    private static AxamlRowProperty ReadRowProperty(MetadataReader reader, string assembly, PropertyDefinition property,
        PropertyAccessors accessors, bool readable)
    {
        var name = reader.GetString(property.Name);
        AxamlRowProperty Hidden() => new(name, "", "", false);
        if (!readable) return Hidden();
        try
        {
            var blob = reader.GetBlobReader(property.Signature);
            if (!blob.ReadSignatureHeader().IsInstance || blob.ReadCompressedInteger() != 0) return Hidden();
            var propertyType = blob;
            var code = blob.ReadSignatureTypeCode();
            var array = code == SignatureTypeCode.SZArray;
            string? generic = null;
            if (code == SignatureTypeCode.GenericTypeInstance)
            {
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle ||
                    !FrameworkReference(reader, blob.ReadTypeHandle(), out generic) ||
                    blob.ReadCompressedInteger() != 1) return Hidden();
            }

            var item = ReadRowType(reader, assembly, array || generic != null ? blob.ReadSignatureTypeCode() : code, ref blob);
            if (item == null || blob.RemainingBytes != 0) return Hidden();
            var (type, owner) = item.Value;
            var writable = PublicInstanceMethod(reader, accessors.Setter) && HasPlainSetter(reader, accessors.Setter, propertyType);
            if (array) return new(name, type + "[]", owner, writable, type, owner);
            if (generic == null) return new(name, type, owner, writable);
            if (generic == "System.Nullable`1")
                return owner == CoreLibrary ? new(name, $"System.Nullable<{type}>", CoreLibrary, writable) : Hidden();
            if (generic is not ("System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.ICollection`1"
                or "System.Collections.Generic.IReadOnlyCollection`1" or "System.Collections.Generic.IList`1"
                or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.List`1"
                or "System.Collections.ObjectModel.Collection`1" or "System.Collections.ObjectModel.ReadOnlyCollection`1"
                or "System.Collections.ObjectModel.ObservableCollection`1" or "System.Collections.ObjectModel.ReadOnlyObservableCollection`1"))
                return Hidden();
            var collectionAssembly = generic.Contains("ObservableCollection", StringComparison.Ordinal) ? "System.ObjectModel" : CoreLibrary;
            return new(name, $"{generic[..^2]}<{type}>", collectionAssembly, writable, type, owner);
        }
        catch (BadImageFormatException) { return Hidden(); }
    }

    private static bool HasPlainSetter(MetadataReader reader, MethodDefinitionHandle setter, BlobReader propertyType)
    {
        var signature = reader.GetBlobReader(reader.GetMethodDefinition(setter).Signature);
        // An init accessor has modreq(IsExternalInit) before void. Reject all
        // modified returns, and require the parameter to match the property.
        if (signature.ReadSignatureHeader() is not { IsInstance: true, IsGeneric: false } ||
            signature.ReadCompressedInteger() != 1 || signature.ReadSignatureTypeCode() != SignatureTypeCode.Void ||
            signature.RemainingBytes != propertyType.RemainingBytes) return false;
        while (signature.RemainingBytes > 0)
            if (signature.ReadByte() != propertyType.ReadByte()) return false;
        return true;
    }

    private static (string Name, string Assembly)? ReadRowType(MetadataReader reader, string assembly,
        SignatureTypeCode code, ref BlobReader blob)
    {
        if (code == SignatureTypeCode.Object || (byte)code >= (byte)SignatureTypeCode.Boolean && (byte)code <= (byte)SignatureTypeCode.String)
            return (PortableMetadataSignatureTypeProvider.Instance.GetPrimitiveType((PrimitiveTypeCode)code), CoreLibrary);
        if (code != SignatureTypeCode.TypeHandle) return null;
        var handle = blob.ReadTypeHandle();
        if (handle.IsNil) return null;
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var local = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
            if ((local.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public ||
                local.GetGenericParameters().Count != 0 || assembly == CoreLibrary) return null;
            return (GetTypeDefinitionFullName(reader, (TypeDefinitionHandle)handle), assembly);
        }
        if (handle.Kind != HandleKind.TypeReference) return null;
        var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference) return null;
        if (FrameworkReference(reader, handle, out var fullName)) return (fullName, CoreLibrary);
        var owner = BaseAssemblyName(reader, handle, assembly);
        return owner is "" or CoreLibrary ? null : (fullName, owner);
    }

    private static bool FrameworkReference(MetadataReader reader, EntityHandle handle, out string name)
    {
        name = "";
        if (handle.IsNil || handle.Kind != HandleKind.TypeReference) return false;
        var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference) return false;
        name = GetTypeReferenceFullName(reader, (TypeReferenceHandle)handle);
        var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
        var expected = reader.GetString(assembly.Name) switch
        {
            "System.Runtime" or "System.Collections" or "System.ObjectModel" => "B03F5F7F11D50A3A",
            "mscorlib" or "System" => "B77A5C561934E089",
            "netstandard" => "CC7B13FFCD2DDD51",
            CoreLibrary => "7CEC85D7BEA7798E",
            _ => null
        };
        return expected != null && reader.GetBlobReader(assembly.PublicKeyOrToken).Length == 8 &&
            Convert.ToHexString(reader.GetBlobBytes(assembly.PublicKeyOrToken)) == expected;
    }
}
