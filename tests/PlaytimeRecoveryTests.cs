using System.Text.Json;
using Xunit;

namespace Relay.Tests;

public sealed class PlaytimeRecoveryTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("relay-recovery-");
    private string FilePath => Path.Combine(folder.FullName, "playtime.json");
    private string Backup => FilePath + ".bak";
    private string Pending => FilePath + ".tmp";
    private static readonly TimeSpan Previous = TimeSpan.FromHours(128) + TimeSpan.FromTicks(1234567);
    private static readonly TimeSpan Next = Previous + TimeSpan.FromSeconds(10);

    public void Dispose() => folder.Delete(recursive: true);

    private static void Put(string path, TimeSpan total) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new { Total = total }));

    private static TimeSpan Read(string path) =>
        JsonSerializer.Deserialize<Dictionary<string, TimeSpan>>(File.ReadAllText(path))!["Total"];

    [Fact]
    public void FirstSaveAndLegacyFileBothGetABackupThenRotateIt()
    {
        var store = new PlaytimeStore(FilePath);
        store.Save(Previous);
        Assert.Equal(Previous, Read(Backup));
        File.Delete(Backup);
        var upgraded = new PlaytimeStore(FilePath);
        Assert.False(upgraded.Recovered);
        Assert.Equal(Previous, Read(Backup));
        upgraded.Save(Next);
        Assert.Equal(Previous, Read(Backup));
        Assert.Equal(Next, Read(FilePath));
        Assert.False(File.Exists(Pending));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoversMissingOrZeroFilledPrimaryAndKeepsCounting(bool damaged)
    {
        Put(Backup, Previous);
        if (damaged) File.WriteAllBytes(FilePath, new byte[28]);
        var store = new PlaytimeStore(FilePath);
        Assert.True(store.Recovered);
        Assert.Equal(Previous, store.SavedTotal);
        Assert.Equal(Previous, Read(FilePath));
        Assert.Equal(Previous, Read(Backup));
        if (damaged)
        {
            var archived = Assert.Single(folder.GetFiles("playtime.json.corrupt-*"));
            Assert.Equal(new byte[28], File.ReadAllBytes(archived.FullName));
        }
        store.Save(Next);
        Assert.Equal(Previous, Read(Backup));
        Assert.Equal(Next, new PlaytimeStore(FilePath).SavedTotal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UsesCompletePendingCheckpointEvenIfPrimaryStillExists(bool existing)
    {
        if (existing) Put(FilePath, Previous);
        Put(Pending, Next);
        var store = new PlaytimeStore(FilePath);
        Assert.True(store.Recovered);
        Assert.Equal(Next, store.SavedTotal);
        Assert.Equal(Next, Read(FilePath));
        Assert.False(File.Exists(Pending));
        Assert.Equal(Next, new PlaytimeStore(FilePath).SavedTotal);
    }

    [Fact]
    public void IgnoresTruncatedPendingAndRebuildsInvalidBackup()
    {
        Put(FilePath, Next);
        File.WriteAllText(Pending, "{\"Total\":\"00:00:");
        File.WriteAllText(Backup, "{}");
        var store = new PlaytimeStore(FilePath);
        Assert.False(store.Recovered);
        Assert.Equal(Next, store.SavedTotal);
        Assert.Equal(Next, Read(Backup));
        Assert.Equal(2, folder.GetFiles("*.corrupt-*").Length);
    }

    [Fact]
    public void UsesLargestValidDurationWithoutAddingCopiesOrDependingOnTimestamps()
    {
        Put(Backup, Next);
        Put(Pending, Previous);
        Put(FilePath, Previous);
        Assert.Equal(Next, new PlaytimeStore(FilePath).SavedTotal);
        Assert.Equal(Next, Read(FilePath));
        Assert.Equal(Next, Read(Backup));
    }

    [Fact]
    public void FailedCheckpointDoesNotAdvanceTheCounterOrLoseThePreviousFiles()
    {
        var store = new PlaytimeStore(FilePath);
        store.Save(Previous);
        Directory.CreateDirectory(Pending);
        var error = Record.Exception(() => store.Save(Next));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(Previous, store.SavedTotal);
        Assert.Equal(Previous, Read(FilePath));
        Assert.Equal(Previous, Read(Backup));
        Directory.Delete(Pending);
        store.Save(Next);
        Assert.Equal(Next, new PlaytimeStore(FilePath).SavedTotal);
    }

    [Fact]
    public void AccessErrorsDoNotTriggerRecoveryOrOverwriteAnyCopy()
    {
        Put(FilePath, Previous);
        Put(Backup, Next);
        using (File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => new PlaytimeStore(FilePath));
        Assert.Equal(Previous, Read(FilePath));
        Assert.Equal(Next, Read(Backup));
        Assert.Empty(folder.GetFiles("*.corrupt-*"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100000)]
    public void NoValidCheckpointRequiresExplicitRecoveryAndPreservesOriginalBytes(int seconds)
    {
        File.WriteAllBytes(FilePath, new byte[28]);
        File.WriteAllText(Pending, "{");
        Assert.Throws<JsonException>(() => new PlaytimeStore(FilePath));
        Assert.Equal(new byte[28], File.ReadAllBytes(FilePath));
        Assert.Equal("{", File.ReadAllText(Pending));
        var total = TimeSpan.FromSeconds(seconds);
        var restored = PlaytimeStore.Restore(FilePath, total);
        Assert.Equal(total, restored.SavedTotal);
        Assert.Equal(total, Read(FilePath));
        Assert.Equal(total, Read(Backup));
        Assert.Equal(2, folder.GetFiles("*.corrupt-*").Length);
        Assert.Equal(new byte[28], File.ReadAllBytes(Assert.Single(folder.GetFiles("playtime.json.corrupt-*")).FullName));
        Assert.Equal(total, new PlaytimeStore(FilePath).SavedTotal);
    }

    [Fact]
    public void ManualRestoreCannotOverwriteAValidCheckpointFoundWhileDialogWasOpen()
    {
        Put(Pending, Previous);
        Assert.Throws<IOException>(() => PlaytimeStore.Restore(FilePath, TimeSpan.Zero));
        Assert.Equal(Previous, Read(Pending));
    }

    [Theory]
    [InlineData("128:04:09", true)]
    [InlineData("1:00:00", true)]
    [InlineData("00:60:00", false)]
    [InlineData("00:00:60", false)]
    [InlineData("-1:30:00", false)]
    [InlineData("10:45", false)]
    [InlineData("98.02:30:15", false)]
    public void ManualInputUsesTheOverlayClockFormat(string text, bool valid)
    {
        Assert.Equal(valid, Playtime.TryParse(text, out var time));
        if (valid) Assert.Equal(text.PadLeft(8, '0'), Playtime.Format(time));
    }
}
