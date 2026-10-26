using System.Collections.Specialized;
using System.Windows.Controls;
using CellCounting.ViewModels;

namespace CellCounting.Views;

public partial class TrainingView : UserControl
{
    public TrainingView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TrainingViewModel o) o.Log.CollectionChanged -= OnLogChanged;
            if (e.NewValue is TrainingViewModel n) n.Log.CollectionChanged += OnLogChanged;
        };
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && LogBox.Items.Count > 0)
            LogBox.ScrollIntoView(LogBox.Items[^1]);
    }
}
