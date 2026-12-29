// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Logging;

namespace PCL.Core.App;

/// <summary>
/// 服务器大厅的内置本地后端。当前提供 /api/join，负责从房间目录读取房间信息并返回
/// 加入游戏所需的地址和成员列表；真正的打洞和隧道由后续 helper 接管。
/// </summary>
public static class RoomLobbyHelper
{
    private const int Port = 8788;
    private const string DefaultRoomListApi = "http://127.0.0.1:8787";

    private static readonly HttpClient _Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static TcpListener? _listener;

    public static void Start()
    {
        if (_listener is not null)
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
            LogWrapper.Warn(ex, "服务器大厅本地后端启动失败");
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
                LogWrapper.Warn(ex, "服务器大厅本地后端接收请求失败");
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
                    await _WriteResponseAsync(stream, 400, "{\"error\":\"bad request\"}").ConfigureAwait(false);
                    return;
                }

                var (method, path, body) = request.Value;
                if (method == "GET" && path == "/api/health")
                {
                    await _WriteResponseAsync(stream, 200, "{\"ok\":true,\"tunnel\":false}").ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/api/join")
                {
                    await _HandleJoinAsync(stream, body).ConfigureAwait(false);
                    return;
                }

                await _WriteResponseAsync(stream, 404, "{\"error\":\"not found\"}").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWrapper.Warn(ex, "服务器大厅本地后端处理请求失败");
                try
                {
                    using var stream = client.GetStream();
                    await _WriteResponseAsync(stream, 500, "{\"error\":\"internal error\"}").ConfigureAwait(false);
                }
                catch
                {
                    // The client may already have disconnected.
                }
            }
        }
    }

    private static async Task _HandleJoinAsync(NetworkStream stream, string body)
    {
        string? roomId;
        try
        {
            using var requestDocument = JsonDocument.Parse(body);
            roomId = requestDocument.RootElement.TryGetProperty("roomId", out var roomIdElement)
                ? roomIdElement.GetString()
                : null;
        }
        catch (JsonException)
        {
            await _WriteResponseAsync(stream, 400, "{\"error\":\"invalid json\"}").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(roomId))
        {
            await _WriteResponseAsync(stream, 400, "{\"error\":\"roomId required\"}").ConfigureAwait(false);
            return;
        }

        var roomListApi = Environment.GetEnvironmentVariable("MC_ROOM_LIST_API") ?? DefaultRoomListApi;
        var url = $"{roomListApi.TrimEnd('/')}/api/rooms/{Uri.EscapeDataString(roomId)}";

        using var response = await _Http.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await _WriteResponseAsync(stream, (int)response.StatusCode, "{\"error\":\"room not found\"}").ConfigureAwait(false);
            return;
        }

        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("room", out var roomElement) && roomElement.ValueKind == JsonValueKind.Object)
        {
            root = roomElement;
        }

        var address = root.TryGetProperty("address", out var addressElement) && addressElement.ValueKind == JsonValueKind.String
            ? addressElement.GetString() ?? string.Empty
            : string.Empty;
        var host = root.TryGetProperty("host", out var hostElement) && hostElement.ValueKind == JsonValueKind.String
            ? hostElement.GetString() ?? string.Empty
            : string.Empty;

        var members = new List<string>();
        if (root.TryGetProperty("members", out var membersElement) && membersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in membersElement.EnumerateArray())
            {
                if (member.ValueKind == JsonValueKind.String)
                {
                    var name = member.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        members.Add(name);
                    }
                }
                else if (member.ValueKind == JsonValueKind.Object
                         && member.TryGetProperty("name", out var nameElement)
                         && nameElement.ValueKind == JsonValueKind.String)
                {
                    var name = nameElement.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        members.Add(name);
                    }
                }
            }
        }

        if (members.Count == 0 && !string.IsNullOrWhiteSpace(host))
        {
            members.Add(host);
        }

        var result = new
        {
            joined = true,
            tunnel = false,
            address,
            members
        };
        await _WriteResponseAsync(stream, 200, JsonSerializer.Serialize(result)).ConfigureAwait(false);
    }

    private static async Task<(string Method, string Path, string Body)?> _ReadRequestAsync(NetworkStream stream)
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
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line["Content-Length:".Length..].Trim(), out var length))
                {
                    contentLength = length;
                }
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
            return (requestLine[0], requestLine[1], body);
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

    private static async Task _WriteResponseAsync(NetworkStream stream, int status, string body)
    {
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            _ => "Error"
        };
        var payload = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(header).ConfigureAwait(false);
        await stream.WriteAsync(payload).ConfigureAwait(false);
    }
}
