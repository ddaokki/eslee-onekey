using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Eslee.OneKey.Core;
using Eslee.OneKey.Infrastructure.Windows;

namespace Eslee.OneKey.Tests;

/// <summary>실제 Named Pipe로 보드 연동 서버의 요청·응답, 푸시, 연결 수명주기를 확인합니다.</summary>
public sealed class BoardLinkServerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AnswersRequestsOverThePipe()
    {
        var ruleId = Guid.NewGuid();
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState())
        {
            RunRule = id => Task.FromResult(new BoardLinkActionResult(id == ruleId, id == ruleId ? null : "없음")),
        };
        using var server = CreateServer(handler, out var pipeName);
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);

        var hello = await client.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);
        Assert.True(hello["ok"]!.GetValue<bool>());
        Assert.Equal("eslee OneKey", hello["result"]!["app"]!.GetValue<string>());
        Assert.Equal("v9.8.7", hello["result"]!["version"]!.GetValue<string>());
        Assert.Equal(1, hello["result"]!["protocol"]!.GetValue<int>());

        var run = await client.RequestAsync($$"""{"v":1,"id":2,"type":"runRule","ruleId":"{{ruleId}}"}""", 2);
        Assert.True(run["ok"]!.GetValue<bool>());
        Assert.True(run["result"]!["ok"]!.GetValue<bool>());

        var state = await client.RequestAsync("""{"v":1,"id":3,"type":"getState"}""", 3);
        Assert.True(state["result"]!["hosted"]!.GetValue<bool>());

        var unknown = await client.RequestAsync("""{"v":1,"id":4,"type":"reboot"}""", 4);
        Assert.False(unknown["ok"]!.GetValue<bool>());
        Assert.Equal(BoardLinkProtocol.UnknownRequestMessage, unknown["error"]!.GetValue<string>());

        var bad = await client.RequestAsync("""{"v":1,"id":5,"type":"setAudio"}""", 5);
        Assert.False(bad["ok"]!.GetValue<bool>());
        Assert.Equal(BoardLinkProtocol.InvalidRequestMessage, bad["error"]!.GetValue<string>());

        Assert.Contains($"runRule:{ruleId}", handler.Calls);
        Assert.True(server.IsConnected);
    }

    [Fact]
    public async Task HandlerFailureBecomesAnErrorResponseAndTheSessionContinues()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState())
        {
            RunRule = _ => throw new InvalidOperationException("boom"),
        };
        var errors = new List<string>();
        using var server = CreateServer(handler, out var pipeName, logError: (name, _) =>
        {
            lock (errors)
            {
                errors.Add(name);
            }
        });
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);

        var failed = await client.RequestAsync($$"""{"v":1,"id":1,"type":"runRule","ruleId":"{{Guid.NewGuid()}}"}""", 1);
        var hello = await client.RequestAsync("""{"v":1,"id":2,"type":"hello"}""", 2);

        Assert.False(failed["ok"]!.GetValue<bool>());
        Assert.Equal(BoardLinkProtocol.RequestFailedMessage, failed["error"]!.GetValue<string>());
        Assert.True(hello["ok"]!.GetValue<bool>());
        lock (errors)
        {
            Assert.Contains("board-link-request-failed", errors);
        }
    }

    [Fact]
    public async Task PublishPushesChangedStatesAndSkipsDuplicates()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        using var server = CreateServer(handler, out var pipeName, pushInterval: TimeSpan.FromMilliseconds(50));
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);
        await client.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);

        var first = BoardLinkProtocolTests.SampleState();
        server.Publish(first);
        var push = await client.ReadLineAsync();
        Assert.Equal("state", push["type"]!.GetValue<string>());
        Assert.Equal(1, push["v"]!.GetValue<int>());
        Assert.False(push["state"]!["paused"]!.GetValue<bool>());

        // 같은 내용은 다시 보내지 않으므로 다음에 오는 푸시는 바뀐 상태여야 한다.
        server.Publish(BoardLinkProtocolTests.SampleState());
        await Task.Delay(150);
        server.Publish(first with { Paused = true });
        var second = await client.ReadLineAsync();
        Assert.True(second["state"]!["paused"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RapidPublishesAreCoalescedToTheLatestState()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        using var server = CreateServer(handler, out var pipeName, pushInterval: TimeSpan.FromMilliseconds(300));
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);
        await client.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);

        var baseline = BoardLinkProtocolTests.SampleState();
        server.Publish(baseline);
        Assert.False((await client.ReadLineAsync())["state"]!["paused"]!.GetValue<bool>());

        // 간격 안에 여러 번 바뀌면 마지막 상태 하나만 간다.
        server.Publish(baseline with { Status = new BoardLinkStatus("중간", false) });
        server.Publish(baseline with { Paused = true });
        var coalesced = await client.ReadLineAsync();
        Assert.True(coalesced["state"]!["paused"]!.GetValue<bool>());
        Assert.Equal("아섭 · 대상 프로세스 실행 중", coalesced["state"]!["status"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task PollsTheHandlerForStateWhileConnected()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState() with { Paused = true });
        using var server = CreateServer(
            handler,
            out var pipeName,
            pushInterval: TimeSpan.FromMilliseconds(10),
            statePollInterval: TimeSpan.FromMilliseconds(100));
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);

        var push = await client.ReadLineAsync();

        Assert.Equal("state", push["type"]!.GetValue<string>());
        Assert.True(push["state"]!["paused"]!.GetValue<bool>());
        Assert.Contains("getState", handler.Calls);
    }

    [Fact]
    public async Task DisconnectRaisesTheEventAndTheNextClientIsAccepted()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        using var server = CreateServer(handler, out var pipeName);
        var connected = 0;
        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Connected += (_, _) => Interlocked.Increment(ref connected);
        server.Disconnected += (_, _) => disconnected.TrySetResult(server.IsConnected);
        server.Start();

        var first = await TestClient.ConnectAsync(pipeName);
        await first.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);
        await first.DisposeAsync();

        var stillConnected = await disconnected.Task.WaitAsync(TestTimeout);
        Assert.False(stillConnected);

        await using var second = await TestClient.ConnectAsync(pipeName);
        var hello = await second.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);
        Assert.True(hello["ok"]!.GetValue<bool>());
        Assert.Equal(2, Volatile.Read(ref connected));
    }

    [Fact]
    public async Task TooLongLineDropsTheConnection()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        using var server = CreateServer(handler, out var pipeName);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Disconnected += (_, _) => disconnected.TrySetResult();
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);

        try
        {
            await client.WriteRawAsync(new string('a', BoardLinkProtocol.MaxLineBytes + 10));
        }
        catch (IOException)
        {
            // 서버가 먼저 끊으면 쓰기 자체가 실패할 수 있다.
        }

        await disconnected.Task.WaitAsync(TestTimeout);
        Assert.Null(await client.ReadRawLineAsync());
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task DisposeStopsWithinTwoSecondsWhileAClientIsConnected()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        var server = CreateServer(handler, out var pipeName);
        server.Start();
        await using var client = await TestClient.ConnectAsync(pipeName);
        await client.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);

        var stopwatch = Stopwatch.StartNew();
        server.Dispose();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Dispose took {stopwatch.Elapsed}.");
        Assert.False(server.IsConnected);
        Assert.Null(await client.ReadRawLineAsync());
    }

    [Fact]
    public async Task DisposeStopsWithinTwoSecondsWhileWaitingForAClient()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        var server = CreateServer(handler, out _);
        server.Start();
        await Task.Delay(100);

        var stopwatch = Stopwatch.StartNew();
        server.Dispose();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5), $"Dispose took {stopwatch.Elapsed}.");
        server.Publish(BoardLinkProtocolTests.SampleState());
    }

    [Fact]
    public async Task OnlyOneClientIsServedAtATime()
    {
        var handler = new RecordingBoardLinkHandler(BoardLinkProtocolTests.SampleState());
        using var server = CreateServer(handler, out var pipeName);
        server.Start();
        await using var first = await TestClient.ConnectAsync(pipeName);
        await first.RequestAsync("""{"v":1,"id":1,"type":"hello"}""", 1);

        var intruder = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await using (intruder.ConfigureAwait(false))
        {
            await Assert.ThrowsAsync<TimeoutException>(() => intruder.ConnectAsync(300));
        }
    }

    private static BoardLinkServer CreateServer(
        IBoardLinkHandler handler,
        out string pipeName,
        TimeSpan? pushInterval = null,
        TimeSpan? statePollInterval = null,
        Action<string, Exception>? logError = null)
    {
        pipeName = "eslee.onekey.board-test." + Guid.NewGuid().ToString("N");
        return new BoardLinkServer(
            pipeName,
            handler,
            "v9.8.7",
            (_, _) => { },
            logError ?? ((_, _) => { }),
            pushInterval: pushInterval ?? TimeSpan.FromMilliseconds(10),
            statePollInterval: statePollInterval ?? TimeSpan.FromHours(1),
            retryDelay: TimeSpan.FromMilliseconds(100));
    }

    /// <summary>Node 쪽 클라이언트처럼 UTF-8 NDJSON 줄을 주고받는 시험용 파이프 클라이언트입니다.</summary>
    private sealed class TestClient : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        private TestClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
        }

        public static async Task<TestClient> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync((int)TestTimeout.TotalMilliseconds);
            return new TestClient(pipe);
        }

        public async Task<JsonObject> RequestAsync(string line, int id)
        {
            await _writer.WriteLineAsync(line).WaitAsync(TestTimeout);
            while (true)
            {
                var message = await ReadLineAsync();
                if (message["id"] is JsonValue value && value.GetValue<int>() == id)
                {
                    return message;
                }
            }
        }

        public async Task<JsonObject> ReadLineAsync()
        {
            var line = await ReadRawLineAsync();
            Assert.NotNull(line);
            return JsonNode.Parse(line!)!.AsObject();
        }

        public Task<string?> ReadRawLineAsync() => _reader.ReadLineAsync().WaitAsync(TestTimeout);

        public Task WriteRawAsync(string line) => _writer.WriteLineAsync(line).WaitAsync(TestTimeout);

        public async ValueTask DisposeAsync()
        {
            _reader.Dispose();
            try
            {
                await _writer.DisposeAsync();
            }
            catch (IOException)
            {
            }

            await _pipe.DisposeAsync();
        }
    }
}
