using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LolikStudio.ViewModels;

namespace LolikStudio.Views;

public partial class LabView : UserControl
{
    public LabView() => InitializeComponent();

    private void ProfileRow_OnClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProfileItemViewModel profile } &&
            DataContext is LabViewModel vm)
        {
            vm.SelectedProfile = profile;
        }
    }
}
