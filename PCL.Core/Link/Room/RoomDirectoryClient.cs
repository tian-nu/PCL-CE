// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PCL.Core.Link.Room;

/// <summary>房间目录中的一条房间信息。</summary>
public sealed record RoomDirectoryInfo(
    string Id,
    string Name,
    string Host,
    string Version,
    string Modpack,
    string Address,
    int Port,
    int Players,
    int MaxPlayers,
    string Description,
    IReadOnlyList<string> Tags,
    string JoinCode,
    string Visibility,
    string Kind);

/// <summary>创建房间后由目录返回的凭据。</summary>
public sealed record RoomDirectoryCreated(
    string RoomId,
    string HostToken,
    int TtlMs,
    int HeartbeatIntervalMs);

/// <summary>登记到房间目录的房间数据。</summary>
public sealed record RoomDirectoryRegistration(
    string Name,
    string Host,
    string Version,
    string Modpack,
    string Address,
    int Port,
    int Players,
    int MaxPlayers,
    string Description,
    IReadOnlyList<string> Tags,
    string JoinCode,
    string Visibility,
    string Kind);

/// <summary>与 mc-room-list 兼容的房间目录 HTTP 客户端。</summary>
public static class RoomDirectoryClient
{
    private static readonly HttpClient _Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly JsonSerializerOptions _JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<RoomDirectoryInfo?> GetRoomAsync(string apiBase, string roomId)
    {
        var url = $"{apiBase.TrimEnd('/')}/api/rooms/{Uri.EscapeDataString(roomId)}";
        using var response = await _Http.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("room", out var roomElement) && roomElement.ValueKind == JsonValueKind.Object)
        {
            root = roomElement;
        }

        return _ReadRoom(root);
    }

    public static async Task<RoomDirectoryCreated> CreateRoomAsync(string apiBase, RoomDirectoryRegistration registration)
    {
        var url = $"{apiBase.TrimEnd('/')}/api/rooms";
        using var content = new StringContent(
            JsonSerializer.Serialize(registration, _JsonOptions),
            Encoding.UTF8,
            "application/json");
        using var response = await _Http.PostAsync(url, content).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {json}");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var roomId = root.TryGetProperty("room", out var roomElement)
                     && roomElement.ValueKind == JsonValueKind.Object
            ? _ReadString(roomElement, "id")
            : string.Empty;
        var hostToken = _ReadString(root, "hostToken");
        if (string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(hostToken))
        {
            throw new InvalidOperationException("房间目录返回的数据不完整");
        }

        return new RoomDirectoryCreated(
            roomId,
            hostToken,
            _ReadInt(root, "ttlMs", 120_000),
            _ReadInt(root, "heartbeatIntervalMs", 30_000));
    }

    public static async Task<bool> HeartbeatAsync(string apiBase, string roomId, string hostToken)
    {
        var url = $"{apiBase.TrimEnd('/')}/api/rooms/{Uri.EscapeDataString(roomId)}/heartbeat";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostToken);
        using var response = await _Http.SendAsync(request).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<bool> PatchAsync(string apiBase, string roomId, string hostToken, object patch)
    {
        var url = $"{apiBase.TrimEnd('/')}/api/rooms/{Uri.EscapeDataString(roomId)}";
        using var request = new HttpRequestMessage(HttpMethod.Patch, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostToken);
        request.Content = new StringContent(
            JsonSerializer.Serialize(patch, _JsonOptions),
            Encoding.UTF8,
            "application/json");
        using var response = await _Http.SendAsync(request).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public static async Task<bool> DeleteAsync(string apiBase, string roomId, string hostToken)
    {
        var url = $"{apiBase.TrimEnd('/')}/api/rooms/{Uri.EscapeDataString(roomId)}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostToken);
        using var response = await _Http.SendAsync(request).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    private static RoomDirectoryInfo _ReadRoom(JsonElement item)
    {
        var tags = new List<string>();
        if (item.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in tagsElement.EnumerateArray())
            {
                if (tag.ValueKind == JsonValueKind.String && tag.GetString() is { Length: > 0 } value)
                {
                    tags.Add(value);
                }
            }
        }

        var kind = _ReadString(item, "kind");
        if (string.IsNullOrEmpty(kind))
        {
            kind = "server";
        }

        return new RoomDirectoryInfo(
            _ReadString(item, "id"),
            _ReadString(item, "name"),
            _ReadString(item, "host"),
            _ReadString(item, "version"),
            _ReadString(item, "modpack"),
            _ReadString(item, "address"),
            _ReadInt(item, "port", 0),
            _ReadInt(item, "players", 0),
            _ReadInt(item, "maxPlayers", 0),
            _ReadString(item, "description"),
            tags,
            _ReadString(item, "joinCode"),
            _ReadString(item, "visibility", "public"),
            kind);
    }

    private static string _ReadString(JsonElement item, string name, string fallback = "")
    {
        return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
    }

    private static int _ReadInt(JsonElement item, string name, int fallback)
    {
        return item.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : fallback;
    }
}
