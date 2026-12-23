using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FormDesigner.DesignerSystem.AxamlRoundTrip;

namespace FormDesigner.DesignerSystem.Binding;

public sealed partial class ReflectionBindingMetadataProvider
{
    // Recognition never uses the runtime fallback of DiscoverSources.
    internal static (string AssemblyName, Version AssemblyVersion, string TargetFramework, IReadOnlyList<AxamlTypeIdentity> Types) ReadAxamlTypes(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var assembly = reader.GetAssemblyDefinition();
        var name = reader.GetString(assembly.Name);
        var target = "";
        var aliases = new List<(string Clr, string Xml)>();
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = GetPortableAttributeTypeFullName(reader, handle);
            if (attribute is not ("Avalonia.Metadata.XmlnsDefinitionAttribute" or "System.Runtime.Versioning.TargetFrameworkAttribute")) continue;
            var blob = reader.GetBlobReader(reader.GetCustomAttribute(handle).Value);
            if (blob.ReadUInt16() != 1 || blob.ReadSerializedString() is not { } value) continue;
            if (attribute == "System.Runtime.Versioning.TargetFrameworkAttribute") target = value;
            else if (blob.ReadSerializedString() is { } clr) aliases.Add((clr, value));
        }
        var result = new List<AxamlTypeIdentity>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public || type.GetGenericParameters().Count != 0) continue;
            var ns = reader.GetString(type.Namespace);
            var props = new List<string>();
            var rowProperties = new List<AxamlRowProperty>();
            var fields = new List<string>();
            foreach (var property in type.GetProperties())
            {
                var definition = reader.GetPropertyDefinition(property);
                var accessors = definition.GetAccessors();
                var readable = PublicInstanceMethod(reader, accessors.Getter);
                rowProperties.Add(ReadRowProperty(reader, name, definition, accessors, readable));
                if (!readable) continue;
                var info = ReadPortableMetadataProperty(reader,property);
                if (info.IsPublicReadable) props.Add(info.Name + " · " + info.TypeName);
            }
            foreach (var fieldHandle in type.GetFields())
            {
                var field = reader.GetFieldDefinition(fieldHandle);
                if ((field.Attributes & (FieldAttributes.FieldAccessMask | FieldAttributes.Static)) !=
                    (FieldAttributes.Public | FieldAttributes.Static)) continue;
                var fieldName = reader.GetString(field.Name);
                if (!fieldName.EndsWith("Property", StringComparison.Ordinal)) continue;
                var signature = field.DecodeSignature(PortableMetadataSignatureTypeProvider.Instance, genericContext: null);
                if (signature.StartsWith("Avalonia.StyledProperty", StringComparison.Ordinal) ||
                    signature.StartsWith("Avalonia.DirectProperty", StringComparison.Ordinal) ||
                    signature.StartsWith("Avalonia.AttachedProperty", StringComparison.Ordinal))
                    fields.Add(fieldName + " · " + signature);
            }
            result.Add(new(reader.GetString(type.Name), ns, name, GetEntityFullName(reader,type.BaseType),
                aliases.Where(a=>a.Clr==ns).Select(a=>a.Xml).ToArray(),null,props)
            {
                BaseAssemblyName = BaseAssemblyName(reader, type.BaseType, name),
                // Display names omit declaring types. A nested base is not
                // interchangeable with a top-level class of the same name.
                HasTopLevelBase = !type.BaseType.IsNil && type.BaseType.Kind switch
                {
                    HandleKind.TypeDefinition => reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType).GetDeclaringType().IsNil,
                    HandleKind.TypeReference => reader.GetTypeReference((TypeReferenceHandle)type.BaseType).ResolutionScope.Kind == HandleKind.AssemblyReference,
                    _ => false
                },
                IsAbstract = (type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) != 0,
                HasPublicDefaultConstructor = type.GetMethods().Any(m => IsPublicDefaultConstructor(reader, m)),
                PropertyFields = fields,
                RowProperties = rowProperties
            });
        }
        return (name, assembly.Version, target, result);
    }

    private static bool IsPublicDefaultConstructor(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var method = reader.GetMethodDefinition(handle);
        if ((method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
            !reader.StringComparer.Equals(method.Name, ".ctor")) return false;
        var signature = reader.GetBlobReader(method.Signature);
        var header = signature.ReadSignatureHeader();
        return header.IsInstance && !header.IsGeneric && signature.ReadCompressedInteger() == 0;
    }

    private static string BaseAssemblyName(MetadataReader reader, EntityHandle handle, string localAssembly)
    {
        if (handle.Kind == HandleKind.TypeDefinition) return localAssembly;
        while (handle.Kind == HandleKind.TypeReference)
            handle = reader.GetTypeReference((TypeReferenceHandle)handle).ResolutionScope;
        return handle.Kind == HandleKind.AssemblyReference
            ? reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)handle).Name)
            : "";
    }
}
