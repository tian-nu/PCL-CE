// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.IO.Net;
using PCL.Core.IO.Net.SocketForward;
using PCL.Core.Link.Lobby;
using PCL.Core.Link.Scaffolding;
using PCL.Core.Link.Scaffolding.Client.Models;
using PCL.Core.Link.Scaffolding.Client.Requests;
using PCL.Core.Link.Scaffolding.EasyTier;
using PCL.Core.Logging;

namespace PCL.Core.Link.Room;

/// <summary>房间会话相关错误，带可供本地 HTTP 接口使用的状态码。</summary>
public sealed class RoomSessionException : Exception
{
    public int StatusCode { get; }

    public RoomSessionException(string message, int statusCode = 500) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>加入房间的结果。</summary>
public sealed record RoomJoinResult(
    bool Joined,
    bool Tunnel,
    string Kind,
    string Address,
    IReadOnlyList<string> Members,
    bool Lan);

/// <summary>创建房间后的结果。</summary>
public sealed record RoomHostResult(string RoomId, string JoinCode, string Address, string Kind, string Name);

/// <summary>当前房间会话的快照。</summary>
public sealed record RoomSessionStatus(
    bool Active,
    bool Tunnel,
    string Kind,
    string RoomId,
    string Address,
    IReadOnlyList<string> Members);

/// <summary>PCL 联机房的创建参数。</summary>
public sealed class PclRoomCreationOptions
{
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Modpack { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Tags { get; init; } = string.Empty;
    public string Visibility { get; init; } = "public";
    public int Port { get; init; }
    public int MaxPlayers { get; init; } = 8;
}

/// <summary>
/// 房间会话的唯一入口：负责创建 PCL 联机房、加入 PCL 联机房或脚本服务器房，以及离开时清理资源。
/// </summary>
public static class RoomSessionManager
{
    private const string DefaultRoomListApi = "http://127.0.0.1:8787";
    private const string HostVirtualIp = "10.114.51.41";

    private static readonly SemaphoreSlim _Gate = new(1, 1);
    private static RoomSession? _session;

    public static string RoomListApi
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("MC_ROOM_LIST_API");
            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = Config.Link.RoomListApi;
            }

            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = DefaultRoomListApi;
            }

