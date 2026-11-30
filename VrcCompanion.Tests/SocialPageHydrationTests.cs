using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VrcCompanion.Models;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The Social page builds its rows from the local log, which records user and world ids rather
/// than pictures and names. These pin the two reads that fill them in - the same /users and
/// /worlds answers the Recent Players and Activity pages already use - so a stranger is not a
/// letter and a visited world is not "Unknown world".
/// </summary>
public sealed class SocialPageHydrationTests
{
    [Fact]
    public async Task AStrangerWithNoRecordedPictureGetsTheirProfileIcon()
    {
        var viewModel = new SocialViewModel
        {
            PersonImageLookup = userId => Task.FromResult<string?>(
                userId == "usr_2" ? "https://example.test/icon.png" : null)
        };
        viewModel.People.Add(new SocialPersonRow(
            "usr_2", "Yousef", "Y", string.Empty, "30m", "4 sessions", 120));
        viewModel.SessionPeople.Add(new SocialSessionPersonRow(
            "usr_2", "Yousef", "Y", string.Empty, "30m"));

        await viewModel.HydratePeopleAsync(new[] { "usr_2" });

        Assert.Equal("https://example.test/icon.png", viewModel.People[0].AvatarUrl);
        Assert.Equal("https://example.test/icon.png", viewModel.SessionPeople[0].AvatarUrl);
        Assert.Equal("Y", viewModel.People[0].Initial);
        Assert.Equal("usr_2", viewModel.People[0].UserId);
    }

    [Fact]
    public async Task AWorldTheLogOnlyHadAnIdForIsNamedInTheListAndThePopup()
    {
        var stored = new List<VrcWorld>();
        var viewModel = new SocialViewModel
        {
            WorldLookup = worldId => Task.FromResult<VrcWorld?>(new VrcWorld
            {
                Id = worldId,
                Name = "Sauna",
                AuthorName = "Kawaii",
                ThumbnailImageUrl = "https://example.test/sauna.png"
            }),
            WorldResolved = stored.Add
        };
        var session = new SocialSessionRow(
            "wrld_a", "Unknown world", string.Empty, "Sat 28 Nov · 11:56", "26m",
            "1 person there", Array.Empty<SocialSessionPersonRow>());
        viewModel.Worlds.Add(new SocialWorldRow(
            "wrld_a", "Unknown world", string.Empty, "54h 27m", "88 visits", 120));
        viewModel.Sessions.Add(session);
        viewModel.OpenSessionCommand.Execute(session);

        await viewModel.HydrateWorldsAsync(new[] { "wrld_a" });

        Assert.Equal("Sauna", viewModel.Worlds[0].Name);
        Assert.Contains("sauna", viewModel.Worlds[0].ThumbnailUrl, StringComparison.Ordinal);
        Assert.Equal("Sauna", viewModel.SessionWorldName);
        Assert.Contains("sauna", viewModel.SessionWorldThumbnailUrl, StringComparison.Ordinal);
        Assert.Contains(stored, world => world.Id == "wrld_a" && world.Name == "Sauna");
    }

    [Fact]
    public async Task AVrchatRefusalKeepsTheInitialAndTheRecordedId()
    {
        var viewModel = new SocialViewModel
        {
            PersonImageLookup = _ => Task.FromResult<string?>(null),
            WorldLookup = _ => Task.FromResult<VrcWorld?>(null)
        };
        viewModel.People.Add(new SocialPersonRow(
            "usr_3", "Nayariri", "N", string.Empty, "17h", "34 sessions", 80));
        viewModel.Worlds.Add(new SocialWorldRow(
            "wrld_b", "Unknown world", string.Empty, "1h", "1 visit", 10));

        await viewModel.HydratePeopleAsync(new[] { "usr_3" });
        await viewModel.HydrateWorldsAsync(new[] { "wrld_b" });

        Assert.Equal(string.Empty, viewModel.People[0].AvatarUrl);
        Assert.Equal("N", viewModel.People[0].Initial);
        Assert.Equal("Unknown world", viewModel.Worlds[0].Name);
        Assert.Equal("wrld_b", viewModel.Worlds[0].WorldId);
    }
}
