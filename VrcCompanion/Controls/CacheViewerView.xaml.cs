using System.Windows.Controls;

namespace VrcCompanion.Controls;

/// <summary>
/// The cache viewer's page. Its DataContext is the section's
/// <see cref="ViewModels.CacheViewerViewModel"/>; the cards, the pager and the folder buttons
/// are all bound, so the code behind only has to exist.
/// </summary>
public partial class CacheViewerView : UserControl
{
    public CacheViewerView()
    {
        InitializeComponent();
    }
}
