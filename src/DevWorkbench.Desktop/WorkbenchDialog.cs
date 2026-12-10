using System.Windows;

namespace DevWorkbench.Desktop;

internal class WorkbenchDialog : Window
{
    internal WorkbenchDialog()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(UiText.Language);
        SetResourceReference(BackgroundProperty, "WorkbenchEditor");
        SetResourceReference(ForegroundProperty, "WorkbenchText");
        FontSize = 13;
        UseLayoutRounding = true;
    }
}
