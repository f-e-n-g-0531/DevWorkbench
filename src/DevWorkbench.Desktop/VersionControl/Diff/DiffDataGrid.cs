using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public sealed class DiffDataGrid : DataGrid
{
    internal void SelectRowRange(int first, int last)
    {
        UnselectAll();
        BeginUpdateSelectedItems();
        try
        {
            for (var index = first; index <= last; index++)
                SelectedItems.Add(Items[index]);
        }
        finally
        {
            EndUpdateSelectedItems();
        }
    }
}
