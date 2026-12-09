using System.Text.Json.Nodes;
using Eslee.OneKey.Core;
using Eslee.OneKey.Infrastructure.Windows;
using System.IO.Pipes;
using System.Text;

namespace Eslee.OneKey.Tests;

public sealed class BoardLinkLaunchChoiceTests
{
    [Fact]
    public void ParsesSelectionRequest()
    {
        var parsed = BoardLinkProtocol.Parse("""{"v":1,"id":7,"type":"setLaunchChoice","choiceId":"a-1"}""");

        Assert.Equal(new BoardLinkSetLaunchChoiceRequest(7, "a-1"), parsed.Request);
        Assert.Null(parsed.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"choiceId\":7")]
    [InlineData(",\"choiceId\":\"A\"")]
    [InlineData(",\"choiceId\":\"a b\"")]
    [InlineData(",\"choiceId\":\"a\\n\"")]
    [InlineData(",\"choiceId\":\"123456789012345678901234567890123\"")]
    public void RejectsMissingOrMalformedChoiceIds(string fields)
    {
        var parsed = BoardLinkProtocol.Parse("""{"v":1,"id":7,"type":"setLaunchChoice" """ + fields + "}");

        Assert.Equal(7, parsed.Id);
        Assert.Null(parsed.Request);
        Assert.Equal(BoardLinkProtocol.InvalidRequestMessage, parsed.Error);
    }

    [Fact]
    public void StateContainsOnlyPublicChoiceFieldsAndCapsTheListAtEight()
    {
        var state = new BoardLinkState(true, false, [new(Guid.NewGuid(), "Rule", "F1", true)],
            new(null, false), new(null, false, false, false), false)
        {
            LaunchChoices = Enumerable.Range(1, 9).Select(i => new BoardLinkLaunchChoice($"a-{i}", $"Choice {i}")).ToArray(),
            SelectedLaunchChoiceId = "a-9",
        };

        var json = BoardLinkProtocol.StateToJson(state);
        var choices = Assert.IsType<JsonArray>(json["launchChoices"]);
        Assert.Equal(8, choices.Count);
        Assert.Equal(2, Assert.IsType<JsonObject>(choices[0]).Count);
        Assert.Equal("a-1", choices[0]!["id"]!.GetValue<string>());
        Assert.Equal("Choice 1", choices[0]!["name"]!.GetValue<string>());
        Assert.True(json["rules"]![0]!["usesLaunchChoices"]!.GetValue<bool>());
        Assert.True(json.ContainsKey("selectedLaunchChoiceId"));
        Assert.Null(json["selectedLaunchChoiceId"]);

        var selected = state with { SelectedLaunchChoiceId = "a-1" };
        Assert.NotEqual(state, selected);
        Assert.Equal("a-1", BoardLinkProtocol.StateToJson(selected)["selectedLaunchChoiceId"]!.GetValue<string>());
    }

    [Fact]
    public async Task PipeRepliesBeforePushingAndRejectsUnknownChoices()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipeName = $"eslee.OneKey.Test.{Guid.NewGuid():N}";
        using var server = new BoardLinkServer(pipeName, new ChoiceHandler(), "v0.0.0", (_, _) => { }, (_, _) => { });
        server.Start();
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token);
        using var reader = new StreamReader(client, leaveOpen: true);

        await client.WriteAsync(Encoding.UTF8.GetBytes(
            """{"v":1,"id":7,"type":"setLaunchChoice","choiceId":"a"}""" + "\n"), timeout.Token);
        var response = JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"v":1,"id":7,"ok":true,"result":{}}"""), response));

        var push = JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!)!;
        Assert.Equal("state", push["type"]!.GetValue<string>());
        Assert.Equal("a", push["state"]!["selectedLaunchChoiceId"]!.GetValue<string>());

        await client.WriteAsync(Encoding.UTF8.GetBytes(
            """{"v":1,"id":8,"type":"setLaunchChoice","choiceId":"b"}""" + "\n"), timeout.Token);
        var error = JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"v":1,"id":8,"ok":false,"error":"실행 선택지를 찾지 못했습니다."}"""), error));
    }

    private sealed class ChoiceHandler : IBoardLinkHandler
    {
        private string? _selection;

        public Task<BoardLinkState> GetStateAsync() => Task.FromResult(
            new BoardLinkState(true, false, [], new(null, false), new(null, false, false, false), false)
            {
                LaunchChoices = [new("a", "A")],
                SelectedLaunchChoiceId = _selection,
            });

        public Task SetLaunchChoiceAsync(string choiceId)
        {
            if (choiceId != "a")
            {
                throw new BoardLinkRequestException(BoardLinkProtocol.LaunchChoiceNotFoundMessage);
            }

            _selection = choiceId;
            return Task.CompletedTask;
        }

        public Task<BoardLinkActionResult> RunRuleAsync(Guid ruleId) => throw new NotSupportedException();
        public Task<BoardLinkActionResult> OtherAccountSignInAsync() => throw new NotSupportedException();
        public Task<BoardLinkActionResult> SetAudioAsync(bool headset) => throw new NotSupportedException();
        public Task<BoardLinkActionResult> OpenVolumeMixerAsync() => throw new NotSupportedException();
        public Task SetAutoSwitchAsync(bool enabled) => throw new NotSupportedException();
        public Task SetHostedAsync(bool hosted) => throw new NotSupportedException();
        public Task OpenAppAsync() => throw new NotSupportedException();
    }
}
