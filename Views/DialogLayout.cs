using Avalonia.Controls;
using System.Linq;

namespace FormDesigner.Views;

internal static class DialogLayout
{
    // On shrink, the grid around a scrolling page can still arrange its rows
    // using the previous viewport. Remeasure only when a row actually overflows.
    internal static void RemeasureOverflowOnShrink(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid &&
            (e.NewSize.Width < e.PreviousSize.Width || e.NewSize.Height < e.PreviousSize.Height) &&
            grid.Children.Any(child => child.Bounds.Right > e.NewSize.Width || child.Bounds.Bottom > e.NewSize.Height))
            grid.InvalidateMeasure();
    }
}
