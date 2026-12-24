using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Amurka.Shared.Core.Constants;
using AmurkaLauncher.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;

namespace AmurkaLauncher.Services;

/// <summary>
/// Локальный клиент Lolka X RPC (<c>\\.\pipe\discord-ipc-0..9</c>) с определением Lolka X по блоку <c>data.lolka</c> в READY.
/// </summary>
public sealed class LolkaRpcService : ILolkaRpcService
{
    internal const int OpcodeHandshake = 0;
    internal const int OpcodeFrame = 1;
    internal const int OpcodeClose = 2;
    internal const int OpcodePing = 3;
    internal const int OpcodePong = 4;
    internal const int MaxFrameBytes = 3_145_728;

    private static readonly TimeSpan ReconnectCooldown = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan FrameIoTimeout = TimeSpan.FromSeconds(3);

    private readonly string _clientId;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IReadOnlyList<string>> _pipeDiscoverer;
    private readonly Func<string, CancellationToken, Task<Stream?>> _pipeConnector;
    private readonly ILogger<LolkaRpcService>? _logger;
    private readonly long _sessionStartUnixSeconds;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private Stream? _pipeStream;
    private DateTimeOffset _lastConnectAttemptUtc = DateTimeOffset.MinValue;
    private int _nonceCounter;
    private bool _currentIsInGame;
    private string? _currentLaunchMode;
    private bool _disposed;

    public LolkaRpcService(
        TimeProvider? timeProvider = null,
        ILogger<LolkaRpcService>? logger = null)
        : this(
            AppConstants.LolkaClientId,
            timeProvider,
            DiscoverExistingIpcPipeNames,
            ConnectNamedPipeAsync,
            logger)
    {
    }

    internal LolkaRpcService(
        string clientId,
        TimeProvider? timeProvider,
        Func<IReadOnlyList<string>> pipeDiscoverer,
        Func<string, CancellationToken, Task<Stream?>> pipeConnector,
        ILogger<LolkaRpcService>? logger = null)
    {
        _clientId = string.IsNullOrWhiteSpace(clientId) ? AppConstants.LolkaClientId : clientId.Trim();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pipeDiscoverer = pipeDiscoverer;
        _pipeConnector = pipeConnector;
        _logger = logger;
        _sessionStartUnixSeconds = Math.Max(1, _timeProvider.GetUtcNow().ToUnixTimeSeconds());
    }

    public void Initialize()
    {
        if (_disposed) return;
        UpdatePresenceCoreAsync(isInGame: false, launchModeLabel: null, respectCooldown: false).GetAwaiter().GetResult();
    }

    public void UpdatePresence(bool isInGame, string? launchModeLabel = null)
    {
        if (_disposed) return;
        UpdatePresenceCoreAsync(isInGame, launchModeLabel, respectCooldown: true).GetAwaiter().GetResult();
    }

    public void RefreshConnectionIfNeeded()
    {
        if (_disposed || _pipeStream != null) return;
        UpdatePresenceCoreAsync(_currentIsInGame, _currentLaunchMode, respectCooldown: true).GetAwaiter().GetResult();
    }

