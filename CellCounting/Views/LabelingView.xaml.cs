using System.Windows;
using System.Windows.Controls;

namespace CellCounting.Views;

public partial class LabelingView : UserControl
{
    public LabelingView() { InitializeComponent(); }

    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.FitToView();
}
