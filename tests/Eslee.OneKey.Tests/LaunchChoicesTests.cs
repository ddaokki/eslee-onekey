using System.Text.Json;
using Eslee.OneKey.Core;
using Eslee.OneKey.Infrastructure.Windows;

namespace Eslee.OneKey.Tests;

public sealed class LaunchChoicesTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "missing")]
    [InlineData(false, "a")]
    public void UnselectedOrDisabledChoicesKeepTheRule(bool enabled, string? id)
    {
        var rule = new AutomationSettings { UseLaunchChoices = enabled };

        Assert.Same(rule, LaunchChoices.Resolve(rule, [new("a", "A", "--new", "new")], id));
    }

    [Theory]
    [InlineData("", "", "base")]
    [InlineData("--new", "new", "new")]
    public void SelectionOverridesArgumentsAndOnlyNonemptyWatchNames(
        string arguments, string watchName, string expectedWatchName)
    {
        var rule = new AutomationSettings
        {
            UseLaunchChoices = true,
            LaunchArguments = "--base",
            WatchProcessName = "base",
        };

        var resolved = LaunchChoices.Resolve(rule, [new("a", "A", arguments, watchName)], "a");

        Assert.Equal(rule with { LaunchArguments = arguments, WatchProcessName = expectedWatchName }, resolved);
    }

    [Fact]
    public async Task EachRunEntryPointReadsTheCurrentSelection()
    {
        var rule = new AutomationSettings
        {
            UseLaunchChoices = true,
            LaunchExecutablePath = "sample.exe",
            LaunchArguments = "--base",
            WatchProcessName = "base",
        };
        LaunchChoice[] choices = [new("a", "A", "--a", "first"), new("b", "B", "", "second")];
        string? selectedId = "a";
        var processes = new FakeProcessService();
        await using var engine = new AutomationEngine(rule, new FakeAudioService(), processes,
            new FakeVoiceClient([]), new FakeSessionStore(), new FakeClock(), new FakeLogger());
        var hotkey = new FakeHotkeyService();
        await using var coordinator = new AutomationCoordinator(rule, engine, new FakeHotkeyService(),
            new FakeProcessMonitor(), [new(rule, hotkey)], original => LaunchChoices.Resolve(original, choices, selectedId));
        await coordinator.InitializeAsync();

        await hotkey.RaiseAsync();
        Assert.Equal("first", engine.ActiveRule.WatchProcessName);
        selectedId = "b";
        Assert.Equal("first", engine.ActiveRule.WatchProcessName);
        await engine.KeepCurrentAndStopAsync();

        Assert.True(await coordinator.TriggerRuleAsync(rule.Id));
        Assert.Equal("second", engine.ActiveRule.WatchProcessName);
        await engine.KeepCurrentAndStopAsync();

        selectedId = null;
        await coordinator.StartCurrentRuleAsync();
        Assert.Equal("base", engine.ActiveRule.WatchProcessName);
        Assert.Equal(["--a", "", "--base"], processes.StartedArguments);
    }

    [Fact]
    public async Task SettingsStoreRoundTripsChoicesAndReadsOlderSettingsWithDefaults()
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        paths.EnsureDirectories();
        try
        {
            var store = new JsonSettingsStore(paths);
            await File.WriteAllTextAsync(paths.SettingsFile, """{"schemaVersion":5,"automations":[{}]}""");
            var old = await store.LoadAsync(CancellationToken.None);
            Assert.Empty(old.LaunchChoices);
            Assert.Null(old.SelectedLaunchChoiceId);
            Assert.False(Assert.Single(old.Automations).UseLaunchChoices);

            var choice = new LaunchChoice("a", "A", "", "sample");
            await store.SaveAsync(old with
            {
                LaunchChoices = [choice],
                SelectedLaunchChoiceId = choice.Id,
                Automations = [old.Automations[0] with { UseLaunchChoices = true }],
            }, CancellationToken.None);

            var loaded = await store.LoadAsync(CancellationToken.None);
            Assert.Equal(choice, Assert.Single(loaded.LaunchChoices));
            Assert.Equal(choice.Id, loaded.SelectedLaunchChoiceId);
            Assert.True(Assert.Single(loaded.Automations).UseLaunchChoices);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(paths.SettingsFile));
            Assert.Equal("a", json.RootElement.GetProperty("selectedLaunchChoiceId").GetString());
            Assert.Equal("", json.RootElement.GetProperty("launchChoices")[0].GetProperty("arguments").GetString());
            Assert.True(json.RootElement.GetProperty("automations")[0].GetProperty("useLaunchChoices").GetBoolean());
        }
        finally
        {
            Directory.Delete(paths.Root, recursive: true);
        }
    }
}
