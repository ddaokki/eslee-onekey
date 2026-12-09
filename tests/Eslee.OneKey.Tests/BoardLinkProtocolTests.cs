using System.Text.Json;
using System.Text.Json.Nodes;
using Eslee.OneKey.Core;

namespace Eslee.OneKey.Tests;

/// <summary>위젯 보드 연동 프로토콜 v1의 요청 해석, 응답·푸시 직렬화, 상태 비교를 확인합니다.</summary>
public sealed class BoardLinkProtocolTests
{
    private static readonly Guid RuleId = Guid.Parse("6f0c3c1e-2b1d-4c55-9a39-0d4c5b7e9a11");

    [Fact]
    public void PipeNameUsesTheVersionedPrefixAndTheRawUserName()
    {
        Assert.Equal("eslee.OneKey.Board.v1.player", BoardLinkProtocol.BuildPipeName("player"));
        Assert.Equal(
            "eslee.OneKey.Board.v1." + Environment.UserName,
            BoardLinkProtocol.BuildDefaultPipeName());
    }

    [Theory]
    [InlineData("""{"v":1,"id":1,"type":"hello"}""", typeof(BoardLinkHelloRequest))]
    [InlineData("""{"v":1,"id":1,"type":"getState"}""", typeof(BoardLinkGetStateRequest))]
    [InlineData("""{"v":1,"id":1,"type":"otherAccountSignIn"}""", typeof(BoardLinkOtherAccountSignInRequest))]
    [InlineData("""{"v":1,"id":1,"type":"openVolumeMixer"}""", typeof(BoardLinkOpenVolumeMixerRequest))]
    [InlineData("""{"v":1,"id":1,"type":"openApp"}""", typeof(BoardLinkOpenAppRequest))]
    public void ParsesRequestsWithoutArguments(string line, Type expected)
    {
        var parsed = BoardLinkProtocol.Parse(line);

        Assert.Null(parsed.Error);
        Assert.NotNull(parsed.Request);
        Assert.IsType(expected, parsed.Request);
        Assert.Equal(1, parsed.Request!.Id);
        Assert.Equal(1, parsed.Id);
    }

    [Fact]
    public void ParsesRunRuleWithItsGuid()
    {
        var parsed = BoardLinkProtocol.Parse($$"""{"v":1,"id":7,"type":"runRule","ruleId":"{{RuleId}}"}""");

        var request = Assert.IsType<BoardLinkRunRuleRequest>(parsed.Request);
        Assert.Equal(7, request.Id);
        Assert.Equal(RuleId, request.RuleId);
        Assert.Equal("runRule", request.Type);
    }

    [Fact]
    public void ParsesBooleanArguments()
    {
        var audio = Assert.IsType<BoardLinkSetAudioRequest>(
            BoardLinkProtocol.Parse("""{"v":1,"id":2,"type":"setAudio","headset":true}""").Request);
        var autoSwitch = Assert.IsType<BoardLinkSetAutoSwitchRequest>(
            BoardLinkProtocol.Parse("""{"v":1,"id":3,"type":"setAutoSwitch","enabled":false}""").Request);
        var hosted = Assert.IsType<BoardLinkSetHostedRequest>(
            BoardLinkProtocol.Parse("""{"v":1,"id":4,"type":"setHosted","hosted":true}""").Request);

        Assert.True(audio.Headset);
        Assert.False(autoSwitch.Enabled);
        Assert.True(hosted.Hosted);
    }

