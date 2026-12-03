namespace FormDesigner.Models;

public class ToolboxItem
{
    public string Title { get; set; } = "";

    public string Type { get; set; } = "";
    public string? TypeLabel { get; set; }
    public bool ProjectInsertionAvailable { get; set; }
    public string DisplayType => TypeLabel ?? Type;

    public string Category { get; set; } = "General";

    public string Description { get; set; } = "";

    public string ProviderId { get; set; } = "";

    public string ProviderBadge { get; set; } = "";
    public string? InsertionRestriction { get; set; }
    public string OperationHint => Type == "GridSplitter"
        ? Description + "\nAXAML · " + DesignerSystem.AxamlRoundTrip.AxamlStructuralPolicy.GridSplitterPlacementHint
        : (ProjectInsertionAvailable || DesignerSystem.AxamlRoundTrip.AxamlStructuralPolicy.CanInsertToolboxItem(Type))
        ? Description + "\nAXAML · вставка в поддерживаемый контейнер."
        : Description + "\nAXAML · " + (InsertionRestriction ?? "вставка этого компонента пока недоступна.");
    public string Icon => Type switch
    {
        "ReversibleStackPanel"=>"⇅", "LayoutTransformControl"=>"⤢", "TransitioningContentControl"=>"↝",
        "SelectableTextBlock"=>"I↔", "PathIcon"=>"◇", "Arc"=>"◜", "Sector"=>"◔",
        "ContentControl"=>"Cc", "ItemsControl"=>"Ic", "Carousel"=>"↔", "TabStrip"=>"▤",
        "ScrollBar" => "↕", "GridSplitter" => "⋮", "Rectangle" => "▭", "Ellipse" => "○",
        "Viewbox"=>"⤢", "UniformGrid"=>"▦", "Expander"=>"⌄", "ScrollViewer"=>"↕", "Line"=>"╱", "Polygon"=>"△", "Polyline"=>"⌁", "Path"=>"∿",
        "HyperlinkButton" => "↗", "RepeatButton" => "↻", "Label"=>"Lb", "AccessText"=>"_A", "ToggleButton"=>"☑", "CalendarDatePicker"=>"▦", "MaskedTextBox"=>"#_", "ButtonSpinner"=>"↕", _ => ProviderBadge
    };
}
