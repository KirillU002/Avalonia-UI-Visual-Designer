using Avalonia;
using Avalonia.Controls;
using FormDesigner.DesignerSystem.Binding;
using FormDesigner.DesignerSystem.Infrastructure;
using FormDesigner.DesignerSystem.Metadata;
using FormDesigner.PluginContracts;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public sealed record AxamlTypeIdentity(string Name, string Namespace, string AssemblyName, string BaseType,
    IReadOnlyList<string> XmlNamespaces, Type? FrameworkType, IReadOnlyList<string> DeclaredProperties)
{
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : Namespace + "." + Name;
    public string BaseAssemblyName { get; init; } = "";
    public bool IsAbstract { get; init; }
    public bool HasPublicDefaultConstructor { get; init; }
    public IReadOnlyList<string> PropertyFields { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<AxamlRowProperty> RowProperties { get; init; } = Array.Empty<AxamlRowProperty>();
    internal bool HasTopLevelBase { get; init; }
    public IEnumerable<string> Properties => FrameworkType is not {} type ? DeclaredProperties :
        typeof(Control).IsAssignableFrom(type) ? AvaloniaMetadataCatalog.Get(type).Properties.Select(p => p.Key + " · " + p.PropertyType.Name) :
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name + " · " + p.PropertyType.Name);
}

public sealed record ProjectControlDescriptor(AxamlTypeIdentity Identity, ComponentAssemblySource Source, string Kind, bool CanInsert,
    string? AssemblyVersion = null, string? PackageIdentity = null)
{
    public string Id => "project-ui:" + Identity.AssemblyName + ":" + Identity.FullName;
}

public sealed record AxamlRecognitionCapabilities(AxamlTypeIdentity? Identity, bool Inspectable, bool Editable,
    bool StructuralEditable, bool Previewable, bool DescriptorExportable, bool Opaque)
{
    public bool Recognized => Identity != null;
}

