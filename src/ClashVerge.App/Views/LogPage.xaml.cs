using System.Collections.Specialized;
using System.Windows.Controls;

namespace ClashVerge.App.Views;

public partial class LogPage : UserControl
{
    private INotifyCollectionChanged? _observed;

    public LogPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Detach();
    }

    private void OnDataContextChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e)
    {
        Detach();

        if (LogList.ItemsSource is INotifyCollectionChanged collection)
        {
            _observed = collection;
            collection.CollectionChanged += OnLogsChanged;
        }
    }

    private void Detach()
    {
        if (_observed is not null)
        {
            _observed.CollectionChanged -= OnLogsChanged;
            _observed = null;
        }
    }

    /// <summary>新日志到达时滚到底，勾掉「自动滚动」则不动，方便用户往回翻。</summary>
    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || AutoScroll.IsChecked != true)
        {
            return;
        }

        if (LogList.Items.Count > 0)
        {
            LogList.ScrollIntoView(LogList.Items[^1]);
        }
    }
}
