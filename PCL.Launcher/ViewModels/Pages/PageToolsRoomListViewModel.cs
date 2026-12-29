// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Core.App.Localization;
using PCL.Core.Platform;
using PCL.Core.ViewModel;

namespace PCL;

public enum LobbyViewMode
{
    List,
    Info,
    Joined
}

/// <summary>服务器大厅页：列表、房间信息、加入后的房间详情。</summary>
public partial class PageToolsRoomListViewModel : ViewModelBase
{
    private const string DefaultRoomListApi = "http://127.0.0.1:8787";
    private const string DefaultHelperApi = "http://127.0.0.1:8788";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private RoomListItem _selectedRoom = new();

    public ObservableCollection<RoomListItem> Rooms { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Status { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string JoinStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string JoinAddress { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MembersText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial LobbyViewMode ViewMode { get; set; } = LobbyViewMode.List;

    public RoomListItem SelectedRoom
    {
        get => _selectedRoom;
        set
        {
            var next = value ?? new RoomListItem();
            if (!SetProperty(ref _selectedRoom, next))
            {
                return;
            }

            OnSelectedRoomChanged(next);
        }
    }

    public bool IsListVisible => ViewMode == LobbyViewMode.List;

    public bool IsInfoVisible => ViewMode == LobbyViewMode.Info;

    public bool IsJoinedVisible => ViewMode == LobbyViewMode.Joined;

    public PageToolsRoomListViewModel()
    {
        Status = Lang.Text("Tools.RoomList.Loading");
        SelectedRoom = new RoomListItem();
        JoinStatus = Lang.Text("Tools.RoomList.NoSelection");
        MembersText = "—";
        JoinAddress = "—";
    }

    private static string RoomListApi =>
        Environment.GetEnvironmentVariable("MC_ROOM_LIST_API") ?? DefaultRoomListApi;

    private static string HelperApi =>
        Environment.GetEnvironmentVariable("MC_ROOM_HELPER_API") ?? DefaultHelperApi;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        await LoadRoomsAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task SearchAsync()
    {
        await LoadRoomsAsync().ConfigureAwait(true);
    }

    private async Task LoadRoomsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        State = AsyncState.Loading;
        Status = Lang.Text("Tools.RoomList.Loading");

        try
        {
            var query = Query.Trim();
            var url = $"{RoomListApi.TrimEnd('/')}/api/rooms?limit=100";
            if (!string.IsNullOrEmpty(query))
            {
                url += $"&q={Uri.EscapeDataString(query)}";
            }

            using var response = await Http.GetAsync(url).ConfigureAwait(true);
            if (!response.IsSuccessStatusCode)
            {
                Status = Lang.Text("Tools.RoomList.Offline", $"HTTP {(int)response.StatusCode}");
                return;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            using var document = JsonDocument.Parse(json);
            var items = document.RootElement.TryGetProperty("items", out var itemsElement)
                ? itemsElement
                : default;

            Rooms.Clear();
            if (items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    Rooms.Add(RoomListItem.FromJson(item));
                }
            }

            SelectedRoom = Rooms.Count > 0 ? Rooms[0] : new RoomListItem();
            Status = Rooms.Count == 0
                ? Lang.Text("Tools.RoomList.Empty")
                : Lang.Text("Tools.RoomList.Count", Rooms.Count);
        }
        catch (Exception ex)
        {
            Status = Lang.Text("Tools.RoomList.Offline", ex.Message);
        }
        finally
        {
            State = AsyncState.Ready;
        }
    }

    public void ShowRoomInfo(RoomListItem room)
    {
        SelectedRoom = room;
        JoinStatus = string.Empty;
        ViewMode = LobbyViewMode.Info;
    }

    [RelayCommand]
    public void BackToList()
    {
        JoinStatus = string.Empty;
        ViewMode = LobbyViewMode.List;
    }

    [RelayCommand]
    public void Leave()
    {
        JoinStatus = string.Empty;
        ViewMode = LobbyViewMode.List;
    }

    [RelayCommand]
    public async Task JoinAsync(RoomListItem room)
    {
        SelectedRoom = room;
        MembersText = room.MembersText;
        JoinAddress = room.AddressText;
        JoinStatus = Lang.Text("Tools.RoomList.Joining");
        ViewMode = LobbyViewMode.Joined;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await Http.PostAsJsonAsync(
                    $"{HelperApi.TrimEnd('/')}/api/join",
                    new { roomId = room.Id },
                    timeout.Token)
                .ConfigureAwait(true);

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                var address = ReadString(root, "address");
                var members = ReadMembers(root);
                if (!string.IsNullOrWhiteSpace(address))
                {
                    JoinAddress = address;
                }

                if (members.Count > 0)
                {
                    MembersText = string.Join(" · ", members);
                }

                var tunnel = root.TryGetProperty("tunnel", out var tunnelElement)
                             && tunnelElement.ValueKind == JsonValueKind.True;
                JoinStatus = tunnel
                    ? Lang.Text("Tools.RoomList.Joined")
                    : Lang.Text("Tools.RoomList.JoinedNoTunnel");
                return;
            }

            JoinStatus = Lang.Text("Tools.RoomList.JoinedNotConnected");
        }
        catch (Exception)
        {
            JoinStatus = Lang.Text("Tools.RoomList.JoinedNotConnected");
        }
    }