// XML identity is separate from the smaller set of reviewed native projection and patch adapters.
public sealed partial class AxamlTypeRecognition
{
    internal const string FrameworkUri = "https://github.com/avaloniaui";
    private const string XamlUri = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly Lazy<ILookup<string, AxamlTypeIdentity>> Framework = new(BuildFrameworkIndex);
    private sealed record Library(string Name, ComponentAssemblySource Source, ILookup<string, AxamlTypeIdentity> Types,
        Version Version, string? PackageIdentity);
    private readonly Dictionary<string, Library> _libraries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string,string),AxamlTypeIdentity?> _resolved = new();
    private static readonly Lazy<ILookup<(string, string), AxamlTypeIdentity>> FrameworkByIdentity =
        new(() => Framework.Value.SelectMany(group => group).ToLookup(t => (t.AssemblyName, t.FullName)));
    private ILookup<(string, string), AxamlTypeIdentity>? _libraryTypes;
    private IReadOnlyList<ProjectControlDescriptor>? _components;
    private string? _projectAssembly;
    internal IEnumerable<string> PluginFiles { get; set; } = Array.Empty<string>();
    private bool _pluginsRead;
    public List<string> Diagnostics { get; } = new();
    public IReadOnlyList<ProjectControlDescriptor> ProjectControls => _components ??= GetProjectControls();
    internal ProjectAssemblyContext? RuntimeContext { get; set; }
    internal HashSet<string> ProjectFrameworkAssemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal string? FindRuntimeAssembly(string name) => _libraries
        .Where(pair => string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase) &&
            IsProjectDependency(pair.Value.Source))
        .Select(pair => pair.Key).Take(2).ToArray() is [var path] ? path : null;

    internal ProjectControlDescriptor? ProjectControl(AxamlElementSyntax element)
    {
        if (_libraries.Count == 0 || element.LocalName.Contains('.')) return null;
        var identity = Resolve(element);
        // A DLL picked in the read-only inspector must not change the document's projection
        // during the next scalar ACK. Projection uses the evaluated project snapshot.
        return identity is { FrameworkType: null } ? ProjectControls.FirstOrDefault(c => c.Identity == identity &&
            IsProjectDependency(c.Source)) : null;
    }

    internal static bool IsProjectDependency(ComponentAssemblySource source) =>
        source is ComponentAssemblySource.Project or ComponentAssemblySource.ProjectReference
            or ComponentAssemblySource.Package or ComponentAssemblySource.RuntimeReference;

    public ProjectControlDescriptor? ResolveRootClass(AxamlElementSyntax root)
    {
        if (root.Parent != null || _projectAssembly == null) return null;
        var scope = AxamlStructuralPolicy.Namespaces(root);
        foreach (var attribute in root.Attributes)
        {
            var colon = attribute.Name.IndexOf(':');
            if (colon > 0 && attribute.Name[(colon + 1)..] == "Class"
                && scope.GetValueOrDefault("xmlns:" + attribute.Name[..colon]) == XamlUri)
                return ProjectControls.FirstOrDefault(item => item.Source == ComponentAssemblySource.Project &&
                    item.Identity.FullName == attribute.Value);
        }
        return null;
    }

    internal static bool IsFrameworkAssembly(string assemblyName) => AvaloniaMetadataCatalog.FrameworkAssemblies
        .Any(assembly => string.Equals(assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));

    private static ILookup<string,AxamlTypeIdentity> BuildFrameworkIndex()
    {
        var entries = new List<AxamlTypeIdentity>();
        foreach (var assembly in AvaloniaMetadataCatalog.FrameworkAssemblies)
        {
            var xmlns = assembly.GetCustomAttributesData().Where(a => a.AttributeType.FullName == "Avalonia.Metadata.XmlnsDefinitionAttribute")
                .ToLookup(a => a.ConstructorArguments[1].Value as string, a => (string)a.ConstructorArguments[0].Value!);
            foreach (var type in assembly.GetExportedTypes().Where(t => !t.IsNested && !t.ContainsGenericParameters))
                entries.Add(new(type.Name, type.Namespace ?? "", assembly.GetName().Name!, type.BaseType?.FullName ?? "",
                    xmlns[type.Namespace].ToArray(), type, Array.Empty<string>()));
        }
        foreach(var type in new[]{typeof(string),typeof(double),typeof(int),typeof(bool)})
            entries.Add(new(type.Name,"System",type.Assembly.GetName().Name!,type.BaseType!.FullName!,
                new[]{XamlUri},type,Array.Empty<string>()));
        return entries.ToLookup(t => t.Name, StringComparer.Ordinal);
    }

    internal static Type? FrameworkType(string uri, string name)
    {
        var matches = Framework.Value[name].Where(t => Matches(t, uri)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].FrameworkType : null;
    }

    public void InspectAssembly(string file)
    {
        var path = Path.GetFullPath(file);
        if (_libraries.TryGetValue(path, out var library) && library.Source != ComponentAssemblySource.ImportedDll)
            return;
        InspectAssembly(path, ComponentAssemblySource.ImportedDll);
    }

    internal string InspectAssembly(string file, ComponentAssemblySource source, string? expectedName = null,
        string? expectedFramework = null, string? packageIdentity = null)
    {
        var path = Path.GetFullPath(file);
        if (ProjectAssemblyDiscovery.IsNetworkOrDevicePath(path))
            throw new InvalidOperationException("Для метаданных компонентов требуется локальный путь.");
        var metadata = ReflectionBindingMetadataProvider.ReadAxamlTypes(path);
        if (!string.IsNullOrWhiteSpace(expectedName) && !string.Equals(expectedName, metadata.AssemblyName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Имя сборки не соответствует контексту проекта.");
        if (!string.IsNullOrWhiteSpace(expectedFramework) && !FrameworkMatches(expectedFramework, metadata.TargetFramework))
            throw new InvalidDataException("TargetFramework сборки не совпадает с активным проектом.");
        _libraries[path] = new(metadata.AssemblyName, source, metadata.Types.ToLookup(t => t.Name, StringComparer.Ordinal),
            metadata.AssemblyVersion, packageIdentity);
        if (source == ComponentAssemblySource.Project) _projectAssembly = metadata.AssemblyName;
        Invalidate();
        return metadata.AssemblyName;
    }

    private static bool FrameworkMatches(string expected, string actual)
    {
        var framework = expected.Split('-')[0];
        if (framework.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
            return actual.Equals(".NETStandard,Version=v" + framework[11..], StringComparison.OrdinalIgnoreCase);
        if (framework.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
            return actual.Equals(".NETCoreApp,Version=v" + framework[10..], StringComparison.OrdinalIgnoreCase);
        if (framework.StartsWith("net", StringComparison.OrdinalIgnoreCase) && framework.Contains('.'))
            return actual.Equals(".NETCoreApp,Version=v" + framework[3..], StringComparison.OrdinalIgnoreCase);
        if (framework.StartsWith("net4", StringComparison.OrdinalIgnoreCase) && framework[3..].All(char.IsDigit))
            return actual.Equals(".NETFramework,Version=v" + string.Join(".", framework[3..].ToCharArray()), StringComparison.OrdinalIgnoreCase);
        return true;
    }

    public bool RemoveImportedAssembly(string file)
    {
        var path = Path.GetFullPath(file);
        if (!_libraries.TryGetValue(path, out var library) || library.Source != ComponentAssemblySource.ImportedDll)
            return false;
        _libraries.Remove(path);
        Invalidate();
        return true;
    }

    private void Invalidate()
    {
        _resolved.Clear();
        _libraryTypes = null;
        _components = null;
    }

    private AxamlTypeIdentity? BaseOf(AxamlTypeIdentity type)
    {
        if (type.BaseAssemblyName.Length == 0) return null;
        var key = (type.BaseAssemblyName, type.BaseType);
        var framework = FrameworkByIdentity.Value[key].SingleOrDefault();
        if (framework is not null) return framework;
        _libraryTypes ??= _libraries.Values.SelectMany(library => library.Types).SelectMany(group => group)
            .ToLookup(t => (t.AssemblyName, t.FullName));
        var candidates = _libraryTypes[key].Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private IEnumerable<AxamlTypeIdentity> Inheritance(AxamlTypeIdentity type)
    {
        var seen = new HashSet<(string, string)>();
        for (AxamlTypeIdentity? current = type; current != null && seen.Add((current.AssemblyName, current.FullName)); current = BaseOf(current))
            yield return current;
    }

    public IEnumerable<string> GetProperties(AxamlTypeIdentity identity) =>
        Inheritance(identity).SelectMany(type => type.Properties.Concat(type.PropertyFields)).Distinct(StringComparer.Ordinal);

    internal bool SupportsNativeCustomLiteral(AxamlTypeIdentity identity, string name) =>
        Inheritance(identity).TakeWhile(type => type.FrameworkType == null).Any(type =>
            type.DeclaredProperties.Any(property => property.StartsWith(name + " · ", StringComparison.Ordinal))
            && type.PropertyFields.Any(field => field.StartsWith(name + "Property · Avalonia.StyledProperty", StringComparison.Ordinal)));

    internal bool CanEditProjectLiteral(AxamlTypeIdentity identity, string name) =>
        name.Contains('.') || !Inheritance(identity).TakeWhile(type => type.FrameworkType == null).Any(type =>
            type.DeclaredProperties.Any(property => property.StartsWith(name + " · ", StringComparison.Ordinal))
            || type.PropertyFields.Any(field => field.StartsWith(name + "Property · ", StringComparison.Ordinal)));

    private IReadOnlyList<ProjectControlDescriptor> GetProjectControls()
    {
        var results = new List<ProjectControlDescriptor>();
        var counts = _libraries.Values.ToLookup(library => library.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var library in _libraries.Values)
        {
            if (library.Source == ComponentAssemblySource.Plugin || IsFrameworkAssembly(library.Name) || counts[library.Name].Skip(1).Any()) continue;
            foreach (var type in library.Types.SelectMany(group => group))
            {
                if (type.IsAbstract) continue;
                var framework = Inheritance(type).FirstOrDefault(candidate => candidate.FrameworkType != null)?.FrameworkType;
                var kind = framework switch
                {
                    null => "",
                    _ when typeof(Window).IsAssignableFrom(framework) => "Window",
                    _ when typeof(UserControl).IsAssignableFrom(framework) => "UserControl",
                    _ when typeof(ItemsControl).IsAssignableFrom(framework) => "ItemsControl",
                    _ when typeof(ContentControl).IsAssignableFrom(framework) => "ContentControl",
                    _ when typeof(Panel).IsAssignableFrom(framework) => "Panel",
                    _ when typeof(Decorator).IsAssignableFrom(framework) => "Decorator",
                    _ when typeof(Avalonia.Controls.Primitives.TemplatedControl).IsAssignableFrom(framework) => "TemplatedControl",
                    _ when typeof(Control).IsAssignableFrom(framework) => "Control",
                    _ => ""
                };
                if (kind.Length == 0) continue;
                var canInsert = kind != "Window" && type.Namespace.Length != 0 && type.HasPublicDefaultConstructor
                    && library.Source is ComponentAssemblySource.Project or ComponentAssemblySource.ProjectReference;
                results.Add(new(type, library.Source, kind, canInsert, library.Version.ToString(), library.PackageIdentity));
            }
        }
        return results.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    public AxamlTypeIdentity? Resolve(string uri, string name)
    {
        if (_resolved.TryGetValue((uri,name),out var cached)) return cached;
        var standard = Framework.Value[name].Where(t => Matches(t,uri)).ToArray();
        AxamlTypeIdentity? result = standard.Length == 1 ? standard[0] : null;
        if (uri is not (FrameworkUri or XamlUri or "") && (standard.Length == 0 || _libraries.Count > 0))
        {
            if (!_pluginsRead)
            {
                _pluginsRead = true;
                foreach (var file in PluginFiles.Concat(PluginRuntimeAssemblyBridge.GetDeclaredRuntimeMetadataPaths()).Distinct(StringComparer.OrdinalIgnoreCase))
                    try { if (!_libraries.ContainsKey(file)) InspectAssembly(file, ComponentAssemblySource.Plugin); }
                    catch (Exception ex) when (ProjectAssemblyDiscovery.IsReadError(ex))
                    { Diagnostics.Add(Path.GetFileName(file) + " · " + ex.Message); }
            }
            var matches = standard.Concat(_libraries.Values.Where(lib => !IsFrameworkAssembly(lib.Name))
                .SelectMany(lib => lib.Types[name]).Where(t => Matches(t,uri,_projectAssembly))).Take(2).ToArray();
            if (matches.Length > 1)
                Diagnostics.Add($"Тип {name} неоднозначен в {uri}. Укажите CLR namespace и сборку.");
            result = matches.Length == 1 ? matches[0] : null;
        }
        return _resolved[(uri,name)] = result;
    }

    private static bool Matches(AxamlTypeIdentity t, string uri, string? projectAssembly = null) =>
        t.XmlNamespaces.Contains(uri == "" ? FrameworkUri : uri, StringComparer.Ordinal) || uri == "using:" + t.Namespace ||
        uri == "clr-namespace:" + t.Namespace && t.AssemblyName == projectAssembly ||
        uri == "clr-namespace:" + t.Namespace + ";assembly=" + t.AssemblyName;

    public AxamlRecognitionCapabilities Inspect(AxamlRoundTripDocument document, AxamlElementSyntax node, IDesignerRegistry registry)
    {
        var identity = Resolve(node);
        var reference = document.SourceMap.Controls.FirstOrDefault(r => r.Element == node);
        var editable = reference != null && document.CapabilityReport.CanSafelyPatch && reference.EditableProperties.Any();
        var isRootCanvas = node == document.SourceMap.CanvasElement;
        var structural = reference != null || isRootCanvas
            ? AxamlStructuralPolicy.Inspect(document,reference?.ControlId) : null;
        var exporter = identity != null && !node.LocalName.Contains('.') && registry.GetControls().Any(d =>
        {
            var native = DesignerRegistry.NativeIdentity(d);
            return native.FullName == identity.FullName && native.Assembly == identity.AssemblyName &&
                DesignerRegistry.CanExportNativeType(registry, d);
        });
        return new(identity, true, editable, structural is { CanAddChild:true } or { CanRemove:true } or { CanReorder:true } or { CanReparent:true },
            isRootCanvas || reference is { ProjectComponent: null } && identity?.FrameworkType != null && typeof(Control).IsAssignableFrom(identity.FrameworkType),
            exporter, reference == null && !isRootCanvas);
    }

    public AxamlTypeIdentity? Resolve(AxamlElementSyntax node)
    {
        if (node.NamespaceUri.Length == 0 && !node.LegacyUnqualified) return null;
        var dot = node.LocalName.IndexOf('.');
        var owner = Resolve(node.NamespaceUri, dot < 0 ? node.LocalName : node.LocalName[..dot]);
        if (dot < 0 || owner == null) return owner;
        var member = node.LocalName[(dot+1)..];
        if (owner.FrameworkType is {} type)
            return type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => p.Name == member) ||
                type.GetField(member + "Property", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy) is {} field
                && typeof(AvaloniaProperty).IsAssignableFrom(field.FieldType) ? owner : null;
        return GetProperties(owner).Any(p => p.StartsWith(member+" · ",StringComparison.Ordinal)
            || p.StartsWith(member+"Property · ",StringComparison.Ordinal)) ? owner : null;
    }
}
