using Avalonia.Controls;

namespace Layeron.App.Views;

/// <summary>
/// Host for <see cref="ViewModels.MaskToolsViewModel"/>. The panel is pure binding: every
/// operation, its progress staging and the layer it publishes live in the view model.
/// </summary>
public partial class MaskToolsView : UserControl
{
    public MaskToolsView()
    {
        InitializeComponent();
    }
}
