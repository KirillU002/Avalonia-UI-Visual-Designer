namespace FormDesigner.DesignerSystem.AxamlRoundTrip;

// Keep an unreadable declaration by name so that looking up inherited members
// cannot expose a hidden property from the base class.
internal sealed record AxamlRowProperty(string Name, string TypeName, string AssemblyName, bool CanWrite,
    string? ItemTypeName = null, string? ItemAssemblyName = null)
{
    internal bool CanRead => TypeName.Length != 0;
}
