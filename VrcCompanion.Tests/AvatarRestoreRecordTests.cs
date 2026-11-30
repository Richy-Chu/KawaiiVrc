using System.Collections.Generic;
using System.Text.Json;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The backup remembers that an avatar was restored onto an account. That note outlived a
/// copy deleted on VRChat's own website or in the game, so the entry kept saying "already
/// restored" and the restore refused to make a fresh one. A restore now records which avatar
/// it made, so the account's own list can say whether it is still there.
/// </summary>
public sealed class AvatarRestoreRecordTests
{
    [Fact]
    public void ARestoreRemembersWhichAvatarItMadeThere()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        backup.Avatars.Add(entry);

        Assert.True(AvatarBackupService.MarkRestoredOn(
            backup, "avtr_old", "usr_chebe", "avtr_made", writeIndex: false));

        Assert.True(entry.WasRestoredOn("usr_chebe"));
        Assert.Equal("avtr_made", entry.RestoredCopyOn("usr_chebe"));
        Assert.Null(entry.RestoredCopyOn("usr_other"));

        // It has to survive a save/load of the index, or the next launch forgets it.
        var roundTrip = JsonSerializer.Deserialize<UploadedAvatarBackup>(JsonSerializer.Serialize(backup))!;
        Assert.Equal("avtr_made", roundTrip.Avatars[0].RestoredCopyOn("usr_chebe"));
    }

    [Fact]
    public void ClearingTheRestoreForgetsTheCopyToo()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        backup.Avatars.Add(entry);
        AvatarBackupService.MarkRestoredOn(backup, "avtr_old", "usr_chebe", "avtr_made", writeIndex: false);

        // The copy was the only thing recorded, and clearing still has to say it did something.
        entry.ReuploadedOn.Clear();
        Assert.True(AvatarBackupService.ClearRestoredOn(backup, "avtr_old", "usr_chebe", writeIndex: false));

        Assert.Null(entry.RestoredCopyOn("usr_chebe"));
    }

    [Fact]
    public void DeletingTheRestoredCopyInTheAppClearsItsNote()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        backup.Avatars.Add(entry);
        AvatarBackupService.MarkRestoredOn(backup, "avtr_old", "usr_chebe", "avtr_made", writeIndex: false);

        // The deleted avatar carries the id the restore made, not the saved entry's id.
        Assert.True(AvatarBackupService.ClearRestoredOn(
            backup, "avtr_made", "usr_chebe", "55-_uwu", writeIndex: false));

        Assert.False(entry.WasRestoredOn("usr_chebe"));
    }

    [Fact]
    public void DeletingByItsNameClearsANoteWrittenBeforeCopiesWereRecorded()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        backup.Avatars.Add(entry);
        AvatarBackupService.MarkRestoredOn(backup, "avtr_old", "usr_chebe", writeIndex: false);

        Assert.True(AvatarBackupService.ClearRestoredOn(
            backup, "avtr_unknown", "usr_chebe", "55-_uwu", writeIndex: false));

        Assert.False(entry.WasRestoredOn("usr_chebe"));
    }

    [Fact]
    public void ACopyDeletedOutsideTheAppIsSeenAsGone()
    {
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        entry.RestoredCopies["usr_chebe"] = "avtr_made";

        var withoutIt = (new HashSet<string> { "avtr_other" }, new HashSet<string> { "sweets" });
        var withIt = (new HashSet<string> { "avtr_made" }, new HashSet<string> { "55-_uwu" });

        Assert.True(MainViewModel.RestoredCopyIsGone(entry, "55-_uwu", "usr_chebe", withoutIt));
        Assert.False(MainViewModel.RestoredCopyIsGone(entry, "55-_uwu", "usr_chebe", withIt));
    }

    [Fact]
    public void AnEntryFromBeforeCopiesWereRecordedFallsBackToTheName()
    {
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };

        var renamedAway = (new HashSet<string> { "avtr_other" }, new HashSet<string> { "sweets" });
        var stillThere = (new HashSet<string>(), new HashSet<string> { "55-_uwu" });

        Assert.True(MainViewModel.RestoredCopyIsGone(entry, "55-_uwu", "usr_chebe", renamedAway));
        Assert.False(MainViewModel.RestoredCopyIsGone(entry, "55-_uwu", "usr_chebe", stillThere));
    }

    [Fact]
    public void AThrottledAccountListNeverCountsAsADelete()
    {
        // No trustworthy list: the backup's note stands, so a short read cannot make duplicates.
        var entry = new UploadedAvatarSnapshot { Id = "avtr_old", Name = "55-_uwu" };
        entry.RestoredCopies["usr_chebe"] = "avtr_made";

        Assert.False(MainViewModel.RestoredCopyIsGone(entry, "55-_uwu", "usr_chebe", null));
    }
}
