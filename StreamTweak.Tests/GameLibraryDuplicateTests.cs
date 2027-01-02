using System.Text.Json;
using Xunit;

namespace StreamTweak.Tests;

public sealed class GameLibraryDuplicateTests
{
    [Fact]
    public void IndexByName_PrefersExistingCover_AndNeverThrowsOnDuplicates()
    {
        string tempCover = Path.Combine(Path.GetTempPath(), $"st-cover-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(tempCover, new byte[] { 1, 2, 3 });
        try
        {
            var games = new[]
            {
                new GameLibraryEntry { Name = "Hades", Store = "Xbox", Enabled = true, CoverImagePath = null },
                new GameLibraryEntry { Name = "hades", Store = "Steam", Enabled = false, CoverImagePath = tempCover },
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
            File.Delete(tempCover);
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
        Assert.Equal(1, doc.RootElement.EnumerateObject().Count());
        Assert.Equal("Epic", doc.RootElement.GetProperty("Control").GetString());
    }
}
