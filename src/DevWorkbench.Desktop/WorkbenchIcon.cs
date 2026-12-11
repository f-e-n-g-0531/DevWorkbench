using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

public sealed class WorkbenchIcon : Control
{
    public static readonly DependencyProperty DataProperty =
        DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(WorkbenchIcon));

    public Geometry? Data
    {
        get => (Geometry?)GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }
}