    [Theory]
    [InlineData("""{"v":1,"id":5,"type":"runRule"}""")]
    [InlineData("""{"v":1,"id":5,"type":"runRule","ruleId":"not-a-guid"}""")]
    [InlineData("""{"v":1,"id":5,"type":"runRule","ruleId":42}""")]
    [InlineData("""{"v":1,"id":5,"type":"setAudio"}""")]
    [InlineData("""{"v":1,"id":5,"type":"setAudio","headset":"true"}""")]
    [InlineData("""{"v":1,"id":5,"type":"setAutoSwitch","enabled":1}""")]
    [InlineData("""{"v":1,"id":5,"type":"setHosted","hosted":null}""")]
    public void RejectsBadArgumentsButKeepsTheId(string line)
    {
        var parsed = BoardLinkProtocol.Parse(line);

        Assert.Null(parsed.Request);
        Assert.Equal(5, parsed.Id);
        Assert.Equal(BoardLinkProtocol.InvalidRequestMessage, parsed.Error);
        Assert.False(parsed.CloseConnection);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"id":1,"type":"hello"}""")]
    [InlineData("""{"v":2,"id":1,"type":"hello"}""")]
    [InlineData("""{"v":1,"type":"hello"}""")]
    [InlineData("""{"v":1,"id":1.5,"type":"hello"}""")]
    [InlineData("""{"v":1,"id":"1","type":"hello"}""")]
    [InlineData("""{"v":1,"id":1}""")]
    [InlineData("""{"v":1,"id":1,"type":7}""")]
    public void RejectsMalformedEnvelopes(string line)
    {
        var parsed = BoardLinkProtocol.Parse(line);

        Assert.Null(parsed.Request);
        Assert.Equal(BoardLinkProtocol.InvalidRequestMessage, parsed.Error);
    }

    [Fact]
    public void MalformedEnvelopeStillReportsAReadableId()
    {
        var parsed = BoardLinkProtocol.Parse("""{"v":2,"id":9,"type":"hello"}""");

        Assert.Equal(9, parsed.Id);
        Assert.Equal(BoardLinkProtocol.InvalidRequestMessage, parsed.Error);
    }

    [Fact]
    public void UnknownTypeIsReportedSeparately()
    {
        var parsed = BoardLinkProtocol.Parse("""{"v":1,"id":3,"type":"formatDisk"}""");

        Assert.Null(parsed.Request);
        Assert.Equal(3, parsed.Id);
        Assert.Equal(BoardLinkProtocol.UnknownRequestMessage, parsed.Error);
    }

    [Fact]
    public void LineLongerThanTheLimitClosesTheConnection()
    {
        var line = "{\"v\":1,\"id\":1,\"type\":\"hello\",\"pad\":\"" + new string('a', BoardLinkProtocol.MaxLineBytes) + "\"}";

        var parsed = BoardLinkProtocol.Parse(line);

        Assert.Null(parsed.Request);
        Assert.True(parsed.CloseConnection);
    }

    [Fact]
    public void LimitCountsUtf8BytesNotCharacters()
    {
        // 한글 한 글자는 UTF-8로 3바이트이므로 글자 수가 한도보다 작아도 넘칠 수 있다.
        var line = "{\"v\":1,\"id\":1,\"type\":\"hello\",\"pad\":\"" + new string('가', (BoardLinkProtocol.MaxLineBytes / 3) + 1) + "\"}";

        Assert.True(line.Length < BoardLinkProtocol.MaxLineBytes);
        Assert.True(BoardLinkProtocol.Parse(line).CloseConnection);
    }

    [Fact]
    public void ResultResponseHasTheEnvelopeShape()
    {
        var line = BoardLinkProtocol.SerializeResult(4, new JsonObject { ["ok"] = true });
        var root = JsonNode.Parse(line)!.AsObject();

        Assert.DoesNotContain('\n', line);
        Assert.Equal(1, root["v"]!.GetValue<int>());
        Assert.Equal(4, root["id"]!.GetValue<int>());
        Assert.True(root["ok"]!.GetValue<bool>());
        Assert.True(root["result"]!["ok"]!.GetValue<bool>());
        Assert.False(root.ContainsKey("error"));
    }

    [Fact]
    public void ErrorResponseCarriesTheKoreanMessage()
    {
        var line = BoardLinkProtocol.SerializeError(4, BoardLinkProtocol.UnknownRequestMessage);
        var root = JsonNode.Parse(line)!.AsObject();

        Assert.Equal(1, root["v"]!.GetValue<int>());
        Assert.Equal(4, root["id"]!.GetValue<int>());
        Assert.False(root["ok"]!.GetValue<bool>());
        Assert.Equal("알 수 없는 요청입니다.", root["error"]!.GetValue<string>());
        Assert.False(root.ContainsKey("result"));
    }

    [Fact]
    public void ErrorResponseWithoutAnIdWritesNull()
    {
        var root = JsonNode.Parse(BoardLinkProtocol.SerializeError(null, BoardLinkProtocol.InvalidRequestMessage))!.AsObject();

        Assert.True(root.ContainsKey("id"));
        Assert.Null(root["id"]);
    }

    [Fact]
    public void StatePushMatchesTheContract()
    {
        var line = BoardLinkProtocol.SerializeStatePush(SampleState());
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("state", root.GetProperty("type").GetString());
        var state = root.GetProperty("state");
        Assert.True(state.GetProperty("ready").GetBoolean());
        Assert.False(state.GetProperty("paused").GetBoolean());
        Assert.True(state.GetProperty("hosted").GetBoolean());
        var rule = Assert.Single(state.GetProperty("rules").EnumerateArray());
        Assert.Equal(RuleId.ToString("D"), rule.GetProperty("id").GetString());
        Assert.Equal("아섭", rule.GetProperty("name").GetString());
        Assert.Equal("Ctrl + Alt + V", rule.GetProperty("hotkey").GetString());
        Assert.Equal("아섭 · 대상 프로세스 실행 중", state.GetProperty("status").GetProperty("text").GetString());
        Assert.False(state.GetProperty("status").GetProperty("isError").GetBoolean());
        var audio = state.GetProperty("audio");
        Assert.True(audio.GetProperty("headset").GetBoolean());
        Assert.True(audio.GetProperty("autoSwitch").GetBoolean());
        Assert.True(audio.GetProperty("speakerConfigured").GetBoolean());
        Assert.False(audio.GetProperty("headsetConfigured").GetBoolean());
    }

    [Fact]
    public void UnknownDeviceAndEmptyStatusAreWrittenAsNull()
    {
        var state = SampleState() with
        {
            Status = new BoardLinkStatus(null, false),
            Audio = new BoardLinkAudio(null, false, false, false),
        };

        using var document = JsonDocument.Parse(BoardLinkProtocol.SerializeStatePush(state));
        var json = document.RootElement.GetProperty("state");

        Assert.Equal(JsonValueKind.Null, json.GetProperty("status").GetProperty("text").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("audio").GetProperty("headset").ValueKind);
    }

    [Fact]
    public void StatesWithEqualRuleListsAreEqual()
    {
        var first = SampleState();
        var second = SampleState();

        Assert.NotSame(first.Rules, second.Rules);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void AnyChangedFieldMakesStatesDifferent()
    {
        var baseline = SampleState();

        Assert.NotEqual(baseline, baseline with { Paused = true });
        Assert.NotEqual(baseline, baseline with { Hosted = false });
        Assert.NotEqual(baseline, baseline with { Status = new BoardLinkStatus("오류", true) });
        Assert.NotEqual(baseline, baseline with { Audio = baseline.Audio with { Headset = false } });
        Assert.NotEqual(baseline, baseline with { Rules = [new BoardLinkRule(RuleId, "아섭 2", "Ctrl + Alt + V")] });
        Assert.NotEqual(baseline, baseline with { Rules = [] });
    }

    [Fact]
    public async Task DispatchCallsTheMatchingHandlerMethod()
    {
        var handler = new RecordingBoardLinkHandler(SampleState());

        var hello = await BoardLinkProtocol.DispatchAsync(new BoardLinkHelloRequest(1), handler, "v1.2.3", CancellationToken.None);
        var state = await BoardLinkProtocol.DispatchAsync(new BoardLinkGetStateRequest(2), handler, "v1.2.3", CancellationToken.None);
        var run = await BoardLinkProtocol.DispatchAsync(new BoardLinkRunRuleRequest(3, RuleId), handler, "v1.2.3", CancellationToken.None);
        var signIn = await BoardLinkProtocol.DispatchAsync(new BoardLinkOtherAccountSignInRequest(4), handler, "v1.2.3", CancellationToken.None);
        var audio = await BoardLinkProtocol.DispatchAsync(new BoardLinkSetAudioRequest(5, true), handler, "v1.2.3", CancellationToken.None);
        var mixer = await BoardLinkProtocol.DispatchAsync(new BoardLinkOpenVolumeMixerRequest(6), handler, "v1.2.3", CancellationToken.None);
        var autoSwitch = await BoardLinkProtocol.DispatchAsync(new BoardLinkSetAutoSwitchRequest(7, false), handler, "v1.2.3", CancellationToken.None);
        var hosted = await BoardLinkProtocol.DispatchAsync(new BoardLinkSetHostedRequest(8, true), handler, "v1.2.3", CancellationToken.None);
        var openApp = await BoardLinkProtocol.DispatchAsync(new BoardLinkOpenAppRequest(9), handler, "v1.2.3", CancellationToken.None);

        Assert.Equal("eslee OneKey", hello["app"]!.GetValue<string>());
        Assert.Equal("v1.2.3", hello["version"]!.GetValue<string>());
        Assert.Equal(1, hello["protocol"]!.GetValue<int>());
        Assert.True(state["ready"]!.GetValue<bool>());
        Assert.False(run["ok"]!.GetValue<bool>());
        Assert.Equal(BoardLinkProtocol.RuleNotFoundMessage, run["message"]!.GetValue<string>());
        Assert.True(signIn["ok"]!.GetValue<bool>());
        Assert.Equal("로그인 화면을 열었습니다.", signIn["message"]!.GetValue<string>());
        Assert.True(audio["ok"]!.GetValue<bool>());
        Assert.True(audio.ContainsKey("message"));
        Assert.Null(audio["message"]);
        Assert.True(mixer["ok"]!.GetValue<bool>());
        Assert.Equal(new JsonObject { ["ok"] = true }.ToJsonString(), autoSwitch.ToJsonString());
        Assert.Equal(new JsonObject { ["ok"] = true }.ToJsonString(), hosted.ToJsonString());
        Assert.Equal(new JsonObject { ["ok"] = true }.ToJsonString(), openApp.ToJsonString());
        Assert.Equal(
            new[]
            {
                "getState", $"runRule:{RuleId}", "otherAccountSignIn", "setAudio:True",
                "openVolumeMixer", "setAutoSwitch:False", "setHosted:True", "openApp",
            },
            handler.Calls.ToArray());
    }

    internal static BoardLinkState SampleState() => new(
        Ready: true,
        Paused: false,
        Rules: [new BoardLinkRule(RuleId, "아섭", "Ctrl + Alt + V")],
        Status: new BoardLinkStatus("아섭 · 대상 프로세스 실행 중", false),
        Audio: new BoardLinkAudio(Headset: true, AutoSwitch: true, SpeakerConfigured: true, HeadsetConfigured: false),
        Hosted: true);
}

/// <summary>받은 호출을 기록하고 정해 둔 결과를 돌려주는 가짜 보드 연동 처리기입니다.</summary>
internal sealed class RecordingBoardLinkHandler(BoardLinkState state) : IBoardLinkHandler
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];

    public BoardLinkState State { get; set; } = state;

    public Func<Guid, Task<BoardLinkActionResult>>? RunRule { get; set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    public Task<BoardLinkState> GetStateAsync()
    {
        Record("getState");
        return Task.FromResult(State);
    }

    public Task<BoardLinkActionResult> RunRuleAsync(Guid ruleId)
    {
        Record($"runRule:{ruleId}");
        return RunRule?.Invoke(ruleId)
            ?? Task.FromResult(new BoardLinkActionResult(false, BoardLinkProtocol.RuleNotFoundMessage));
    }

    public Task SetLaunchChoiceAsync(string choiceId)
    {
        Record($"setLaunchChoice:{choiceId}");
        return Task.CompletedTask;
    }

    public Task<BoardLinkActionResult> OtherAccountSignInAsync()
    {
        Record("otherAccountSignIn");
        return Task.FromResult(new BoardLinkActionResult(true, "로그인 화면을 열었습니다."));
    }

    public Task<BoardLinkActionResult> SetAudioAsync(bool headset)
    {
        Record($"setAudio:{headset}");
        return Task.FromResult(new BoardLinkActionResult(true));
    }

    public Task<BoardLinkActionResult> OpenVolumeMixerAsync()
    {
        Record("openVolumeMixer");
        return Task.FromResult(new BoardLinkActionResult(true));
    }

    public Task SetAutoSwitchAsync(bool enabled)
    {
        Record($"setAutoSwitch:{enabled}");
        return Task.CompletedTask;
    }

    public Task SetHostedAsync(bool hosted)
    {
        Record($"setHosted:{hosted}");
        return Task.CompletedTask;
    }

    public Task OpenAppAsync()
    {
        Record("openApp");
        return Task.CompletedTask;
    }

    private void Record(string call)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }
    }
}
