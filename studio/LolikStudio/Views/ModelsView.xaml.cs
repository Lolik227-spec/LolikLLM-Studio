using System.Windows;
using System.Windows.Controls;

namespace LolikStudio.Views;

public partial class ModelsView : UserControl
{
    private const double WideThreshold = 900;

    public ModelsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);
    }

    /// <summary>
    /// Wide: table + 320 px inspector rail. Narrow: the rail is stacked below the table
    /// instead of disappearing, so storage/runtime access is never lost.
    /// </summary>
    private void ApplyLayout(double width)
    {
        var wide = width >= WideThreshold;
        BodyGrid.ColumnDefinitions[1].Width = wide ? new GridLength(20) : new GridLength(0);
        BodyGrid.ColumnDefinitions[2].Width = wide ? new GridLength(320) : new GridLength(0);

        if (wide)
        {
            Grid.SetRow(RailColumn, 0);
            Grid.SetColumn(RailColumn, 2);
            RailColumn.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(RailColumn, 1);
            Grid.SetColumn(RailColumn, 0);
            RailColumn.Margin = new Thickness(0, 16, 0, 0);
        }
    }
}
