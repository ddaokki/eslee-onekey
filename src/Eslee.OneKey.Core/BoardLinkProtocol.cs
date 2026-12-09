using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Eslee.OneKey.Core;

/// <summary>위젯 보드 카드에 보여 줄 자동화 버튼 하나입니다. 바탕화면 버튼 창과 같은 값입니다.</summary>
public sealed record BoardLinkRule(Guid Id, string Name, string Hotkey, bool UsesLaunchChoices = false);

public sealed record BoardLinkLaunchChoice(string Id, string Name);

/// <summary>바탕화면 버튼 창의 상태 줄과 같은 문구입니다. 비어 있으면 Text가 null입니다.</summary>
public sealed record BoardLinkStatus(string? Text, bool IsError);

/// <summary>
/// 오디오 버튼 창의 상태입니다. Headset은 현재 기본 출력이 헤드셋이면 true, 스피커면 false,
/// 둘 다 아니거나 읽지 못하면 null입니다.
/// </summary>
public sealed record BoardLinkAudio(bool? Headset, bool AutoSwitch, bool SpeakerConfigured, bool HeadsetConfigured);

/// <summary>
/// 위젯 보드에 보내는 OneKey 상태 한 장입니다. 같은 내용이면 다시 보내지 않도록
/// 규칙 목록까지 값으로 비교합니다.
/// </summary>
public sealed record BoardLinkState(
    bool Ready,
    bool Paused,
    IReadOnlyList<BoardLinkRule> Rules,
    BoardLinkStatus Status,
    BoardLinkAudio Audio,
    bool Hosted)
{
    public IReadOnlyList<BoardLinkLaunchChoice> LaunchChoices { get; init; } = [];
    public string? SelectedLaunchChoiceId { get; init; }

    public bool Equals(BoardLinkState? other) =>
        other is not null &&
        Ready == other.Ready &&
        Paused == other.Paused &&
        Hosted == other.Hosted &&
        Status == other.Status &&
        Audio == other.Audio &&
        Rules.SequenceEqual(other.Rules) &&
        SelectedLaunchChoiceId == other.SelectedLaunchChoiceId &&
        LaunchChoices.SequenceEqual(other.LaunchChoices);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Ready);
        hash.Add(Paused);
        hash.Add(Hosted);
        hash.Add(Status);
        hash.Add(Audio);
        foreach (var rule in Rules)
        {
            hash.Add(rule);
        }
        hash.Add(SelectedLaunchChoiceId);
        foreach (var choice in LaunchChoices)
        {
            hash.Add(choice);
        }

        return hash.ToHashCode();
    }
}

/// <summary>버튼 동작의 결과입니다. 실패 문구는 바탕화면 버튼 창이 보여 주는 문구와 같습니다.</summary>
public sealed record BoardLinkActionResult(bool Ok, string? Message = null);

/// <summary>보드가 보낸 요청입니다. Id는 응답을 짝지을 때 그대로 돌려줍니다.</summary>
public abstract record BoardLinkRequest(int Id, string Type);

public sealed record BoardLinkHelloRequest(int Id) : BoardLinkRequest(Id, BoardLinkProtocol.HelloType);

public sealed record BoardLinkGetStateRequest(int Id) : BoardLinkRequest(Id, BoardLinkProtocol.GetStateType);

public sealed record BoardLinkRunRuleRequest(int Id, Guid RuleId) : BoardLinkRequest(Id, BoardLinkProtocol.RunRuleType);

public sealed record BoardLinkSetLaunchChoiceRequest(int Id, string ChoiceId)
    : BoardLinkRequest(Id, BoardLinkProtocol.SetLaunchChoiceType);

public sealed class BoardLinkRequestException(string message) : Exception(message)
{
}

public sealed record BoardLinkOtherAccountSignInRequest(int Id)
    : BoardLinkRequest(Id, BoardLinkProtocol.OtherAccountSignInType);

public sealed record BoardLinkSetAudioRequest(int Id, bool Headset) : BoardLinkRequest(Id, BoardLinkProtocol.SetAudioType);

public sealed record BoardLinkOpenVolumeMixerRequest(int Id)
    : BoardLinkRequest(Id, BoardLinkProtocol.OpenVolumeMixerType);

public sealed record BoardLinkSetAutoSwitchRequest(int Id, bool Enabled)
    : BoardLinkRequest(Id, BoardLinkProtocol.SetAutoSwitchType);

