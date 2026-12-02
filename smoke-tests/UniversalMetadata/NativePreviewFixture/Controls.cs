using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using System;
using System.Threading;

namespace Fixture.NativePreview;

public partial class CustomerCard : UserControl
{
    public CustomerCard()
    {
        AvaloniaXamlLoader.Load(this);
#if PREVIEW_REBUILD
        Content = new Border { Background = Brushes.RoyalBlue, Child = new TextBlock { Text = "Rebuilt card" } };
#endif
    }
}

public sealed class AccountBadge : TemplatedControl
{
    public static readonly StyledProperty<string> LabelProperty = AvaloniaProperty.Register<AccountBadge, string>(nameof(Label), "Account");
    public string Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    public AccountBadge()
    {
        Theme = new ControlTheme(typeof(AccountBadge));
        Theme.Setters.Add(new Setter(TemplateProperty, new FuncControlTemplate<AccountBadge>((_, _) =>
        {
            var text = new TextBlock();
            text.Bind(TextBlock.TextProperty, new TemplateBinding(LabelProperty), BindingPriority.Template);
            return new Border { Background = Brushes.Coral, Child = text };
        })));
    }
}

public sealed class ThrowingCard : UserControl
{
    public ThrowingCard() => throw new InvalidOperationException("Fixture constructor failed");
}

public sealed class HangingCard : UserControl
{
    public HangingCard() => Thread.Sleep(Timeout.Infinite);
}

public sealed class ExitingCard : UserControl
{
    public ExitingCard() => Environment.Exit(37);
}

public sealed class NeedsLibraryCard : UserControl
{
    public NeedsLibraryCard() => Content = new Fixture.Shared.LibraryButton();
}
