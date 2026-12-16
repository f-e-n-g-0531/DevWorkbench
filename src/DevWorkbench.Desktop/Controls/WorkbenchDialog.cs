using System.Windows;

namespace DevWorkbench.Desktop;

internal class WorkbenchDialog : Window
{
    internal WorkbenchDialog()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(UiText.Language);
        SetResourceReference(BackgroundProperty, "WorkbenchEditor");
        SetResourceReference(ForegroundProperty, "WorkbenchText");
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
    }
}
