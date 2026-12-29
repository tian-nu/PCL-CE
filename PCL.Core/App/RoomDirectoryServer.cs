// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using PCL.Core.Logging;

namespace PCL.Core.App;

/// <summary>
/// 随启动器运行的内存房间目录，接口与独立的 mc-room-list 服务兼容。
/// 默认监听 127.0.0.1:8787；设置 MC_ROOM_LIST_API 后改用外部目录服务。
/// </summary>
public static class RoomDirectoryServer
{
    private const int Port = 8787;
    private const int TtlMs = 120_000;
    private const int MaxRooms = 500;
    private const int MaxBodyBytes = 64 * 1024;

    private static readonly object _Gate = new();
    private static readonly Dictionary<string, RoomRecord> _Rooms = new();
    private static readonly JsonSerializerOptions _JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static TcpListener? _listener;

    public static void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MC_ROOM_LIST_API")))
        {
            return;
        }

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            _ = Task.Run(_AcceptLoopAsync);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn(ex, "房间目录服务启动失败，可能已有外部服务在监听");
        }
    }

    private static async Task _AcceptLoopAsync()
    {
        if (_listener is null)
        {
            return;
        }

        while (true)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                _ = _HandleAsync(client);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogWrapper.Warn(ex, "房间目录服务接收请求失败");
            }
        }
    }

    private static async Task _HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var request = await _ReadRequestAsync(stream).ConfigureAwait(false);
                if (request is null)
                {
                    await _WriteResponseAsync(stream, 400, "{\"error\":{\"code\":\"BAD_REQUEST\",\"message\":\"bad request\"}}").ConfigureAwait(false);
                    return;
                }

                var (method, path, query, body, token) = request.Value;
                await _RouteAsync(stream, method, path, query, body, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWrapper.Warn(ex, "房间目录服务处理请求失败");
                try
                {
                    using var stream = client.GetStream();
                    await _WriteResponseAsync(stream, 500, "{\"error\":{\"code\":\"INTERNAL\",\"message\":\"internal error\"}}").ConfigureAwait(false);
                }
                catch
                {
                    // The client may already have disconnected.
                }
            }
        }
    }

    private static async Task _RouteAsync(
        NetworkStream stream,
        string method,
        string path,
        Dictionary<string, string> query,
        string body,
        string token)
    {
        if (method == "OPTIONS")
        {
            await _WriteResponseAsync(stream, 204, string.Empty, cors: true).ConfigureAwait(false);
            return;
        }

        if (path == "/api/health" && method == "GET")
        {
            string healthJson;
            lock (_Gate)
            {
                _Cleanup();
                var payload = new { ok = true, rooms = _Rooms.Count, now = DateTimeOffset.UtcNow.ToString("o"), ttlMs = TtlMs };
                healthJson = JsonSerializer.Serialize(payload, _JsonOptions);
            }

            await _WriteResponseAsync(stream, 200, healthJson).ConfigureAwait(false);
            return;
        }

        if (path == "/api/rooms" && method == "GET")
        {
            await _ListAsync(stream, query).ConfigureAwait(false);
            return;
        }

        if (path == "/api/rooms" && method == "POST")
        {
            await _CreateAsync(stream, body).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/api/rooms/", StringComparison.Ordinal))
        {
            var rest = path["/api/rooms/".Length..];
            var heartbeat = rest.EndsWith("/heartbeat", StringComparison.Ordinal);
            var roomId = heartbeat ? rest[..^"/heartbeat".Length] : rest;
            if (roomId.Length > 0 && !roomId.Contains('/'))
            {
                await _RoomActionAsync(stream, method, roomId, heartbeat, body, token).ConfigureAwait(false);
                return;
            }
        }

        await _WriteResponseAsync(stream, 404, "{\"error\":{\"code\":\"API_NOT_FOUND\",\"message\":\"API route not found\"}}").ConfigureAwait(false);
    }

    private static async Task _ListAsync(NetworkStream stream, Dictionary<string, string> query)
    {
        var limit = _QueryInteger(query, "limit", 50, 1, 100);
        var offset = _QueryInteger(query, "offset", 0, 0, 100_000);
        if (limit is null || offset is null)
        {
            await _WriteResponseAsync(stream, 400, "{\"error\":{\"code\":\"INVALID_QUERY\",\"message\":\"invalid query\"}}").ConfigureAwait(false);
            return;
        }

        query.TryGetValue("version", out var version);
        query.TryGetValue("modpack", out var modpack);
        query.TryGetValue("tag", out var tag);
        query.TryGetValue("q", out var q);

        string json;
        lock (_Gate)
        {
            _Cleanup();
            IEnumerable<RoomRecord> rooms = _Rooms.Values.Where(room => room.Visibility == "public");
            if (!string.IsNullOrEmpty(version))
            {
                rooms = rooms.Where(room => room.Version == version);
            }

            if (!string.IsNullOrEmpty(modpack))
            {
                rooms = rooms.Where(room => room.Modpack.Contains(modpack, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrEmpty(tag))
            {
                rooms = rooms.Where(room => room.Tags.Any(item => string.Equals(item, tag, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrEmpty(q))
            {
                rooms = rooms.Where(room =>
                    (room.Name + " " + room.Host + " " + room.Modpack + " " + room.Description + " " + string.Join(" ", room.Tags))
                    .Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            var ordered = rooms.OrderByDescending(room => room.UpdatedAt).ToList();
            var items = ordered.Skip(offset.Value).Take(limit.Value).Select(room => room.PublicCopy()).ToList();
            var payload = new
            {
                items,
                total = ordered.Count,
                limit = limit.Value,
                offset = offset.Value,
                ttlMs = TtlMs,
                now = DateTimeOffset.UtcNow.ToString("o")
            };
            json = JsonSerializer.Serialize(payload, _JsonOptions);
        }

        await _WriteResponseAsync(stream, 200, json).ConfigureAwait(false);
    }

    private static async Task _CreateAsync(NetworkStream stream, string body)
    {
        if (!_TryParseBody(body, out var document))
        {
            await _WriteResponseAsync(stream, 400, "{\"error\":{\"code\":\"INVALID_JSON\",\"message\":\"Request body must be valid JSON\"}}").ConfigureAwait(false);
            return;
        }

        using (document)
        {
            var room = new RoomRecord();
            if (!_TryApplyFields(document!.RootElement, room, partial: false, out var error))
            {
                await _WriteResponseAsync(stream, 400, _Error("INVALID_FIELD", error!)).ConfigureAwait(false);
                return;
            }

            var hostToken = _Base64Url(RandomNumberGenerator.GetBytes(24));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(hostToken));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            room.Id = Guid.NewGuid().ToString();
            room.CreatedAt = now;
            room.UpdatedAt = now;
            room.ExpiresAt = now + TtlMs;
            room.HostTokenHash = hash;

            string json;
            var status = 201;
            lock (_Gate)
            {
                _Cleanup();
                if (_Rooms.Count >= MaxRooms)
                {
                    json = _Error("ROOM_LIMIT", "Too many active rooms");
                    status = 429;
                }
                else
                {
                    _Rooms[room.Id] = room;
                    var payload = new
                    {
                        room = room.PublicCopy(),
                        hostToken,
                        ttlMs = TtlMs,
                        heartbeatIntervalMs = Math.Min(30_000, Math.Max(5_000, TtlMs / 3))
                    };
                    json = JsonSerializer.Serialize(payload, _JsonOptions);
                }
            }

            await _WriteResponseAsync(stream, status, json).ConfigureAwait(false);
        }
    }

    private static async Task _RoomActionAsync(NetworkStream stream, string method, string roomId, bool heartbeat, string body, string token)
    {
        if (method == "GET" && !heartbeat)
        {
            string? json;
            lock (_Gate)
            {
                _Cleanup();
                json = _Rooms.TryGetValue(roomId, out var room)
                    ? JsonSerializer.Serialize(new { room = room.PublicCopy() }, _JsonOptions)
                    : null;
            }

            await _WriteResponseAsync(stream, json is null ? 404 : 200, json ?? _Error("ROOM_NOT_FOUND", "Room not found or expired")).ConfigureAwait(false);
            return;
        }

        if (heartbeat && method == "POST")
        {
            var result = _Authorize(roomId, token, out var room);
            if (result != 0)
            {
                await _WriteResponseAsync(stream, result, _Error(result == 404 ? "ROOM_NOT_FOUND" : "UNAUTHORIZED", "room error")).ConfigureAwait(false);
                return;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_Gate)
            {
                room!.UpdatedAt = now;
                room.ExpiresAt = now + TtlMs;
            }

            var payload = new { room = room!.PublicCopy(), expiresAt = room.ExpiresAt, ttlMs = TtlMs };
            await _WriteResponseAsync(stream, 200, JsonSerializer.Serialize(payload, _JsonOptions)).ConfigureAwait(false);
            return;
        }

        if (method == "DELETE" && !heartbeat)
        {
            var result = _Authorize(roomId, token, out _);
            if (result != 0)
            {
                await _WriteResponseAsync(stream, result, _Error(result == 404 ? "ROOM_NOT_FOUND" : "UNAUTHORIZED", "room error")).ConfigureAwait(false);
                return;
            }

            lock (_Gate)
            {
                _Rooms.Remove(roomId);
            }

            await _WriteResponseAsync(stream, 204, string.Empty).ConfigureAwait(false);
            return;
        }

        if (method == "PATCH" && !heartbeat)
        {
            if (!_TryParseBody(body, out var document))
            {
                await _WriteResponseAsync(stream, 400, _Error("INVALID_JSON", "Request body must be valid JSON")).ConfigureAwait(false);
                return;
            }

            using (document)
            {
                RoomRecord? existing;
                lock (_Gate)
                {
                    _Cleanup();
                    existing = _Rooms.TryGetValue(roomId, out var room) ? room : null;
                }

                if (existing is null)
                {
                    await _WriteResponseAsync(stream, 404, _Error("ROOM_NOT_FOUND", "Room not found or expired")).ConfigureAwait(false);
                    return;
                }

                if (string.IsNullOrEmpty(token) || !_TokenMatches(existing.HostTokenHash, token))
                {
                    await _WriteResponseAsync(stream, 401, _Error("UNAUTHORIZED", "Invalid host token")).ConfigureAwait(false);
                    return;
                }

                var copy = existing.Clone();
                if (!_TryApplyFields(document!.RootElement, copy, partial: true, out var error))
                {
                    await _WriteResponseAsync(stream, 400, _Error("INVALID_FIELD", error!)).ConfigureAwait(false);
                    return;
                }

                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                copy.UpdatedAt = now;
                copy.ExpiresAt = now + TtlMs;
                lock (_Gate)
                {
                    if (_Rooms.ContainsKey(roomId))
                    {
                        _Rooms[roomId] = copy;
                    }
                }

                await _WriteResponseAsync(stream, 200, JsonSerializer.Serialize(new { room = copy.PublicCopy() }, _JsonOptions)).ConfigureAwait(false);
                return;
            }
        }

        await _WriteResponseAsync(stream, 404, _Error("API_NOT_FOUND", "API route not found")).ConfigureAwait(false);
    }

    private static int _Authorize(string roomId, string token, out RoomRecord? room)
    {
        room = null;
        lock (_Gate)
        {
            _Cleanup();
            if (!_Rooms.TryGetValue(roomId, out var found))
            {
                return 404;
            }

            if (string.IsNullOrEmpty(token) || !_TokenMatches(found.HostTokenHash, token))
            {
                return 401;
            }

            room = found;
            return 0;
        }
    }

    private static bool _TokenMatches(byte[] expected, string token)
    {
        var provided = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    private static void _Cleanup()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var pair in _Rooms.ToList())
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _Rooms.Remove(pair.Key);
            }
        }
    }

    private static bool _TryApplyFields(JsonElement input, RoomRecord room, bool partial, out string? error)
    {
        error = null;
        if (input.ValueKind != JsonValueKind.Object)
        {
            error = "Request body must be a JSON object";
            return false;
        }

        var allowed = new HashSet<string>
        {
            "name", "host", "version", "modpack", "address", "port",
            "players", "maxPlayers", "description", "tags", "joinCode", "visibility", "kind"
        };
        foreach (var property in input.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = $"Unknown field: {property.Name}";
                return false;
            }
        }

        bool Has(string name) => input.TryGetProperty(name, out _);

        if (!partial || Has("name"))
        {
            if (!_Text(input, "name", true, 64, out var value, out error)) return false;
            room.Name = value!;
        }

        if (!partial || Has("host"))
        {
            if (!_Text(input, "host", true, 32, out var value, out error)) return false;
            room.Host = value!;
        }

        if (!partial || Has("version"))
        {
            if (!_Text(input, "version", true, 32, out var value, out error)) return false;
            room.Version = value!;
        }

        if (!partial || Has("modpack"))
        {
            if (!_Text(input, "modpack", false, 64, out var value, out error)) return false;
            room.Modpack = value ?? string.Empty;
        }

        if (!partial || Has("address"))
        {
            if (!_Text(input, "address", false, 128, out var value, out error)) return false;
            room.Address = value ?? string.Empty;
        }

        if (!partial || Has("joinCode"))
        {
            if (!_Text(input, "joinCode", false, 128, out var value, out error)) return false;
            room.JoinCode = value ?? string.Empty;
        }

        if (!partial || Has("description"))
        {
            if (!_Text(input, "description", false, 500, out var value, out error)) return false;
            room.Description = value ?? string.Empty;
        }

        if (!partial || Has("port"))
        {
            if (!_Int(input, "port", 1, 65535, null, out var value, out error)) return false;
            room.Port = value;
        }

        if (!partial || Has("players"))
        {
            if (!_Int(input, "players", 0, 10_000, 0, out var value, out error)) return false;
            room.Players = value ?? 0;
        }

        if (!partial || Has("maxPlayers"))
        {
            if (!_Int(input, "maxPlayers", 1, 10_000, 8, out var value, out error)) return false;
            room.MaxPlayers = value ?? 8;
        }

        if (!partial || Has("visibility"))
        {
            var visibility = "public";
            if (input.TryGetProperty("visibility", out var element) && element.ValueKind != JsonValueKind.Null)
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    error = "visibility must be public or unlisted";
                    return false;
                }

                visibility = element.GetString() ?? "public";
            }

            if (visibility != "public" && visibility != "unlisted")
            {
                error = "visibility must be public or unlisted";
                return false;
            }

            room.Visibility = visibility;
        }

        if (!partial || Has("kind"))
        {
            var kind = "server";
            if (input.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind != JsonValueKind.Null)
            {
                if (kindElement.ValueKind != JsonValueKind.String)
                {
                    error = "kind must be server or pcl";
                    return false;
                }

                kind = kindElement.GetString() ?? "server";
            }

            if (kind != "server" && kind != "pcl")
            {
                error = "kind must be server or pcl";
                return false;
            }

            room.Kind = kind;
        }

        if (!partial || Has("tags"))
        {
            var tags = new List<string>();
            if (input.TryGetProperty("tags", out var element) && element.ValueKind != JsonValueKind.Null)
            {
                if (element.ValueKind != JsonValueKind.Array)
                {
                    error = "tags must be an array";
                    return false;
                }

                foreach (var tagElement in element.EnumerateArray())
                {
                    if (tagElement.ValueKind != JsonValueKind.String)
                    {
                        error = "each tag must be a string";
                        return false;
                    }

                    var tag = tagElement.GetString()!.Trim();
                    if (tag.Length == 0 || tag.Length > 24)
                    {
                        error = "each tag must be 1-24 characters";
                        return false;
                    }

                    tags.Add(tag);
                }

                if (tags.Count > 8)
                {
                    error = "tags must be an array of at most 8 strings";
                    return false;
                }
            }

            room.Tags = tags;
        }

        if (!partial && string.IsNullOrEmpty(room.Address) && string.IsNullOrEmpty(room.JoinCode))
        {
            error = "address or joinCode is required";
            return false;
        }

        if (room.Players > room.MaxPlayers)
        {
            error = "players must not exceed maxPlayers";
            return false;
        }

        return true;
    }

    private static bool _Text(JsonElement input, string key, bool required, int max, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!input.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = $"{key} is required";
                return false;
            }

            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"{key} must be a string";
            return false;
        }

        var trimmed = element.GetString()!.Trim();
        if (required && trimmed.Length == 0)
        {
            error = $"{key} must not be empty";
            return false;
        }

        if (trimmed.Length > max)
        {
            error = $"{key} is too long";
            return false;
        }

        value = trimmed;
        return true;
    }

    private static bool _Int(JsonElement input, string key, int min, int max, int? fallback, out int? value, out string? error)
    {
        value = fallback;
        error = null;
        if (!input.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var number) || number < min || number > max)
        {
            error = $"{key} must be an integer between {min} and {max}";
            return false;
        }

        value = number;
        return true;
    }

    private static int? _QueryInteger(Dictionary<string, string> query, string key, int fallback, int min, int max)
    {
        if (!query.TryGetValue(key, out var raw) || string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, out var number) || number < min || number > max)
        {
            return null;
        }

        return number;
    }

    private static bool _TryParseBody(string body, out JsonDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            document = JsonDocument.Parse("{}");
            return true;
        }

        try
        {
            document = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string _Error(string code, string message)
    {
        return JsonSerializer.Serialize(new { error = new { code, message } }, _JsonOptions);
    }

    private static string _Base64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Query, string Body, string Token)?> _ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total)).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            var headerEnd = _FindHeaderEnd(buffer, total);
            if (headerEnd < 0)
            {
                continue;
            }

            var header = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return null;
            }

            var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return null;
            }

            var contentLength = 0;
            var authorization = string.Empty;
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), out var length))
                {
                    contentLength = length;
                }
                else if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                {
                    authorization = line["Authorization:".Length..].Trim();
                }
            }

            if (contentLength > MaxBodyBytes)
            {
                return (requestLine[0], requestLine[1], new Dictionary<string, string>(), string.Empty, string.Empty);
            }

            var bodyStart = headerEnd + 4;
            var bodyLength = total - bodyStart;
            var bodyBuffer = new byte[Math.Max(bodyLength, contentLength)];
            Buffer.BlockCopy(buffer, bodyStart, bodyBuffer, 0, bodyLength);

            var remaining = contentLength - bodyLength;
            while (remaining > 0)
            {
                var readBody = await stream.ReadAsync(bodyBuffer.AsMemory(bodyLength, remaining)).ConfigureAwait(false);
                if (readBody == 0)
                {
                    break;
                }

                bodyLength += readBody;
                remaining -= readBody;
            }

            var body = contentLength > 0
                ? Encoding.UTF8.GetString(bodyBuffer, 0, Math.Min(bodyLength, contentLength))
                : string.Empty;

            var target = requestLine[1];
            var queryIndex = target.IndexOf('?');
            var path = queryIndex >= 0 ? target[..queryIndex] : target;
            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (queryIndex >= 0)
            {
                foreach (var pair in target[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var equals = pair.IndexOf('=');
                    var key = equals >= 0 ? pair[..equals] : pair;
                    var value = equals >= 0 ? pair[(equals + 1)..] : string.Empty;
                    query[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
                }
            }

            var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? authorization["Bearer ".Length..].Trim()
                : string.Empty;

            return (requestLine[0], Uri.UnescapeDataString(path), query, body, token);
        }

        return null;
    }

    private static int _FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task _WriteResponseAsync(NetworkStream stream, int status, string body, bool cors = false)
    {
        var reason = status switch
        {
            200 => "OK",
            201 => "Created",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            429 => "Too Many Requests",
            _ => "Error"
        };
        var payload = Encoding.UTF8.GetBytes(body);
        var builder = new StringBuilder();
        builder.Append($"HTTP/1.1 {status} {reason}\r\n");
        builder.Append("Content-Type: application/json; charset=utf-8\r\n");
        builder.Append($"Content-Length: {payload.Length}\r\n");
        builder.Append("Cache-Control: no-store\r\n");
        builder.Append("Access-Control-Allow-Origin: *\r\n");
        if (cors)
        {
            builder.Append("Access-Control-Allow-Headers: Content-Type, Authorization\r\n");
            builder.Append("Access-Control-Allow-Methods: GET, POST, PATCH, DELETE, OPTIONS\r\n");
        }

        builder.Append("Connection: close\r\n\r\n");
        var header = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(header).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload).ConfigureAwait(false);
        }
    }

    private sealed class RoomRecord
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Modpack { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public int? Port { get; set; }
        public int Players { get; set; }
        public int MaxPlayers { get; set; } = 8;
        public string Description { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = [];
        public string JoinCode { get; set; } = string.Empty;
        public string Visibility { get; set; } = "public";
        public string Kind { get; set; } = "server";
        public long CreatedAt { get; set; }
        public long UpdatedAt { get; set; }
        public long ExpiresAt { get; set; }
        [JsonIgnore] public byte[] HostTokenHash { get; set; } = [];

        public RoomRecord PublicCopy()
        {
            return new RoomRecord
            {
                Id = Id,
                Name = Name,
                Host = Host,
                Version = Version,
                Modpack = Modpack,
                Address = Address,
                Port = Port,
                Players = Players,
                MaxPlayers = MaxPlayers,
                Description = Description,
                Tags = [.. Tags],
                JoinCode = JoinCode,
                Visibility = Visibility,
                Kind = Kind,
                CreatedAt = CreatedAt,
                UpdatedAt = UpdatedAt,
                ExpiresAt = ExpiresAt
            };
        }

        public RoomRecord Clone()
        {
            return PublicCopy();
        }
    }
}