            return configured.Trim().TrimEnd('/');
        }
    }

    public static bool IsActive => _session is not null;

    /// <summary>返回默认的玩家名：优先使用联机配置中的用户名，其次系统用户名。</summary>
    public static string GetDefaultPlayerName()
    {
        var name = Config.Link.Username;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Environment.UserName;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "PCLPlayer";
        }

        name = name.Trim();
        return name.Length > 32 ? name[..32] : name;
    }

    /// <summary>返回额外的 EasyTier 对等节点（来自 MC_ROOM_RELAY 与联机自定义节点配置）。</summary>
    public static IReadOnlyList<string> GetRelayPeers()
    {
        var result = new List<string>();

        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            foreach (var part in value.Split(
                         [';', ',', ' ', '\n', '\r', '\t'],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var peer = part.Trim();
                if (peer.Contains("://", StringComparison.Ordinal)
                    && !result.Contains(peer, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(peer);
                }
            }
        }

        Add(Environment.GetEnvironmentVariable("MC_ROOM_RELAY"));
        Add(Config.Link.CustomRelayServer);
        return result;
    }

    public static RoomSessionStatus GetStatus()
    {
        var session = _session;
        if (session is null)
        {
            return new RoomSessionStatus(false, false, string.Empty, string.Empty, string.Empty, []);
        }

        List<string> members;
        lock (session.Members)
        {
            members = [.. session.Members];
        }

        return new RoomSessionStatus(true, true, session.Kind, session.RoomId, session.Address, members);
    }

    /// <summary>创建 PCL 联机房并登记到房间目录。</summary>
    public static async Task<RoomHostResult> CreatePclRoomAsync(
        PclRoomCreationOptions options,
        CancellationToken ct = default)
    {
        if (options.Port is < 1 or > 65535)
        {
            throw new RoomSessionException("端口必须在 1–65535 之间", 400);
        }

        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new RoomSessionException("房间名称不能为空", 400);
        }

        if (string.IsNullOrWhiteSpace(options.Version))
        {
            throw new RoomSessionException("游戏版本不能为空", 400);
        }

        await _Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is not null)
            {
                await _LeaveCoreAsync().ConfigureAwait(false);
            }

            if (LobbyService.CurrentState is LobbyState.Connected or LobbyState.Creating or LobbyState.Joining)
            {
                throw new RoomSessionException("请先退出联机大厅中的房间", 409);
            }

            var installed = await EasyTierInstaller.EnsureInstalledAsync(ct).ConfigureAwait(false);
            if (!installed)
            {
                throw new RoomSessionException("EasyTier 安装失败", 500);
            }

            var playerName = GetDefaultPlayerName();
            var entity = ScaffoldingFactory.CreateServer(
                options.Port,
                playerName,
                allowRelay: true,
                extraPeers: GetRelayPeers());
            try
            {
                entity.Server.Start();

                var code = entity.EasyTier.Lobby.FullCode;
                var address = $"{HostVirtualIp}:{options.Port}";
                var registration = new RoomDirectoryRegistration(
                    options.Name.Trim(),
                    playerName,
                    options.Version.Trim(),
                    options.Modpack?.Trim() ?? string.Empty,
                    address,
                    options.Port,
                    1,
                    Math.Max(1, options.MaxPlayers),
                    options.Description?.Trim() ?? string.Empty,
                    ParseTags(options.Tags),
                    code,
                    string.IsNullOrWhiteSpace(options.Visibility) ? "public" : options.Visibility,
                    "pcl");
                var created = await RoomDirectoryClient
                    .CreateRoomAsync(RoomListApi, registration)
                    .ConfigureAwait(false);

                var session = new RoomSession
                {
                    RoomId = created.RoomId,
                    Kind = "pcl",
                    Address = address,
                    DirectoryApi = RoomListApi,
                    HostToken = created.HostToken,
                    Lan = false,
                    Members = [playerName],
                    PclServer = entity,
                    EasyTier = entity.EasyTier
                };
                session.HeartbeatCts = new CancellationTokenSource();
                session.HeartbeatTask = _HeartbeatLoopAsync(
                    session,
                    Math.Clamp(created.HeartbeatIntervalMs, 5000, 60000),
                    session.HeartbeatCts.Token);
                entity.Server.PlayerProfilePing += profiles => _OnServerPlayerPing(session, profiles);
                _session = session;

                return new RoomHostResult(created.RoomId, code, address, "pcl", options.Name.Trim());
            }
            catch
            {
                await _StopServerEntityAsync(entity).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _Gate.Release();
        }
    }

    /// <summary>加入一个房间：按房间类型分派到 PCL 联机房或脚本服务器房。</summary>
    public static async Task<RoomJoinResult> JoinAsync(
        string roomId,
        string? username = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(roomId))
        {
            throw new RoomSessionException("roomId 不能为空", 400);
        }

        await _Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is not null)
            {
                await _LeaveCoreAsync().ConfigureAwait(false);
            }

            var room = await RoomDirectoryClient
                .GetRoomAsync(RoomListApi, roomId)
                .ConfigureAwait(false);
            if (room is null)
            {
                throw new RoomSessionException("房间不存在或已过期", 404);
            }

            if (string.IsNullOrWhiteSpace(room.JoinCode))
            {
                return new RoomJoinResult(
                    true,
                    false,
                    room.Kind,
                    room.Address,
                    [room.Host],
                    false);
            }

            if (!LobbyCodeGenerator.TryParse(room.JoinCode, out var lobbyInfo))
            {
                throw new RoomSessionException("房间码无效", 400);
            }

            var installed = await EasyTierInstaller.EnsureInstalledAsync(ct).ConfigureAwait(false);
            if (!installed)
            {
                throw new RoomSessionException("EasyTier 安装失败", 500);
            }

            var playerName = string.IsNullOrWhiteSpace(username) ? GetDefaultPlayerName() : username.Trim();
            if (string.Equals(room.Kind, "pcl", StringComparison.OrdinalIgnoreCase))
            {
                return await _JoinPclCoreAsync(room, lobbyInfo, playerName, ct).ConfigureAwait(false);
            }

            return await _JoinServerCoreAsync(room, lobbyInfo, ct).ConfigureAwait(false);
        }
        finally
        {
            _Gate.Release();
        }
    }

    private static async Task<RoomJoinResult> _JoinServerCoreAsync(
        RoomDirectoryInfo room,
        LobbyInfo lobbyInfo,
        CancellationToken ct)
    {
        var (targetIp, targetPort) = _ResolveTarget(room);
        var entity = new EasyTierEntity(
            lobbyInfo,
            0,
            0,
            asHost: false,
            allowRelay: true,
            extraPeers: GetRelayPeers());
        try
        {
            if (entity.Launch() != 0)
            {
                throw new RoomSessionException("EasyTier 启动失败", 500);
            }

            var peer = await entity
                .WaitForPeerAsync(targetIp, TimeSpan.FromSeconds(60), ct)
                .ConfigureAwait(false);
            if (peer is null)
            {
                throw new RoomSessionException("连接超时：没有发现房主节点", 504);
            }

            var localPort = await entity.AddPortForwardAsync(targetIp, targetPort).ConfigureAwait(false);
            var address = $"127.0.0.1:{localPort}";
            var session = new RoomSession
            {
                RoomId = room.Id,
                Kind = "server",
                Address = address,
                DirectoryApi = RoomListApi,
                Lan = false,
                Members = [room.Host],
                EasyTier = entity
            };
            _session = session;
            return new RoomJoinResult(true, true, "server", address, session.Members, false);
        }
        catch
        {
            await entity.StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<RoomJoinResult> _JoinPclCoreAsync(
        RoomDirectoryInfo room,
        LobbyInfo lobbyInfo,
        string playerName,
        CancellationToken ct)
    {
        ScaffoldingClientEntity? clientEntity = null;
        try
        {
            using var joinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            joinCts.CancelAfter(TimeSpan.FromSeconds(90));
            clientEntity = await ScaffoldingFactory
                .CreateClientAsync(
                    playerName,
                    room.JoinCode,
                    LobbyType.Scaffolding,
                    joinCts.Token,
                    allowRelay: true,
                    extraPeers: GetRelayPeers())
                .ConfigureAwait(false);
            await clientEntity.Client.ConnectAsync(joinCts.Token).ConfigureAwait(false);
            var mcPort = (int)await clientEntity.Client
                .SendRequestAsync(new GetServerPortRequest(), joinCts.Token)
                .ConfigureAwait(false);
            var localPort = await clientEntity.EasyTier
                .AddPortForwardAsync(clientEntity.HostInfo.Ip, mcPort)
                .ConfigureAwait(false);

            var forwardPort = NetworkHelper.NewTcpPort();
            var forward = new TcpForwardBuilder()
                .BindLocal((ushort)forwardPort)
                .SetRemote(IPAddress.Loopback, (ushort)localPort)
                .Build();
            forward.Start();
            var motd = Lang.Text("Link.Lobby.MotdFormat", Lang.Text("Link.Lobby.MotdDesc", room.Name));
            var broadcast = new BroadcastLocal(motd, forwardPort);
            broadcast.Start();

            for (var i = 0; i < 10 && clientEntity.Client.PlayerList is null; i++)
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            var members = clientEntity.Client.PlayerList?
                .Select(profile => profile.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct()
                .ToList() ?? [];
            if (members.Count == 0)
            {
                members.Add(room.Host);
            }

            var session = new RoomSession
            {
                RoomId = room.Id,
                Kind = "pcl",
                Address = room.Address,
                DirectoryApi = RoomListApi,
                Lan = true,
                Members = members,
                PclClient = clientEntity,
                McForward = forward,
                McBroadcast = broadcast
            };
            clientEntity.Client.Heartbeat += (players, _) =>
                _UpdateMembers(session, players.Select(profile => profile.Name));
            _session = session;
            return new RoomJoinResult(true, true, "pcl", room.Address, members, true);
        }
        catch
        {
            if (clientEntity is not null)
            {
                try
                {
                    await clientEntity.Client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogWrapper.Warn(ex, "RoomSession", "释放 Scaffolding 客户端失败");
                }

                try
                {
                    await clientEntity.EasyTier.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogWrapper.Warn(ex, "RoomSession", "停止 EasyTier 失败");
                }
            }

            throw;
        }
    }

    /// <summary>离开当前房间；如果是房主，同时从房间目录删除房间。</summary>
    public static async Task LeaveAsync()
    {
        await _Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _LeaveCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _Gate.Release();
        }
    }

    private static async Task _LeaveCoreAsync()
    {
        var session = _session;
        _session = null;
        if (session is null)
        {
            return;
        }

        try
        {
            if (session.HeartbeatCts is not null)
            {
                await session.HeartbeatCts.CancelAsync().ConfigureAwait(false);
            }

            if (session.HeartbeatTask is not null)
            {
                try
                {
                    await session.HeartbeatTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the session is being left.
                }
            }

            if (!string.IsNullOrEmpty(session.HostToken))
            {
                await RoomDirectoryClient
                    .DeleteAsync(session.DirectoryApi, session.RoomId, session.HostToken)
                    .ConfigureAwait(false);
            }

            session.McForward?.Stop();
            session.McBroadcast?.Stop();

            if (session.PclClient is not null)
            {
                try
                {
                    await session.PclClient.Client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogWrapper.Warn(ex, "RoomSession", "释放 Scaffolding 客户端失败");
                }

                await _StopEasyTierAsync(session.PclClient.EasyTier).ConfigureAwait(false);
            }
            else if (session.PclServer is not null)
            {
                await _StopServerEntityAsync(session.PclServer).ConfigureAwait(false);
            }
            else if (session.EasyTier is not null)
            {
                await _StopEasyTierAsync(session.EasyTier).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "RoomSession", "清理房间会话失败");
        }
        finally
        {
            session.HeartbeatCts?.Dispose();
            session.McForward?.Dispose();
            session.McBroadcast?.Dispose();
        }
    }

    private static async Task _StopServerEntityAsync(ScaffoldingServerEntity entity)
    {
        try
        {
            await entity.Server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "RoomSession", "停止 Scaffolding 服务端失败");
        }

        await _StopEasyTierAsync(entity.EasyTier).ConfigureAwait(false);
    }

    private static async Task _StopEasyTierAsync(EasyTierEntity entity)
    {
        try
        {
            await entity.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "RoomSession", "停止 EasyTier 失败");
        }
    }

    private static async Task _HeartbeatLoopAsync(RoomSession session, int intervalMs, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                var ok = await RoomDirectoryClient
                    .HeartbeatAsync(session.DirectoryApi, session.RoomId, session.HostToken)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    LogWrapper.Warn("RoomSession", "房间心跳失败，稍后重试");
                }
            }
            catch (Exception ex)
            {
                LogWrapper.Warn(ex, "RoomSession", "房间心跳失败");
            }
        }
    }

    private static void _OnServerPlayerPing(RoomSession session, IReadOnlyList<PlayerProfile> profiles)
    {
        _UpdateMembers(session, profiles.Select(profile => profile.Name));
        _ = _PatchPlayersAsync(session, profiles.Count);
    }

    private static async Task _PatchPlayersAsync(RoomSession session, int players)
    {
        try
        {
            await RoomDirectoryClient
                .PatchAsync(session.DirectoryApi, session.RoomId, session.HostToken, new { players })
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "RoomSession", "更新房间人数失败");
        }
    }

    private static void _UpdateMembers(RoomSession session, IEnumerable<string> names)
    {
        var list = names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct()
            .ToList();
        if (list.Count == 0)
        {
            return;
        }

        lock (session.Members)
        {
            session.Members.Clear();
            session.Members.AddRange(list);
        }
    }

    private static (string Ip, int Port) _ResolveTarget(RoomDirectoryInfo room)
    {
        var ip = HostVirtualIp;
        var port = room.Port;
        if (!string.IsNullOrWhiteSpace(room.Address))
        {
            var separator = room.Address.LastIndexOf(':');
            if (separator > 0)
            {
                var host = room.Address[..separator].Trim('[', ']');
                if (!string.IsNullOrWhiteSpace(host))
                {
                    ip = host;
                }

                if (int.TryParse(room.Address[(separator + 1)..], out var parsed) && parsed > 0)
                {
                    port = parsed;
                }
            }
        }

        if (port is < 1 or > 65535)
        {
            throw new RoomSessionException("房间端口无效", 400);
        }

        return (ip, port);
    }

    private static IReadOnlyList<string> ParseTags(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags))
        {
            return [];
        }

        return tags
            .Split([';', ',', '，', '、', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => tag.Trim())
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(tag => tag.Length > 24 ? tag[..24] : tag)
            .ToList();
    }

    private sealed class RoomSession
    {
        public required string RoomId { get; init; }
        public required string Kind { get; init; }
        public required string Address { get; init; }
        public required string DirectoryApi { get; init; }
        public string HostToken { get; init; } = string.Empty;
        public required bool Lan { get; init; }
        public required List<string> Members { get; init; }
        public CancellationTokenSource? HeartbeatCts { get; set; }
        public Task? HeartbeatTask { get; set; }
        public EasyTierEntity? EasyTier { get; set; }
        public ScaffoldingServerEntity? PclServer { get; set; }
        public ScaffoldingClientEntity? PclClient { get; set; }
        public TcpForwardWorker? McForward { get; set; }
        public BroadcastLocal? McBroadcast { get; set; }
    }
}