public sealed record BoardLinkSetHostedRequest(int Id, bool Hosted) : BoardLinkRequest(Id, BoardLinkProtocol.SetHostedType);

public sealed record BoardLinkOpenAppRequest(int Id) : BoardLinkRequest(Id, BoardLinkProtocol.OpenAppType);

/// <summary>
/// 한 줄을 해석한 결과입니다. 성공하면 Request가 있고, 실패하면 Error에 보낼 문구가 있습니다.
/// Id는 실패했더라도 읽을 수 있었으면 채워 두어 응답을 짝지을 수 있게 합니다.
/// CloseConnection이 true면 응답 없이 연결을 끊어야 합니다.
/// </summary>
public sealed record BoardLinkParseResult(BoardLinkRequest? Request, int? Id, string? Error, bool CloseConnection = false);

/// <summary>
/// 보드 연동 요청을 처리하는 쪽입니다. 앱은 UI 스레드로 넘겨 바탕화면 버튼과 같은 메서드를
/// 부릅니다. 호출은 백그라운드 스레드에서 들어옵니다.
/// </summary>
public interface IBoardLinkHandler
{
    Task<BoardLinkState> GetStateAsync();

    Task<BoardLinkActionResult> RunRuleAsync(Guid ruleId);

    Task SetLaunchChoiceAsync(string choiceId);

    Task<BoardLinkActionResult> OtherAccountSignInAsync();

    /// <summary>원격 호출에서는 장치가 비어 있어도 설정 창을 열지 않고 실패 문구만 돌려줍니다.</summary>
    Task<BoardLinkActionResult> SetAudioAsync(bool headset);

    Task<BoardLinkActionResult> OpenVolumeMixerAsync();

    Task SetAutoSwitchAsync(bool enabled);

    /// <summary>보드가 버튼을 대신 보여 주는 동안 자체 버튼 창을 닫습니다. 저장된 설정은 바꾸지 않습니다.</summary>
    Task SetHostedAsync(bool hosted);

    Task OpenAppAsync();
}

/// <summary>
/// eslee OneKey board link 프로토콜 v1입니다. 사용자별 Named Pipe 위에서 UTF-8 NDJSON 한 줄에
/// JSON 객체 하나를 주고받습니다. 와이어 규약은 robo-briefing 위젯 보드의 onekeyLink와
/// 같아야 합니다. 토큰, 세션 경로, Discord 비밀 값은 절대 싣지 않습니다.
/// </summary>
public static partial class BoardLinkProtocol
{
    public const int Version = 1;

    /// <summary>한 줄의 최대 길이(UTF-8 바이트)입니다. 넘으면 연결을 끊습니다.</summary>
    public const int MaxLineBytes = 64 * 1024;

    public const string AppName = "eslee OneKey";
    public const string PipeNamePrefix = "eslee.OneKey.Board.v1.";

    public const string HelloType = "hello";
    public const string GetStateType = "getState";
    public const string RunRuleType = "runRule";
    public const string SetLaunchChoiceType = "setLaunchChoice";
    public const string OtherAccountSignInType = "otherAccountSignIn";
    public const string SetAudioType = "setAudio";
    public const string OpenVolumeMixerType = "openVolumeMixer";
    public const string SetAutoSwitchType = "setAutoSwitch";
    public const string SetHostedType = "setHosted";
    public const string OpenAppType = "openApp";
    public const string StatePushType = "state";

    public const string UnknownRequestMessage = "알 수 없는 요청입니다.";
    public const string InvalidRequestMessage = "요청 형식이 올바르지 않습니다.";
    public const string RuleNotFoundMessage = "켜 둔 자동화를 찾지 못했습니다.";
    public const string RequestFailedMessage = "요청을 처리하지 못했습니다.";
    public const string LaunchChoiceNotFoundMessage = "실행 선택지를 찾지 못했습니다.";

    private const int MaxLaunchChoices = 8;
    private const int MaxLaunchChoiceNameLength = 40;

    [GeneratedRegex(@"\A[a-z0-9-]{1,32}\z")]
    private static partial Regex LaunchChoiceIdPattern();

