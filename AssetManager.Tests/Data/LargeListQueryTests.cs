using Microsoft.EntityFrameworkCore;

namespace AssetManager.Tests.Data;

/// <summary>
/// Regression: EF Core 10 bound each item of a list in a query as its own SQL parameter, so the AI item pass of a
/// 57,000-asset import failed with "too many SQL variables" (SQLite allows 32,766).
/// </summary>
public class LargeListQueryTests
{
    [Fact]
    public async Task A_list_larger_than_sqlites_parameter_limit_can_be_queried()
    {
        await using var catalog = await TestCatalog.CreateAsync();
        await using var db = catalog.Db();
        var ids = Enumerable.Range(1, 40_000).Select(i => (long)i).ToList();

        Assert.Equal(0, await db.AllAssets.CountAsync(a => ids.Contains(a.Id), TestContext.Current.CancellationToken));
    }
}
