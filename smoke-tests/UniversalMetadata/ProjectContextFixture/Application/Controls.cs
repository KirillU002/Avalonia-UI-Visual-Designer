using System;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Fixture.Shared;

public class CustomerCard : UserControl
{
    static CustomerCard() => throw new InvalidOperationException("The designer must never run this initializer.");
    public string CustomerName { get; set; }
}

public class CustomButton : LibraryButton { }
public class CustomPanel : Panel { }
public class CustomTemplatedControl : TemplatedControl { }
public class CustomWindow : Window { }
public class Twin : Control { }
public abstract class AbstractControl : Control { }
public class GenericControl<T> : Control { }
public class ViewModel { }
internal class InternalControl : Control { }

public class NeedsArguments : Control
{
    public NeedsArguments(int required) { }
}
