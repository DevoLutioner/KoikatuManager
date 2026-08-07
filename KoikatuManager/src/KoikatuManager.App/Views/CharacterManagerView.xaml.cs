using System.Windows.Controls;
using KoikatuManager.App.ViewModels;

namespace KoikatuManager.App.Views;

public partial class CharacterManagerView : System.Windows.Controls.UserControl
{
    public CharacterManagerView() => InitializeComponent();

    private void FolderTree_OnSelectedItemChanged(
        object sender,
        System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not CharacterManagerViewModel viewModel ||
            e.NewValue is not ResourceFolderItemViewModel folder)
        {
            return;
        }

        viewModel.SelectedFolder = folder;
        if (viewModel.RefreshCommand.CanExecute(null))
        {
            viewModel.RefreshCommand.Execute(null);
        }
    }
}
