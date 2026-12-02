using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using System;

namespace Fixture.FunctionalParity;

public sealed partial class ResourceCard : UserControl
{
    public ResourceCard() => AvaloniaXamlLoader.Load(this);
}

public sealed class StyledCard : UserControl
{
    public static readonly StyledProperty<Color> FillProperty =
        AvaloniaProperty.Register<StyledCard, Color>(nameof(Fill), Colors.Pink);

    public Color Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    private readonly Border _border = new()
    {
        Child = new TextBlock { Text = "Styled property" }
    };

    static StyledCard() => FillProperty.Changed.AddClassHandler<StyledCard>((card, _) => card.UpdateBrush());
    public StyledCard() { Content = _border; UpdateBrush(); }
    private void UpdateBrush() => _border.Background = new SolidColorBrush(Fill);
}

public sealed class NativeTextBox : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);
    public NativeTextBox() => Text = "Preview text";
}

public sealed class NativeContent : ContentControl
{
    protected override Type StyleKeyOverride => typeof(ContentControl);
    public NativeContent() => Content = new TextBlock { Text = "Preview content" };
}

public sealed class NativePanel : StackPanel
{
    public NativePanel()
    {
        Background = Brushes.CadetBlue;
        Children.Add(new TextBlock { Text = "Panel child" });
    }
}
