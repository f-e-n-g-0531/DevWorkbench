using System.Windows;

namespace DevWorkbench.Desktop;

internal class WorkbenchDialog : Window
{
    internal WorkbenchDialog()
    {
        SetResourceReference(BackgroundProperty, "WorkbenchEditor");
        SetResourceReference(ForegroundProperty, "WorkbenchText");
        FontSize = 13;
        UseLayoutRounding = true;
    }
}
