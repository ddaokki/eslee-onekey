using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Eslee.OneKey.Core;

namespace Eslee.OneKey.Infrastructure.Windows;

/// <summary>
/// robo-briefing 위젯 보드가 OneKey 버튼을 대신 보여 줄 수 있게 여는 Named Pipe 서버입니다
/// (eslee OneKey board link 프로토콜 v1, <see cref="BoardLinkProtocol"/>).
/// 현재 사용자만 연결할 수 있고 한 번에 한 클라이언트만 받습니다. 클라이언트가 끊어지면
/// <see cref="Disconnected"/>를 올리고 다음 연결을 기다립니다. 처리기 호출과 이벤트는
/// 백그라운드 스레드에서 일어나므로 UI 스레드 전환은 호출자가 책임집니다.
/// 로그에는 요청 형식과 오류 종류만 남기고 요청 본문은 남기지 않습니다.
/// </summary>
public sealed class BoardLinkServer : IDisposable
{
    private const int ReadBufferSize = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _pipeName;
    private readonly IBoardLinkHandler _handler;
    private readonly string _appVersion;
    private readonly Action<string, string> _logInformation;
    private readonly Action<string, Exception> _logError;
    private readonly TimeSpan _pushInterval;
    private readonly TimeSpan _statePollInterval;
    private readonly TimeSpan _retryDelay;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _stateGate = new();
    private BoardLinkState? _latestState;
    private Session? _session;
    private Task? _listenLoop;
    private bool _disposed;

    public BoardLinkServer(
        string pipeName,
        IBoardLinkHandler handler,
        string appVersion,
        Action<string, string> logInformation,
        Action<string, Exception> logError,
        TimeSpan? pushInterval = null,
        TimeSpan? statePollInterval = null,
        TimeSpan? retryDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(appVersion);
        ArgumentNullException.ThrowIfNull(logInformation);
        ArgumentNullException.ThrowIfNull(logError);
        _pipeName = pipeName;
        _handler = handler;
        _appVersion = appVersion;
        _logInformation = logInformation;
        _logError = logError;
        _pushInterval = pushInterval ?? TimeSpan.FromMilliseconds(250);
        _statePollInterval = statePollInterval ?? TimeSpan.FromSeconds(5);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>클라이언트가 연결되면 올립니다. 백그라운드 스레드에서 호출됩니다.</summary>
    public event EventHandler? Connected;

    /// <summary>연결된 클라이언트가 끊어지면 올립니다. 백그라운드 스레드에서 호출됩니다.</summary>
    public event EventHandler? Disconnected;

    public bool IsConnected => Volatile.Read(ref _session) is not null;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _listenLoop ??= Task.Run(() => ListenLoopAsync(_lifetime.Token));
    }

    /// <summary>
    /// 최신 상태를 알립니다. 연결된 클라이언트에게 마지막으로 보낸 것과 다를 때만,
    /// 그리고 푸시 간격(기본 250ms)마다 최대 한 번 보냅니다. 간격 안에 여러 번 바뀌면
    /// 마지막 상태만 갑니다. 어느 스레드에서 불러도 되고 기다리지 않습니다.
    /// </summary>
    public void Publish(BoardLinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_disposed)
        {
            return;
        }

        lock (_stateGate)
        {
            _latestState = state;
        }

        Volatile.Read(ref _session)?.SignalPush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        try
        {
            _listenLoop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _lifetime.Dispose();
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        var listenFailureLogged = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    inBufferSize: ReadBufferSize,
                    outBufferSize: ReadBufferSize);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 같은 이름의 파이프를 다른 프로세스가 쥐고 있으면 잠시 뒤 다시 시도한다.
                if (!listenFailureLogged)
                {
                    listenFailureLogged = true;
                    _logError("board-link-listen-failed", exception);
                }