    private async Task UpdatePresenceCoreAsync(bool isInGame, string? launchModeLabel, bool respectCooldown)
    {
        if (_disposed) return;

        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            _currentIsInGame = isInGame;
            _currentLaunchMode = launchModeLabel;

            if (_pipeStream == null)
            {
                if (respectCooldown &&
                    _lastConnectAttemptUtc != DateTimeOffset.MinValue &&
                    _timeProvider.GetUtcNow() - _lastConnectAttemptUtc < ReconnectCooldown)
                {
                    return;
                }

                await TryConnectToLolkaPipeAsync().ConfigureAwait(false);
            }

            if (_pipeStream == null) return;

            string nonce = Interlocked.Increment(ref _nonceCounter).ToString(CultureInfo.InvariantCulture);
            int pid = Environment.ProcessId > 0 ? Environment.ProcessId : 1;
            string payload = BuildSetActivityPayload(
                nonce,
                pid,
                _sessionStartUnixSeconds,
                _currentIsInGame,
                _currentLaunchMode);

            bool sent = await SendAndAwaitAckAsync(_pipeStream, payload, nonce).ConfigureAwait(false);
            if (!sent)
            {
                // Переподключение не чаще разрешённого интервала при обрыве канала Lolka X
                await CloseCurrentStreamAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Ошибка обновления статуса Lolka X RPC.");
            await CloseCurrentStreamAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _ioLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task TryConnectToLolkaPipeAsync()
    {
        _lastConnectAttemptUtc = _timeProvider.GetUtcNow();

        IReadOnlyList<string> pipeNames = _pipeDiscoverer();
        if (pipeNames.Count == 0) return;

        foreach (string pipeName in pipeNames)
        {
            if (_disposed) return;

            Stream? candidate = null;
            try
            {
                using var cts = new CancellationTokenSource(FrameIoTimeout);
                candidate = await _pipeConnector(pipeName, cts.Token).ConfigureAwait(false);
                if (candidate == null) continue;

                byte[] handshakeFrame = EncodeFrame(OpcodeHandshake, BuildHandshakePayload(_clientId));
                await candidate.WriteAsync(handshakeFrame, cts.Token).ConfigureAwait(false);
                await candidate.FlushAsync(cts.Token).ConfigureAwait(false);

                (int opcode, string json)? ready = await ReadFrameAsync(candidate, cts.Token).ConfigureAwait(false);
                if (ready is { opcode: OpcodeFrame } && IsLolkaReadyPayload(ready.Value.json))
                {
                    _pipeStream = candidate;
                    candidate = null;
                    _logger?.LogInformation("Подключено к Lolka X RPC через канал '{PipeName}'.", pipeName);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Канал '{PipeName}' не является Lolka X RPC.", pipeName);
            }
            finally
            {
                if (candidate != null)
                {
                    try { await candidate.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
    }

    private async Task<bool> SendAndAwaitAckAsync(Stream stream, string payloadJson, string expectedNonce)
    {
        using var cts = new CancellationTokenSource(FrameIoTimeout);
        byte[] frame = EncodeFrame(OpcodeFrame, payloadJson);
        await stream.WriteAsync(frame, cts.Token).ConfigureAwait(false);
        await stream.FlushAsync(cts.Token).ConfigureAwait(false);

        for (int i = 0; i < 6; i++)
        {
            (int opcode, string json)? response = await ReadFrameAsync(stream, cts.Token).ConfigureAwait(false);
            if (response == null || response.Value.opcode == OpcodeClose)
            {
                return false;
            }

            if (response.Value.opcode == OpcodePing)
            {
                byte[] pong = EncodeFrame(OpcodePong, response.Value.json);
                await stream.WriteAsync(pong, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                continue;
            }

            if (response.Value.opcode != OpcodeFrame) continue;

            if (TryMatchesSetActivityResponse(response.Value.json, expectedNonce, out int errorCode, out string? errorMessage))
            {
                if (errorCode != 0)
                {
                    _logger?.LogWarning("Lolka X RPC отклонил SET_ACTIVITY (код {Code}): {Message}", errorCode, errorMessage);
                }
                return true;
            }
        }

        return true;
    }

    internal static string BuildHandshakePayload(string clientId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("v", 1);
        writer.WriteString("client_id", clientId);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string BuildSetActivityPayload(
        string nonce,
        int pid,
        long startTimestampUnix,
        bool isInGame,
        string? launchModeLabel)
    {
        string details = isInGame
            ? string.IsNullOrWhiteSpace(launchModeLabel)
                ? "В игре SCUM"
                : $"В игре SCUM ({launchModeLabel.Trim()})"
            : "В лаунчере";

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteString("cmd", "SET_ACTIVITY");
        writer.WriteString("nonce", nonce);
        writer.WriteStartObject("args");
        writer.WriteNumber("pid", pid > 0 ? pid : 1);
        writer.WriteStartObject("activity");
        writer.WriteString("name", "AMURKA PVE MOD");
        writer.WriteNumber("type", 0);
        writer.WriteString("details", details);
        writer.WriteString("state", $"Сервер: {AppConstants.ServerAddress}");

        writer.WriteStartObject("timestamps");
        writer.WriteNumber("start", Math.Max(1, startTimestampUnix));
        writer.WriteEndObject();

        writer.WriteStartObject("assets");
        writer.WriteString("large_image", AppConstants.RpcLargeImageUrl);
        writer.WriteString("large_text", $"AMURKA PVE MOD · {AppConstants.ServerAddress}");
        writer.WriteEndObject();

        writer.WriteStartArray("buttons");
        writer.WriteStartObject();
        writer.WriteString("label", "Сайт сервера");
        writer.WriteString("url", AppConstants.ServerWebsiteUrl);
        writer.WriteEndObject();
        writer.WriteEndArray();

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string BuildClearActivityPayload(string nonce, int pid)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("cmd", "SET_ACTIVITY");
        writer.WriteString("nonce", nonce);
        writer.WriteStartObject("args");
        writer.WriteNumber("pid", pid > 0 ? pid : 1);
        writer.WriteNull("activity");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static bool IsLolkaReadyPayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("cmd", out var cmdElem) ||
                !string.Equals(cmdElem.GetString(), "DISPATCH", StringComparison.Ordinal))
            {
                return false;
            }

            if (!root.TryGetProperty("evt", out var evtElem) ||
                !string.Equals(evtElem.GetString(), "READY", StringComparison.Ordinal))
            {
                return false;
            }

            return root.TryGetProperty("data", out var dataElem) &&
                   dataElem.ValueKind == JsonValueKind.Object &&
                   dataElem.TryGetProperty("lolka", out var lolkaElem) &&
                   lolkaElem.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryMatchesSetActivityResponse(
        string json,
        string expectedNonce,
        out int errorCode,
        out string? errorMessage)
    {
        errorCode = 0;
        errorMessage = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("nonce", out var nonceElem) ||
                !string.Equals(nonceElem.GetString(), expectedNonce, StringComparison.Ordinal))
            {
                return false;
            }

            if (root.TryGetProperty("evt", out var evtElem) &&
                string.Equals(evtElem.GetString(), "ERROR", StringComparison.Ordinal) &&
                root.TryGetProperty("data", out var dataElem) &&
                dataElem.ValueKind == JsonValueKind.Object)
            {
                if (dataElem.TryGetProperty("code", out var codeElem) && codeElem.TryGetInt32(out int code))
                {
                    errorCode = code;
                }
                if (dataElem.TryGetProperty("message", out var msgElem))
                {
                    errorMessage = msgElem.GetString();
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static byte[] EncodeFrame(int opcode, string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"Размер кадра RPC превышает допустимый лимит {MaxFrameBytes} байт.");
        }

        byte[] frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);
        return frame;
    }

    internal static async Task<(int opcode, string json)?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[8];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (length < 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Некорректная длина кадра Lolka RPC: {length}.");
        }

        if (length == 0)
        {
            return (opcode, string.Empty);
        }

        byte[] payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
        {
            return null;
        }

        return (opcode, Encoding.UTF8.GetString(payload));
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    private static IReadOnlyList<string> DiscoverExistingIpcPipeNames()
    {
        if (!OperatingSystem.IsWindows()) return [];

        var list = new List<string>(10);
        for (int i = 0; i < 10; i++)
        {
            string name = $"discord-ipc-{i}";
            if (File.Exists($@"\\.\pipe\{name}"))
            {
                list.Add(name);
            }
        }
        return list;
    }

    private static async Task<Stream?> ConnectNamedPipeAsync(string pipeName, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(350, ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task CloseCurrentStreamAsync()
    {
        Stream? stream = _pipeStream;
        _pipeStream = null;
        if (stream != null)
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        bool lockAcquired = false;
        try
        {
            lockAcquired = _ioLock.Wait(TimeSpan.FromSeconds(1));
            if (_pipeStream != null)
            {
                try
                {
                    string nonce = Interlocked.Increment(ref _nonceCounter).ToString(CultureInfo.InvariantCulture);
                    int pid = Environment.ProcessId > 0 ? Environment.ProcessId : 1;
                    byte[] clearFrame = EncodeFrame(OpcodeFrame, BuildClearActivityPayload(nonce, pid));
                    _pipeStream.Write(clearFrame);
                    _pipeStream.Flush();

                    byte[] closeFrame = EncodeFrame(OpcodeClose, "{\"code\":1000,\"message\":\"Client closed\"}");
                    _pipeStream.Write(closeFrame);
                    _pipeStream.Flush();
                }
                catch
                {
                }

                try { _pipeStream.Dispose(); } catch { }
                _pipeStream = null;
            }
        }
        catch
        {
        }
        finally
        {
            if (lockAcquired)
            {
                try { _ioLock.Release(); } catch { }
            }
            _ioLock.Dispose();
        }
    }
}