    [RelayCommand]
    public async Task CopyAddressAsync()
    {
        var address = JoinAddress;
        if (string.IsNullOrWhiteSpace(address) || address == "—")
        {
            address = SelectedRoom.Address;
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            JoinStatus = Lang.Text("Tools.RoomList.NoAddress");
            return;
        }

        var clipboard = ApplicationRuntime.GetService<IClipboardService>();
        if (clipboard is null)
        {
            JoinStatus = Lang.Text("Tools.RoomList.JoinNotReady", address);
            return;
        }

        await clipboard.SetTextAsync(address).ConfigureAwait(true);
        JoinStatus = Lang.Text("Tools.RoomList.Copied", address);
    }

    partial void OnViewModeChanged(LobbyViewMode value)
    {
        OnPropertyChanged(nameof(IsListVisible));
        OnPropertyChanged(nameof(IsInfoVisible));
        OnPropertyChanged(nameof(IsJoinedVisible));
    }

    private void OnSelectedRoomChanged(RoomListItem value)
    {
        JoinStatus = string.IsNullOrEmpty(value.Id)
            ? Lang.Text("Tools.RoomList.NoSelection")
            : string.Empty;
        MembersText = value.MembersText;
        JoinAddress = value.AddressText;
    }

    private static string ReadString(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static List<string> ReadMembers(JsonElement item)
    {
        var result = new List<string>();
        if (!item.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var member in members.EnumerateArray())
        {
            if (member.ValueKind == JsonValueKind.String)
            {
                var name = member.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }
            else if (member.ValueKind == JsonValueKind.Object)
            {
                var name = ReadString(member, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }
        }

        return result;
    }
}

/// <summary>服务器大厅中的一条房间摘要。</summary>
public sealed class RoomListItem
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Host { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Modpack { get; init; } = string.Empty;

    public int Players { get; init; }

    public int MaxPlayers { get; init; }

    public string Description { get; init; } = string.Empty;

    public string Tags { get; init; } = string.Empty;

    public string Address { get; init; } = string.Empty;

    public string JoinCode { get; init; } = string.Empty;

    public IReadOnlyList<string> Members { get; init; } = [];

    public string Summary => string.Join(
        " · ",
        new[] { Version, Modpack, Host }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public string VersionText => string.IsNullOrWhiteSpace(Version) ? "—" : Version;

    public string ModpackText => string.IsNullOrWhiteSpace(Modpack) ? "—" : Modpack;

    public string HostText => string.IsNullOrWhiteSpace(Host) ? "—" : Host;

    public string PlayersText => MaxPlayers > 0
        ? Lang.Text("Tools.RoomList.Players", Players, MaxPlayers)
        : Lang.Text("Tools.RoomList.PlayersSingle", Players);

    public string PlayersShort => MaxPlayers > 0 ? $"{Players}/{MaxPlayers}" : $"{Players}";

    public string StateText => Lang.Text("Tools.RoomList.StateOpen");

    public string DescriptionText => string.IsNullOrWhiteSpace(Description) ? "—" : Description;

    public string TagsText => string.IsNullOrWhiteSpace(Tags) ? "—" : Tags;

    public string AddressText => !string.IsNullOrWhiteSpace(Address)
        ? Address
        : string.IsNullOrWhiteSpace(JoinCode)
            ? "—"
            : Lang.Text("Tools.RoomList.InviteCode", JoinCode);

    public string MembersText => Members.Count > 0 ? string.Join(" · ", Members) : "—";

    public static RoomListItem FromJson(JsonElement item)
    {
        var tags = string.Empty;
        if (item.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
        {
            tags = string.Join(
                " · ",
                tagsElement.EnumerateArray()
                    .Select(value => value.GetString())
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        var host = ReadString(item, "host");
        var members = ReadMembers(item);
        if (members.Count == 0 && !string.IsNullOrWhiteSpace(host))
        {
            members.Add(host);
        }

        return new RoomListItem
        {
            Id = ReadString(item, "id"),
            Name = ReadString(item, "name", Lang.Text("Tools.RoomList.Unnamed")),
            Host = host,
            Version = ReadString(item, "version"),
            Modpack = ReadString(item, "modpack"),
            Players = ReadInt(item, "players"),
            MaxPlayers = ReadInt(item, "maxPlayers"),
            Description = ReadString(item, "description"),
            Tags = tags,
            Address = ReadString(item, "address"),
            JoinCode = ReadString(item, "joinCode"),
            Members = members
        };
    }

    private static string ReadString(JsonElement item, string name, string fallback = "")
    {
        return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
    }

    private static int ReadInt(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : 0;
    }

    private static List<string> ReadMembers(JsonElement item)
    {
        var result = new List<string>();
        if (!item.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var member in members.EnumerateArray())
        {
            if (member.ValueKind == JsonValueKind.String)
            {
                var name = member.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }
            else if (member.ValueKind == JsonValueKind.Object)
            {
                var name = ReadString(member, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }
        }

        return result;
    }
}