    public static BoardLinkLaunchChoice[] LimitLaunchChoices(IEnumerable<BoardLinkLaunchChoice> choices) =>
        choices
            .Where(choice => choice.Id is not null && LaunchChoiceIdPattern().IsMatch(choice.Id) &&
                choice.Name is { Length: > 0 and <= MaxLaunchChoiceNameLength })
            .DistinctBy(choice => choice.Id)
            .Take(MaxLaunchChoices)
            .ToArray();

    public static string BuildDefaultPipeName() => BuildPipeName(Environment.UserName);

    /// <summary>
    /// 사용자 이름을 그대로 붙입니다. Node 쪽은 os.userInfo().username으로 같은 이름을 만듭니다.
    /// 다른 사용자는 PipeOptions.CurrentUserOnly 때문에 이름을 알아도 연결할 수 없습니다.
    /// </summary>
    public static string BuildPipeName(string userName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        return PipeNamePrefix + userName;
    }

    public static BoardLinkParseResult Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
        {
            return new BoardLinkParseResult(null, null, InvalidRequestMessage, CloseConnection: true);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return Invalid(null);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid(null);
            }

            int? id = root.TryGetProperty("id", out var idElement) &&
                idElement.ValueKind == JsonValueKind.Number &&
                idElement.TryGetInt32(out var parsedId)
                    ? parsedId
                    : null;
            if (id is not int requestId ||
                !root.TryGetProperty("v", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number ||
                !versionElement.TryGetInt32(out var version) ||
                version != Version ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                return Invalid(id);
            }

            BoardLinkRequest? request;
            switch (typeElement.GetString())
            {
                case HelloType:
                    request = new BoardLinkHelloRequest(requestId);
                    break;
                case GetStateType:
                    request = new BoardLinkGetStateRequest(requestId);
                    break;
                case RunRuleType:
                    request = TryGetGuid(root, "ruleId", out var ruleId)
                        ? new BoardLinkRunRuleRequest(requestId, ruleId)
                        : null;
                    break;
                case SetLaunchChoiceType:
                    request = root.TryGetProperty("choiceId", out var choiceElement) &&
                        choiceElement.ValueKind == JsonValueKind.String &&
                        choiceElement.GetString() is { } choiceId &&
                        LaunchChoiceIdPattern().IsMatch(choiceId)
                            ? new BoardLinkSetLaunchChoiceRequest(requestId, choiceId)
                            : null;
                    break;
                case OtherAccountSignInType:
                    request = new BoardLinkOtherAccountSignInRequest(requestId);
                    break;
                case SetAudioType:
                    request = TryGetBoolean(root, "headset", out var headset)
                        ? new BoardLinkSetAudioRequest(requestId, headset)
                        : null;
                    break;
                case OpenVolumeMixerType:
                    request = new BoardLinkOpenVolumeMixerRequest(requestId);
                    break;
                case SetAutoSwitchType:
                    request = TryGetBoolean(root, "enabled", out var enabled)
                        ? new BoardLinkSetAutoSwitchRequest(requestId, enabled)
                        : null;
                    break;
                case SetHostedType:
                    request = TryGetBoolean(root, "hosted", out var hosted)
                        ? new BoardLinkSetHostedRequest(requestId, hosted)
                        : null;
                    break;
                case OpenAppType:
                    request = new BoardLinkOpenAppRequest(requestId);
                    break;
                default:
                    return new BoardLinkParseResult(null, requestId, UnknownRequestMessage);
            }

            return request is null ? Invalid(requestId) : new BoardLinkParseResult(request, requestId, null);
        }
    }

    /// <summary>요청을 처리기에 넘기고 응답의 result 부분을 만듭니다. 처리기 예외는 그대로 올립니다.</summary>
    public static async Task<JsonObject> DispatchAsync(
        BoardLinkRequest request,
        IBoardLinkHandler handler,
        string appVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(handler);
        switch (request)
        {
            case BoardLinkHelloRequest:
                return new JsonObject
                {
                    ["app"] = AppName,
                    ["version"] = appVersion,
                    ["protocol"] = Version,
                };
            case BoardLinkGetStateRequest:
                return StateToJson(await handler.GetStateAsync().WaitAsync(cancellationToken).ConfigureAwait(false));
            case BoardLinkRunRuleRequest runRule:
                return ActionToJson(
                    await handler.RunRuleAsync(runRule.RuleId).WaitAsync(cancellationToken).ConfigureAwait(false));
            case BoardLinkSetLaunchChoiceRequest setLaunchChoice:
                await handler.SetLaunchChoiceAsync(setLaunchChoice.ChoiceId).WaitAsync(cancellationToken).ConfigureAwait(false);
                return new JsonObject();
            case BoardLinkOtherAccountSignInRequest:
                return ActionToJson(
                    await handler.OtherAccountSignInAsync().WaitAsync(cancellationToken).ConfigureAwait(false));
            case BoardLinkSetAudioRequest setAudio:
                return ActionToJson(
                    await handler.SetAudioAsync(setAudio.Headset).WaitAsync(cancellationToken).ConfigureAwait(false));
            case BoardLinkOpenVolumeMixerRequest:
                return ActionToJson(
                    await handler.OpenVolumeMixerAsync().WaitAsync(cancellationToken).ConfigureAwait(false));
            case BoardLinkSetAutoSwitchRequest setAutoSwitch:
                await handler.SetAutoSwitchAsync(setAutoSwitch.Enabled).WaitAsync(cancellationToken).ConfigureAwait(false);
                return OkOnly();
            case BoardLinkSetHostedRequest setHosted:
                await handler.SetHostedAsync(setHosted.Hosted).WaitAsync(cancellationToken).ConfigureAwait(false);
                return OkOnly();
            case BoardLinkOpenAppRequest:
                await handler.OpenAppAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                return OkOnly();
            default:
                throw new ArgumentOutOfRangeException(nameof(request), request.Type, "지원하지 않는 요청 형식입니다.");
        }
    }

    public static string SerializeResult(int id, JsonNode? result) =>
        new JsonObject
        {
            ["v"] = Version,
            ["id"] = id,
            ["ok"] = true,
            ["result"] = result,
        }.ToJsonString();

    public static string SerializeError(int? id, string error) =>
        new JsonObject
        {
            ["v"] = Version,
            ["id"] = id,
            ["ok"] = false,
            ["error"] = error,
        }.ToJsonString();

    public static string SerializeStatePush(BoardLinkState state) =>
        new JsonObject
        {
            ["v"] = Version,
            ["type"] = StatePushType,
            ["state"] = StateToJson(state),
        }.ToJsonString();

    public static JsonObject StateToJson(BoardLinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var rules = new JsonArray();
        foreach (var rule in state.Rules)
        {
            rules.Add(new JsonObject
            {
                ["id"] = rule.Id.ToString("D"),
                ["name"] = rule.Name,
                ["hotkey"] = rule.Hotkey,
                ["usesLaunchChoices"] = rule.UsesLaunchChoices,
            });
        }

        var publicChoices = LimitLaunchChoices(state.LaunchChoices);
        var choices = new JsonArray();
        foreach (var choice in publicChoices)
        {
            choices.Add(new JsonObject { ["id"] = choice.Id, ["name"] = choice.Name });
        }

        return new JsonObject
        {
            ["launchChoices"] = choices,
            ["selectedLaunchChoiceId"] = publicChoices.Any(choice => choice.Id == state.SelectedLaunchChoiceId)
                ? state.SelectedLaunchChoiceId
                : null,
            ["ready"] = state.Ready,
            ["paused"] = state.Paused,
            ["rules"] = rules,
            ["status"] = new JsonObject
            {
                ["text"] = state.Status.Text,
                ["isError"] = state.Status.IsError,
            },
            ["audio"] = new JsonObject
            {
                ["headset"] = state.Audio.Headset,
                ["autoSwitch"] = state.Audio.AutoSwitch,
                ["speakerConfigured"] = state.Audio.SpeakerConfigured,
                ["headsetConfigured"] = state.Audio.HeadsetConfigured,
            },
            ["hosted"] = state.Hosted,
        };
    }

    private static JsonObject ActionToJson(BoardLinkActionResult result) =>
        new()
        {
            ["ok"] = result.Ok,
            ["message"] = result.Message,
        };

    private static JsonObject OkOnly() => new() { ["ok"] = true };

    private static BoardLinkParseResult Invalid(int? id) => new(null, id, InvalidRequestMessage);

    private static bool TryGetBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out var element) ||
            element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    private static bool TryGetGuid(JsonElement root, string name, out Guid value)
    {
        value = Guid.Empty;
        return root.TryGetProperty(name, out var element) &&
            element.ValueKind == JsonValueKind.String &&
            Guid.TryParse(element.GetString(), out value);
    }
}
