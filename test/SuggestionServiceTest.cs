using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class SuggestionServiceTest
{
    [Test]
    public void ValidateResponse_CanonicalizesChannelsAndDeduplicatesByItemId()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var items = new List<BaseItem>
        {
            new Movie { Id = firstId, Name = "Same title" },
            new Movie { Id = secondId, Name = "Same title" },
        };
        var channels = new List<CustomChannelDefinition>
        {
            new() { Name = "Kids & Family" },
        };
        var response = $$"""
            {
              "suggestions": [
                { "itemId": "{{firstId:D}}", "channelName": "kids & family", "reason": "First" },
                { "itemId": "{{firstId:N}}", "channelName": "Kids & Family", "reason": "Duplicate" },
                { "itemId": "{{secondId:N}}", "channelName": " KIDS & FAMILY ", "reason": "Second" },
                { "itemId": "not-an-id", "channelName": "Kids & Family", "reason": "Invalid" }
              ]
            }
            """;

        var suggestions = SuggestionService.ValidateResponse(response, channels, items);

        Assert.That(suggestions, Has.Count.EqualTo(2));
        Assert.That(suggestions.Select(s => s.ItemId), Is.EquivalentTo(new[] { firstId.ToString("N"), secondId.ToString("N") }));
        Assert.That(suggestions.Select(s => s.ChannelName), Is.All.EqualTo("Kids & Family"));
        Assert.That(suggestions.Select(s => s.ItemName), Is.All.EqualTo("Same title"), "Distinct IDs with the same title must remain distinct");
    }

    [Test]
    public void ValidateResponse_RejectsUnknownItemsAndChannels()
    {
        var item = new Movie { Id = Guid.NewGuid(), Name = "Known" };
        var response = $$"""
            {
              "suggestions": [
                { "itemId": "{{item.Id:N}}", "channelName": "Invented", "reason": "No" },
                { "itemId": "{{Guid.NewGuid():N}}", "channelName": "Known Channel", "reason": "No" }
              ]
            }
            """;

        var suggestions = SuggestionService.ValidateResponse(
            response,
            new[] { new CustomChannelDefinition { Name = "Known Channel" } },
            new BaseItem[] { item });

        Assert.That(suggestions, Is.Empty);
    }

    [Test]
    public void BuildUserMessage_CapsOutboundMetadataLengths()
    {
        var item = new Movie
        {
            Id = Guid.NewGuid(),
            Name = new string('t', SuggestionService.MaxItemNameLength + 20),
            Genres = Enumerable.Range(0, SuggestionService.MaxGenresPerItem + 3)
                .Select(i => new string('g', SuggestionService.MaxGenreLength + i))
                .ToArray(),
        };
        var channel = new CustomChannelDefinition
        {
            Name = new string('c', SuggestionService.MaxChannelNameLength + 20),
        };

        using var message = JsonDocument.Parse(SuggestionService.BuildUserMessage(
            new[] { channel },
            new BaseItem[] { item }));
        var root = message.RootElement;
        var outboundItem = root.GetProperty("unassignedItems")[0];

        Assert.That(root.GetProperty("customChannels")[0].GetString(), Has.Length.EqualTo(SuggestionService.MaxChannelNameLength));
        Assert.That(outboundItem.GetProperty("name").GetString(), Has.Length.EqualTo(SuggestionService.MaxItemNameLength));
        Assert.That(outboundItem.GetProperty("genres").GetArrayLength(), Is.EqualTo(SuggestionService.MaxGenresPerItem));
        Assert.That(outboundItem.GetProperty("genres")[0].GetString(), Has.Length.EqualTo(SuggestionService.MaxGenreLength));
    }

    [Test]
    public void Batch_UsesTheConfiguredBound()
    {
        var items = Enumerable.Range(0, (SuggestionService.ItemsPerBatch * 2) + 1).ToList();

        var batches = SuggestionService.Batch(items, SuggestionService.ItemsPerBatch);

        Assert.That(batches.Select(batch => batch.Count), Is.EqualTo(new[]
        {
            SuggestionService.ItemsPerBatch,
            SuggestionService.ItemsPerBatch,
            1,
        }));
    }

    [Test]
    public async Task Start_RejectsASecondConcurrentJobAndCancellationIsObservable()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new SuggestionService(
            async (_, cancellationToken) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return new List<ChannelSuggestion>();
            },
            NullLogger<SuggestionService>.Instance);

        var first = service.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var duplicate = service.Start();

        Assert.That(first.Started, Is.True);
        Assert.That(duplicate.Started, Is.False);
        Assert.That(duplicate.Job.JobId, Is.EqualTo(first.Job.JobId));
        Assert.That(service.Cancel(first.Job.JobId), Is.True);

        var terminal = await WaitForTerminalResult(service, first.Job.JobId);
        Assert.That(terminal.Status, Is.EqualTo(SuggestionJobStatus.Cancelled));
    }

    [Test]
    public async Task ProgressAndResults_ArePublishedAsSnapshots()
    {
        var suggestion = new ChannelSuggestion { ItemId = Guid.NewGuid().ToString("N") };
        using var service = new SuggestionService(
            (report, _) =>
            {
                report(new SuggestionService.SuggestionProgress(10, 20, 1, 2, 4000, 1000, true));
                return Task.FromResult(new List<ChannelSuggestion> { suggestion });
            },
            NullLogger<SuggestionService>.Instance);

        var start = service.Start();
        var terminal = await WaitForTerminalResult(service, start.Job.JobId);

        Assert.That(terminal.Status, Is.EqualTo(SuggestionJobStatus.Done));
        Assert.That(terminal.Suggestions, Has.Count.EqualTo(1));
        Assert.That(terminal.ProcessedItems, Is.EqualTo(10));
        Assert.That(terminal.TotalItems, Is.EqualTo(20));
        Assert.That(terminal.EstimatedInputTokens, Is.EqualTo(1000));
        Assert.That(terminal.WasTruncated, Is.True);

        terminal.Suggestions.Clear();
        Assert.That(service.GetResult(start.Job.JobId)!.Suggestions, Has.Count.EqualTo(1));
    }

    private static async Task<SuggestionJobResult> WaitForTerminalResult(
        SuggestionService service,
        Guid jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var result = service.GetResult(jobId)!;
            if (result.Status != SuggestionJobStatus.Running)
            {
                return result;
            }

            await Task.Delay(10, timeout.Token);
        }
    }
}