                if (!await DelayAsync(_retryDelay, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            listenFailureLogged = false;
            await using (server.ConfigureAwait(false))
            {
                try
                {
                    await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException exception)
                {
                    _logError("board-link-accept-failed", exception);
                    continue;
                }

                await RunSessionAsync(server, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSessionAsync(NamedPipeServerStream pipe, CancellationToken lifetimeToken)
    {
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        var session = new Session(pipe, sessionCancellation.Token);
        Volatile.Write(ref _session, session);
        _logInformation("board-link-connected", "위젯 보드가 연결되었습니다.");
        RaiseSafely(Connected, "board-link-connected-handler-failed");

        var pushLoop = Task.Run(() => PushLoopAsync(session), CancellationToken.None);
        var pollLoop = Task.Run(() => PollLoopAsync(session), CancellationToken.None);
        try
        {
            await ReadLoopAsync(session).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _logError("board-link-session-failed", exception);
        }
        finally
        {
            Volatile.Write(ref _session, null);
            await sessionCancellation.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pushLoop, pollLoop).ConfigureAwait(false);
            await session.DrainRequestsAsync().ConfigureAwait(false);
            if (pipe.IsConnected)
            {
                try
                {
                    pipe.Disconnect();
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException
                    or InvalidOperationException)
                {
                }
            }

            session.Dispose();
        }

        _logInformation("board-link-disconnected", "위젯 보드 연결이 끊어졌습니다.");
        RaiseSafely(Disconnected, "board-link-disconnected-handler-failed");
    }

    /// <summary>
    /// 줄 단위로 읽어 요청마다 따로 처리합니다. 오래 걸리는 동작이 상태 조회를 막지 않도록
    /// 응답을 기다리지 않고 다음 줄을 읽습니다. 한도를 넘는 줄이 오면 연결을 끊습니다.
    /// </summary>
    private async Task ReadLoopAsync(Session session)
    {
        var token = session.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var pending = new ArrayBufferWriter<byte>();
        var lines = new List<string>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var read = await session.Pipe.ReadAsync(buffer.AsMemory(0, ReadBufferSize), token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                lines.Clear();
                if (!SplitLines(buffer.AsSpan(0, read), pending, lines))
                {
                    _logInformation("board-link-line-too-long", "너무 긴 요청을 받아 위젯 보드 연결을 끊습니다.");
                    return;
                }

                foreach (var text in lines)
                {
                    var parsed = BoardLinkProtocol.Parse(text);
                    if (parsed.CloseConnection)
                    {
                        _logInformation("board-link-line-too-long", "너무 긴 요청을 받아 위젯 보드 연결을 끊습니다.");
                        return;
                    }

                    if (parsed.Request is { } request)
                    {
                        session.TrackRequest(HandleRequestAsync(session, request));
                        continue;
                    }

                    var error = parsed.Error ?? BoardLinkProtocol.InvalidRequestMessage;
                    _logInformation("board-link-bad-request", error);
                    await session.WriteLineAsync(BoardLinkProtocol.SerializeError(parsed.Id, error)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 받은 바이트를 줄로 나눠 완성된 줄만 <paramref name="lines"/>에 담고 나머지는
    /// <paramref name="pending"/>에 남깁니다. 한 줄이 한도를 넘으면 false입니다.
    /// </summary>
    private static bool SplitLines(ReadOnlySpan<byte> chunk, ArrayBufferWriter<byte> pending, List<string> lines)
    {
        while (!chunk.IsEmpty)
        {
            var newline = chunk.IndexOf((byte)'\n');
            var part = newline < 0 ? chunk : chunk[..newline];
            // 줄 끝의 \r 한 바이트까지는 한도에 넣지 않는다.
            if (pending.WrittenCount + part.Length > BoardLinkProtocol.MaxLineBytes + 1)
            {
                return false;
            }

            pending.Write(part);
            if (newline < 0)
            {
                return true;
            }

            chunk = chunk[(newline + 1)..];
            var bytes = pending.WrittenSpan;
            if (!bytes.IsEmpty && bytes[^1] == (byte)'\r')
            {
                bytes = bytes[..^1];
            }

            if (bytes.Length > BoardLinkProtocol.MaxLineBytes)
            {
                return false;
            }

            var text = Utf8NoBom.GetString(bytes);
            pending.Clear();
            if (!string.IsNullOrWhiteSpace(text))
            {
                lines.Add(text);
            }
        }

        return true;
    }

    private async Task HandleRequestAsync(Session session, BoardLinkRequest request)
    {
        string response;
        try
        {
            var result = await BoardLinkProtocol.DispatchAsync(request, _handler, _appVersion, session.Token)
                .ConfigureAwait(false);
            response = BoardLinkProtocol.SerializeResult(request.Id, result);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            return;
        }
        catch (BoardLinkRequestException exception)
        {
            // An expected refusal (for example an unknown launch choice): its message is safe to show.
            response = BoardLinkProtocol.SerializeError(request.Id, exception.Message);
        }
        catch (Exception exception)
        {
            _logError("board-link-request-failed", exception);
            response = BoardLinkProtocol.SerializeError(request.Id, BoardLinkProtocol.RequestFailedMessage);
        }

        try
        {
            await session.WriteLineAsync(response).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 응답을 쓰기 전에 클라이언트가 끊어졌다. 읽기 루프가 곧 세션을 정리한다.
        }
    }

    private async Task PushLoopAsync(Session session)
    {
        BoardLinkState? lastSent = null;
        var lastPushAt = Stopwatch.GetTimestamp() - (long)(_pushInterval.TotalSeconds * Stopwatch.Frequency);
        try
        {
            while (true)
            {
                await session.WaitForPushAsync().ConfigureAwait(false);
                var wait = _pushInterval - Stopwatch.GetElapsedTime(lastPushAt);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, session.Token).ConfigureAwait(false);
                }

                BoardLinkState? state;
                lock (_stateGate)
                {
                    state = _latestState;
                }

                if (state is null || state.Equals(lastSent))
                {
                    continue;
                }

                await session.WriteLineAsync(BoardLinkProtocol.SerializeStatePush(state)).ConfigureAwait(false);
                lastSent = state;
                lastPushAt = Stopwatch.GetTimestamp();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 쓰는 중에 끊어졌다. 읽기 루프가 세션을 정리한다.
        }
    }

    /// <summary>오디오 기본 장치는 OneKey 밖에서도 바뀌므로 연결된 동안 가볍게 다시 읽습니다.</summary>
    private async Task PollLoopAsync(Session session)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_statePollInterval, session.Token).ConfigureAwait(false);
                BoardLinkState state;
                try
                {
                    state = await _handler.GetStateAsync().WaitAsync(session.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logError("board-link-poll-failed", exception);
                    continue;
                }

                Publish(state);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RaiseSafely(EventHandler? handler, string failureEventName)
    {
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            _logError(failureEventName, exception);
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>연결 하나의 쓰기 직렬화, 푸시 신호, 진행 중인 요청을 묶습니다.</summary>
    private sealed class Session(NamedPipeServerStream pipe, CancellationToken token) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly SemaphoreSlim _pushSignal = new(0, 1);
        private readonly object _requestsGate = new();
        private readonly List<Task> _requests = [];

        public NamedPipeServerStream Pipe { get; } = pipe;

        public CancellationToken Token { get; } = token;

        public void SignalPush()
        {
            try
            {
                if (_pushSignal.CurrentCount == 0)
                {
                    _pushSignal.Release();
                }
            }
            catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
            {
                // 이미 신호가 있거나 세션이 끝났다.
            }
        }

        public Task WaitForPushAsync() => _pushSignal.WaitAsync(Token);

        public void TrackRequest(Task request)
        {
            lock (_requestsGate)
            {
                _requests.RemoveAll(task => task.IsCompleted);
                _requests.Add(request);
            }
        }

        /// <summary>끊긴 뒤에도 처리기(UI 동작)는 끝까지 돌 수 있으니 잠시만 기다립니다.</summary>
        public async Task DrainRequestsAsync()
        {
            Task[] pending;
            lock (_requestsGate)
            {
                pending = [.. _requests];
            }

            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        public async Task WriteLineAsync(string line)
        {
            var bytes = Utf8NoBom.GetBytes(line + "\n");
            await _writeLock.WaitAsync(Token).ConfigureAwait(false);
            try
            {
                await Pipe.WriteAsync(bytes, Token).ConfigureAwait(false);
                await Pipe.FlushAsync(Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            _writeLock.Dispose();
            _pushSignal.Dispose();
        }
    }
}
