using AvaloniaDesigner.Host.Protocol;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Runtime.InteropServices;

namespace AvaloniaDesigner.VSIX;

internal static class VsProjectContext
{
    public static OpenDocumentPayload? Capture(Document document, IVsSolution? solution)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var project = document.ProjectItem?.ContainingProject;
            if (project is null || string.IsNullOrEmpty(project.FullName))
                return null;

            var config = project.ConfigurationManager?.ActiveConfiguration;
            var configName = config?.ConfigurationName ?? "";
            var platform = config?.PlatformName ?? "";
            var configuration = string.IsNullOrEmpty(platform) ? configName : configName + "|" + platform;
            IVsBuildPropertyStorage? storage = null;
            var solutionPath = "";
            if (solution != null)
            {
                if (solution.GetProjectOfUniqueName(project.UniqueName, out var hierarchy) >= 0)
                    storage = hierarchy as IVsBuildPropertyStorage;
                solution.GetSolutionInfo(out _, out solutionPath, out _);
            }

            string Read(string name)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (storage != null && storage.GetPropertyValue(name, configuration, (uint)_PersistStorageType.PST_PROJECT_FILE, out var value) >= 0
                    && !string.IsNullOrWhiteSpace(value))
                    return value;
                return ReadProperty(config?.Properties, name) ?? ReadProperty(project.Properties, name) ?? "";
            }

            var framework = Read("TargetFramework");
            var ambiguousFramework = string.IsNullOrWhiteSpace(framework) && Read("TargetFrameworks").Contains(";");
            return new OpenDocumentPayload
            {
                ProjectPath = project.FullName,
                ProjectName = project.Name,
                TargetFramework = framework,
                ProjectContext = new ProjectContextPayload
                {
                    SolutionPath = solutionPath ?? "",
                    AssemblyName = Read("AssemblyName"),
                    RootNamespace = Read("RootNamespace"),
                    Configuration = configName,
                    Platform = platform,
                    OutputPath = ambiguousFramework ? "" : Read("OutputPath"),
                    TargetPath = ambiguousFramework ? "" : Read("TargetPath"),
                    AssetsFile = Read("ProjectAssetsFile")
                }
            };
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
        {
            // Loose files and unloaded/non-MSBuild projects can still be edited as AXAML.
            return null;
        }
    }

    private static string? ReadProperty(Properties? properties, string name)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try { return properties?.Item(name)?.Value as string; }
        catch (Exception error) when (error is ArgumentException or COMException) { return null; }
    }
}
