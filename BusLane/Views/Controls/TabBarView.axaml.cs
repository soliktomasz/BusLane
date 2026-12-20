namespace BusLane.Views.Controls;

using BusLane.ViewModels;
using BusLane.ViewModels.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

/// <summary>Connection tab selection, scrolling and pointer gestures.</summary>
public partial class TabBarView : UserControl
{
    private ConnectionTabViewModel? _pressedTab;
    private double _pressX;
    private int _dropIndex;

    public TabBarView()
    {
        InitializeComponent();
        // Observe presses before the radio button takes pointer capture.
        TabList.AddHandler(PointerPressedEvent, OnTabPressed, RoutingStrategies.Tunnel);
        TabList.AddHandler(PointerMovedEvent, OnTabMoved, RoutingStrategies.Tunnel);
        TabList.AddHandler(PointerReleasedEvent, OnTabReleased, RoutingStrategies.Tunnel);
        TabList.PointerCaptureLost += (_, _) => EndDrag();
    }

    private void TabRadioButton_Checked(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, DataContext: ConnectionTabViewModel tab } button &&
            DataContext is MainWindowViewModel vm)
        {
            if (vm.ActiveTab != tab)
                vm.SwitchToTab(tab.TabId);

            Dispatcher.UIThread.Post(() =>
            {
                if (button.IsChecked == true) button.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnTabScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // Count the space the dropdown would release so it can disappear again on resize.
        var available = TabScroll.Viewport.Width + OverflowButton.DesiredSize.Width;
        OverflowButton.IsVisible = TabScroll.Extent.Width > available;
        if (e.ViewportDelta.X != 0 && DataContext is MainWindowViewModel { ActiveTab: { } active })
            TabList.ContainerFromItem(active)?.BringIntoView();
    }

    private void ShowOpenTabs(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var menu = new MenuFlyout();
        foreach (var tab in vm.ConnectionTabs)
        {
            var item = new MenuItem
            {
                Header = tab.TabDescription,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = tab.IsActive
            };
            item.Click += (_, _) =>
            {
                vm.SwitchToTab(tab.TabId);
                TabList.ContainerFromItem(tab)?.BringIntoView();
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(OverflowButton);
    }

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source ||
            source.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault() is not RadioButton
                { DataContext: ConnectionTabViewModel tab } || DataContext is not MainWindowViewModel vm)
            return;

        var point = e.GetCurrentPoint(TabList);
        if (point.Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed)
        {
            vm.CloseTabCommand.Execute(tab.TabId);
            e.Handled = true;
        }
        else if (point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
        {
            _pressedTab = tab;
            _pressX = point.Position.X;
        }
    }

    private void OnTabMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedTab == null || !e.GetCurrentPoint(TabList).Properties.IsLeftButtonPressed) return;

        var x = e.GetPosition(TabList).X;
        if (!DropMarker.IsVisible && Math.Abs(x - _pressX) < 5) return;

        e.Pointer.Capture(TabList);
        var index = 0;
        var marker = 0d;
        foreach (var container in TabList.GetRealizedContainers())
        {
            var bounds = container.Bounds;
            if (x < bounds.Center.X) break;
            marker = bounds.Right;
            if (container.DataContext != _pressedTab) index++;
        }
        _dropIndex = index;
        DropMarker.RenderTransform = new TranslateTransform(Math.Max(0, marker - DropMarker.Width), 0);
        DropMarker.IsVisible = true;
        e.Handled = true;
    }

    private void OnTabReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DropMarker.IsVisible && _pressedTab != null && DataContext is MainWindowViewModel vm)
        {
            if (new Rect(TabScroll.Bounds.Size).Contains(e.GetPosition(TabScroll)))
                vm.Tabs.MoveTab(_pressedTab, _dropIndex);
            e.Pointer.Capture(null);
            e.Handled = true;
        }
        EndDrag();
    }

    private void EndDrag()
    {
        _pressedTab = null;
        DropMarker.IsVisible = false;
    }
}
