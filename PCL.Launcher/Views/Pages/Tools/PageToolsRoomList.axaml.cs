// SPDX-License-Identifier: Apache-2.0

using Avalonia.Controls;
using Avalonia.Input;
using PCL.Navigation;
using PCL.UI.Controls;

namespace PCL.Views.Pages.Tools;

public partial class PageToolsRoomList : MyPageRight
{
    public PageToolsRoomList()
    {
        InitializeComponent();
        PanScroll = PanBack;
        DataContext = ViewModel;
    }

    public PageToolsRoomListViewModel ViewModel { get; } = new();

    public override void OnNavigatedTo(PageParameter? parameter)
    {
        base.OnNavigatedTo(parameter);
        _ = ViewModel.RefreshAsync();
    }

    private void OnRoomSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ViewModel.IsListVisible)
        {
            return;
        }

        if (RoomList.SelectedItem is RoomListItem room)
        {
            ViewModel.SelectedRoom = room;
        }
    }

    private void OnRoomTapped(object? sender, TappedEventArgs e)
    {
        if (GetRoom(e.Source) is not { } room)
        {
            return;
        }

        e.Handled = true;
        _ = ViewModel.JoinAsync(room);
    }

    private void OnRoomContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (GetRoom(e.Source) is not { } room)
        {
            return;
        }

        e.Handled = true;
        ViewModel.ShowRoomInfo(room);
    }

    private static RoomListItem? GetRoom(object? source)
    {
        if (source is Control control)
        {
            for (Control? current = control; current is not null; current = current.Parent as Control)
            {
                if (current.DataContext is RoomListItem room)
                {
                    return room;
                }
            }
        }

        return null;
    }
}
