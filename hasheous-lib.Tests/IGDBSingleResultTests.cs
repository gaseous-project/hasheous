using hasheous_server.Classes.Metadata.IGDB;
using hasheous_server.Classes.MetadataLib;

namespace hasheous_lib.Tests;

public class IGDBSingleResultTests
{
    [Theory]
    [InlineData("Santa Claus is Comin' to Town", "Pop Town")]
    [InlineData("Moxie Girlz", "Bratz: Girlz Really Rock")]
    [InlineData("Write Away 1", "Roll Away")]
    [InlineData("Timeless Jade Trade", "Jade Cocoon: Story of the Tamamayu")]
    public void FullTextResultSharingOnlyAWordIsRejected(string candidate, string resultName)
    {
        // Each of these was the only game on its platform with a word of the searched name in
        // its own name, so it was saved as an automatic match.
        Assert.False(MetadataIGDB.IsSingleResultAcceptable(Games.SearchType.search, candidate, resultName));
    }

    [Theory]
    [InlineData("Overlord Minions", "Overlord: Minions")]
    [InlineData("Incredible Hulk, The", "The Incredible Hulk")]
    [InlineData("Defendin' DePenguin", "Defendin' De Penguin")]
    [InlineData("C.O.P. - The Recruit", "C.O.P. The Recruit")]
    public void FullTextResultWithTheSameNameIsAccepted(string candidate, string resultName)
    {
        Assert.True(MetadataIGDB.IsSingleResultAcceptable(Games.SearchType.search, candidate, resultName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void FullTextResultWithoutANameIsRejected(string? resultName)
    {
        Assert.False(MetadataIGDB.IsSingleResultAcceptable(Games.SearchType.search, "Moxie Girlz", resultName));
    }

    [Theory]
    [InlineData(Games.SearchType.where)]
    [InlineData(Games.SearchType.wherefuzzy)]
    public void WhereResultIsAcceptedUnderADifferentName(Games.SearchType searchType)
    {
        // Found by its alternative name, so the game's own name has nothing in common with it.
        Assert.True(MetadataIGDB.IsSingleResultAcceptable(searchType, "Smart Girl's Playhouse", "I did it Mum! 2"));
    }
}
