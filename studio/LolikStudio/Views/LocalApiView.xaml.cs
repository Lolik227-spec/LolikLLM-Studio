using System.Windows;
using System.Windows.Controls;

namespace LolikStudio.Views;

public partial class LocalApiView : UserControl
{
    private const double WideThreshold = 900;

    public LocalApiView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);
    }

    /// <summary>1 : 1.15 columns on wide windows; stacked (server first) on narrow ones.</summary>
    private void ApplyLayout(double width)
    {
        var wide = width >= WideThreshold;
        ApiBody.ColumnDefinitions[1].Width = wide ? new GridLength(14) : new GridLength(0);
        ApiBody.ColumnDefinitions[2].Width = wide ? new GridLength(1.15, GridUnitType.Star) : new GridLength(0);

        if (wide)
        {
            Grid.SetRow(ApiRight, 0);
            Grid.SetColumn(ApiRight, 2);
            ApiRight.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(ApiRight, 1);
            Grid.SetColumn(ApiRight, 0);
            ApiRight.Margin = new Thickness(0, 16, 0, 0);
        }
    }
}
