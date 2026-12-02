using Avalonia;
using Avalonia.Controls;
using Avalonia.Metadata;

[assembly: XmlnsDefinition("urn:phase7b:library", "Fixture.Shared")]

namespace Fixture.Shared;

public class LibraryButton : Button
{
    public static readonly StyledProperty<string> DisplayTextProperty =
        AvaloniaProperty.Register<LibraryButton, string>(nameof(DisplayText), "");

    public string DisplayText
    {
        get => GetValue(DisplayTextProperty);
        set => SetValue(DisplayTextProperty, value);
    }
}

public class Twin : Control { }
