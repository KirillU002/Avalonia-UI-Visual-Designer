using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

public enum ComponentAssemblySource { Project, ProjectReference, Package, ImportedDll, Plugin, RuntimeReference }

public sealed record ProjectAssemblyContext(string ProjectPath, string TargetPath, string OutputPath,
    string AssemblyName, string TargetFramework, string AssetsFile);

public static class ProjectAssemblyDiscovery
{
    public static AxamlTypeRecognition Discover(ProjectAssemblyContext context)
    {
        var catalog = new AxamlTypeRecognition();
        try
        {
            var directory = Path.GetDirectoryName(LocalPath(context.ProjectPath))!;
            var target = !string.IsNullOrWhiteSpace(context.TargetPath) ? LocalPath(context.TargetPath, directory)
                : !string.IsNullOrWhiteSpace(context.OutputPath) && IsSimpleName(context.AssemblyName)
                    ? Path.Combine(LocalPath(context.OutputPath, directory), context.AssemblyName + ".dll") : "";
            if (!File.Exists(target) || !string.Equals(Path.GetExtension(target), ".dll", StringComparison.OrdinalIgnoreCase))
            {
                catalog.Diagnostics.Add("Сборка активной конфигурации не найдена. Соберите проект и обновите компоненты.");
                return catalog;
            }

            var name = catalog.InspectAssembly(target, ComponentAssemblySource.Project, context.AssemblyName, context.TargetFramework);
            catalog.RuntimeContext = context with { ProjectPath = LocalPath(context.ProjectPath), TargetPath = target, AssemblyName = name };
            var dependencies = Path.ChangeExtension(target, ".deps.json");
            if (!File.Exists(dependencies))
            {
                catalog.Diagnostics.Add("Файл .deps.json отсутствует. Доступны метаданные основной сборки.");
                return catalog;
            }

            var roots = PackageRoots(directory, context.AssetsFile, catalog.Diagnostics);
            using var json = ReadJson(dependencies);
            var root = json.RootElement;
            var runtime = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
            if (!root.GetProperty("targets").TryGetProperty(runtime, out var selected))
                throw new InvalidDataException("В .deps.json отсутствует выбранный runtime target.");
            var libraries = root.GetProperty("libraries");
            var outputDirectory = Path.GetDirectoryName(target)!;
            var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target };
            foreach (var library in selected.EnumerateObject())
            {
                if (!libraries.TryGetProperty(library.Name, out var info)
                    || !info.TryGetProperty("type", out var type)
                    || !library.Value.TryGetProperty("runtime", out var assets)) continue;
                var source = type.GetString() switch
                {
                    "project" => ComponentAssemblySource.ProjectReference,
                    "package" => ComponentAssemblySource.Package,
                    "reference" => ComponentAssemblySource.RuntimeReference,
                    _ => (ComponentAssemblySource?)null
                };
                // Core Avalonia runtime assets are represented by the shipped framework catalog.
                if (source is null || library.Name.StartsWith("Avalonia/", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var asset in assets.EnumerateObject())
                {
                    if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                    var assemblyName = Path.GetFileNameWithoutExtension(asset.Name);
                    if (assemblyName.Equals(name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var file = Path.Combine(outputDirectory, Path.GetFileName(asset.Name));
                    if (!File.Exists(file) && source == ComponentAssemblySource.Package && info.TryGetProperty("path", out var packagePath))
                        file = roots.Select(folder => ContainedPath(folder, packagePath.GetString() + "/" + asset.Name))
                            .FirstOrDefault(candidate => candidate != null && File.Exists(candidate)) ?? "";
                    if (!File.Exists(file) || !inspected.Add(file)) continue;
                    try
                    {
                        if (AxamlTypeRecognition.IsFrameworkAssembly(assemblyName))
                        {
                            var identity = System.Reflection.AssemblyName.GetAssemblyName(file);
                            if (string.Equals(identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                                catalog.ProjectFrameworkAssemblies.Add(assemblyName);
                        }
                        else catalog.InspectAssembly(file, source.Value, assemblyName,
                            packageIdentity: source == ComponentAssemblySource.Package ? library.Name : null);
                    }
                    catch (Exception error) when (IsReadError(error)) { catalog.Diagnostics.Add(Path.GetFileName(file) + " · " + error.Message); }
                }
            }
        }
        catch (Exception error) when (IsReadError(error))
        {
            catalog.Diagnostics.Add("Контекст проекта доступен частично. " + error.Message);
        }
        return catalog;
    }

    private static IReadOnlyList<string> PackageRoots(string directory, string assetsFile, List<string> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(assetsFile)) return Array.Empty<string>();
        try
        {
            using var assets = ReadJson(LocalPath(assetsFile, directory));
            return assets.RootElement.GetProperty("packageFolders").EnumerateObject()
                .Select(p => p.Name).Where(p => Path.IsPathFullyQualified(p) && !IsNetworkOrDevicePath(p)).ToArray();
        }
        catch (Exception error) when (IsReadError(error))
        {
            diagnostics.Add("Пути к восстановленным пакетам недоступны. " + error.Message);
            return Array.Empty<string>();
        }
    }

    private static JsonDocument ReadJson(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonDocument.Parse(stream);
    }

    private static string? ContainedPath(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(segment => segment is ".." or ".")) return null;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(relative, folder);
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static bool IsSimpleName(string name) => !string.IsNullOrWhiteSpace(name)
        && name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static string LocalPath(string path, string? directory = null)
    {
        var fullPath = directory == null ? Path.GetFullPath(path) : Path.GetFullPath(path, directory);
        if (IsNetworkOrDevicePath(fullPath)) throw new InvalidDataException("Для метаданных компонентов требуется локальный путь.");
        return fullPath;
    }

    internal static bool IsNetworkOrDevicePath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.StartsWith("//", StringComparison.Ordinal);

    internal static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or BadImageFormatException
        or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or JsonException or KeyNotFoundException;
}
