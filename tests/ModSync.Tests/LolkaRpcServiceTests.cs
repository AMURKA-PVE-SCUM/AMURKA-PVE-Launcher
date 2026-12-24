using System.IO;
using System.Text.Json;
using Amurka.Shared.Core.Constants;
using AmurkaLauncher.Services;
using Xunit;

namespace ModSync.Tests;

public sealed class LolkaRpcServiceTests
{
    [Fact]
    public void SkipsNonLolkaPipeAndSelectsLolkaPipeByReadyPayload()
    {
        var discordPipe = new ScriptedRpcStream(readSideResponses:
        [
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"DISPATCH","evt":"READY","nonce":null,"data":{"v":1,"user":{"id":"1"}}}""")
        ]);

        var lolkaPipe = new ScriptedRpcStream(readSideResponses:
        [
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"DISPATCH","evt":"READY","nonce":null,"data":{"v":1,"lolka":{"app":"Lolka X","version":"2.0.72","protocol":1}}}"""),
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"SET_ACTIVITY","nonce":"1","evt":null,"data":{"name":"AMURKA PVE MOD"}}"""),
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"SET_ACTIVITY","nonce":"2","evt":null,"data":{"name":"AMURKA PVE MOD"}}""")
        ]);

        var attemptedPipes = new List<string>();
        using var service = new LolkaRpcService(
            AppConstants.LolkaClientId,
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 13, 50, 0, TimeSpan.Zero)),
            () => ["discord-ipc-0", "discord-ipc-1"],
            (pipeName, _) =>
            {
                attemptedPipes.Add(pipeName);
                return Task.FromResult<Stream?>(pipeName == "discord-ipc-0" ? discordPipe : lolkaPipe);
            });

        service.Initialize();
        service.UpdatePresence(isInGame: true, launchModeLabel: "VULKAN");

        Assert.Equal(["discord-ipc-0", "discord-ipc-1"], attemptedPipes);
        Assert.True(discordPipe.WrittenFrames.Count == 1); // Handshake only, then rejected

        Assert.Equal(3, lolkaPipe.WrittenFrames.Count); // Handshake + 2 SET_ACTIVITY

        var (hsOpcode, hsJson) = lolkaPipe.WrittenFrames[0];
        Assert.Equal(LolkaRpcService.OpcodeHandshake, hsOpcode);
        using (var hsDoc = JsonDocument.Parse(hsJson))
        {
            Assert.Equal(1, hsDoc.RootElement.GetProperty("v").GetInt32());
            Assert.Equal("767405397869568", hsDoc.RootElement.GetProperty("client_id").GetString());
        }

        var (launcherOp, launcherJson) = lolkaPipe.WrittenFrames[1];
        Assert.Equal(LolkaRpcService.OpcodeFrame, launcherOp);
        using (var doc1 = JsonDocument.Parse(launcherJson))
        {
            Assert.Equal("SET_ACTIVITY", doc1.RootElement.GetProperty("cmd").GetString());
            var args = doc1.RootElement.GetProperty("args");
            Assert.True(args.GetProperty("pid").GetInt32() > 0);
            var activity = args.GetProperty("activity");
            Assert.Equal("AMURKA PVE MOD", activity.GetProperty("name").GetString());
            Assert.Equal(0, activity.GetProperty("type").GetInt32());
            Assert.Equal("В лаунчере", activity.GetProperty("details").GetString());
            Assert.Equal($"Сервер: {AppConstants.ServerAddress}", activity.GetProperty("state").GetString());
            Assert.Equal(AppConstants.RpcLargeImageUrl, activity.GetProperty("assets").GetProperty("large_image").GetString());
            Assert.Equal($"AMURKA PVE MOD · {AppConstants.ServerAddress}", activity.GetProperty("assets").GetProperty("large_text").GetString());
            var btn = activity.GetProperty("buttons")[0];
            Assert.Equal("Сайт сервера", btn.GetProperty("label").GetString());
            Assert.Equal(AppConstants.ServerWebsiteUrl, btn.GetProperty("url").GetString());
        }

        var (_, inGameJson) = lolkaPipe.WrittenFrames[2];
        using (var doc2 = JsonDocument.Parse(inGameJson))
        {
            var activity = doc2.RootElement.GetProperty("args").GetProperty("activity");
            Assert.Equal("В игре SCUM (VULKAN)", activity.GetProperty("details").GetString());
        }
    }

    [Fact]
    public void RespectsReconnectCooldownSoRateLimitIsNeverExceeded()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero));
        int connectCalls = 0;

        using var service = new LolkaRpcService(
            AppConstants.LolkaClientId,
            clock,
            () => ["discord-ipc-0"],
            (_, _) =>
            {
                connectCalls++;
                return Task.FromResult<Stream?>(null);
            });

        service.Initialize();
        Assert.Equal(1, connectCalls);

        // В пределах 35 секунд повторное подключение пропускается
        clock.Advance(TimeSpan.FromSeconds(15));
        service.RefreshConnectionIfNeeded();
        Assert.Equal(1, connectCalls);

        // После окончания паузы разрешается новая попытка
        clock.Advance(TimeSpan.FromSeconds(25));
        service.RefreshConnectionIfNeeded();
        Assert.Equal(2, connectCalls);
    }

    [Fact]
    public void DisposeSendsClearActivityAndCloseFrame()
    {
        var lolkaPipe = new ScriptedRpcStream(readSideResponses:
        [
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"DISPATCH","evt":"READY","nonce":null,"data":{"v":1,"lolka":{"app":"Lolka X","version":"2.0.72","protocol":1}}}"""),
            LolkaRpcService.EncodeFrame(LolkaRpcService.OpcodeFrame,
                """{"cmd":"SET_ACTIVITY","nonce":"1","evt":null,"data":{"name":"AMURKA PVE MOD"}}""")
        ]);

        var service = new LolkaRpcService(
            AppConstants.LolkaClientId,
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero)),
            () => ["discord-ipc-0"],
            (_, _) => Task.FromResult<Stream?>(lolkaPipe));

        service.Initialize();
        service.Dispose();

        Assert.Equal(4, lolkaPipe.WrittenFrames.Count); // Handshake, SET_ACTIVITY, Clear SET_ACTIVITY, CLOSE
        var (clearOp, clearJson) = lolkaPipe.WrittenFrames[2];
        Assert.Equal(LolkaRpcService.OpcodeFrame, clearOp);
        using (var clearDoc = JsonDocument.Parse(clearJson))
        {
            Assert.Equal(JsonValueKind.Null, clearDoc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
        }

        var (closeOp, _) = lolkaPipe.WrittenFrames[3];
        Assert.Equal(LolkaRpcService.OpcodeClose, closeOp);
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class ScriptedRpcStream : Stream
    {
        private readonly Queue<byte> _inbound = new();
        private readonly MemoryStream _outboundBuffer = new();
        public List<(int Opcode, string Json)> WrittenFrames { get; } = [];

        public ScriptedRpcStream(IEnumerable<byte[]> readSideResponses)
        {
            foreach (byte[] frame in readSideResponses)
            {
                foreach (byte b in frame) _inbound.Enqueue(b);
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int copied = 0;
            while (copied < buffer.Length && _inbound.Count > 0)
            {
                buffer.Span[copied++] = _inbound.Dequeue();
            }
            return ValueTask.FromResult(copied);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _outboundBuffer.Write(buffer, offset, count);
            ParseCompletedOutboundFrames();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        private void ParseCompletedOutboundFrames()
        {
            _outboundBuffer.Position = 0;
            while (_outboundBuffer.Length - _outboundBuffer.Position >= 8)
            {
                long startPos = _outboundBuffer.Position;
                var frame = LolkaRpcService.ReadFrameAsync(_outboundBuffer, CancellationToken.None).GetAwaiter().GetResult();
                if (frame == null)
                {
                    _outboundBuffer.Position = startPos;
                    break;
                }
                WrittenFrames.Add(frame.Value);
            }

            if (_outboundBuffer.Position > 0)
            {
                byte[] remaining = _outboundBuffer.ToArray()[(int)_outboundBuffer.Position..];
                _outboundBuffer.SetLength(0);
                _outboundBuffer.Write(remaining, 0, remaining.Length);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
