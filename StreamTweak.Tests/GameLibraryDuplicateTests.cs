using System.Text.Json;
using Xunit;

namespace StreamTweak.Tests;

public sealed class GameLibraryDuplicateTests
{
    [Fact]
    public void IndexByName_PrefersExistingCover_AndNeverThrowsOnDuplicates()
    {
        string coversDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StreamTweak", "covers");
        bool dirExisted = Directory.Exists(coversDir);
        string fileName = $"custom_st_test_{Guid.NewGuid():N}.png";
        string tempCover = Path.Combine(coversDir, fileName);
        Directory.CreateDirectory(coversDir);
        File.WriteAllBytes(tempCover, new byte[] { 1, 2, 3 });
        try
        {
            var games = new[]
            {
                new GameLibraryEntry { Name = "Hades", Store = "Xbox", Enabled = true, CustomCover = null },
                new GameLibraryEntry { Name = "hades", Store = "Steam", Enabled = false, CustomCover = fileName },
                new GameLibraryEntry { Name = "   ", Store = "Manual", Enabled = true },
            };

            var index = GameLibraryState.IndexByName(games);
            Assert.Single(index);
            Assert.Equal("Steam", index["Hades"].Store);
            Assert.Equal(tempCover, index["hades"].CoverImagePath);

            var covers = GameLibraryState.ExistingCoversByName(games);
            Assert.Single(covers);
            Assert.Equal(tempCover, covers["Hades"]);
        }
        finally
        {
            try { File.Delete(tempCover); } catch { }
            try { if (!dirExisted && Directory.Exists(coversDir) && !Directory.EnumerateFileSystemEntries(coversDir).Any()) Directory.Delete(coversDir); } catch { }
        }
    }

    [Fact]
    public void ToAppStoresJson_HandlesDuplicateNamesAcrossStores()
    {
        var state = new GameLibraryState
        {
            Games = new List<GameLibraryEntry>
            {
                new() { Name = "Control", Store = "Epic", Enabled = true },
                new() { Name = "control", Store = "Steam", Enabled = true },
                new() { Name = "Disabled Game", Store = "GOG", Enabled = false },
            }
        };

        string json = state.ToAppStoresJson();
        using var doc = JsonDocument.Parse(json);
        Assert.Single(doc.RootElement.EnumerateObject());
        Assert.Equal("Epic", doc.RootElement.GetProperty("Control").GetString());
    }
}
