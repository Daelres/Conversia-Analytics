using Conversia.Infrastructure.Assistant;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Conversia.IntegrationTests;

/// <summary>
/// The administrator's assistant counts (docs/PLATFORM_ADMIN.md, "Assistant") run with their own short timeout on the request's shared
/// context and put the context's own timeout back afterwards, so later queries of the same request keep theirs.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class AssistantMonitoringQueriesTests(CustomWebApplicationFactory factory)
{
    private const int CallerTimeoutSeconds = 77;

    public enum Read { Counts, Backlog, AdoptionPlatform, AdoptionCompany }

    [Theory]
    [InlineData(Read.Counts)]
    [InlineData(Read.Backlog)]
    [InlineData(Read.AdoptionPlatform)]
    [InlineData(Read.AdoptionCompany)]
    public async Task EachRead_PutsTheContextsTimeoutBack(Read read)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Database.SetCommandTimeout(CallerTimeoutSeconds);
        var queries = new AssistantMonitoringQueries(db);

        await RunAsync(queries, read);

        Assert.Equal(CallerTimeoutSeconds, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task ADefaultTimeout_IsPutBackAsTheDefault()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var before = db.Database.GetCommandTimeout();

        await new AssistantMonitoringQueries(db).BacklogAsync(null, DateTime.UtcNow);

        Assert.Equal(before, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task TheCounts_StillAnswer_WithNothingRecorded()
    {
        using var scope = factory.Services.CreateScope();
        var queries = new AssistantMonitoringQueries(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        var unknownCompany = Guid.NewGuid();

        Assert.Empty(await queries.CountsAsync(unknownCompany, DateOnly.FromDateTime(DateTime.UtcNow)));
        Assert.Equal((0, 0, 0), await queries.BacklogAsync(unknownCompany, DateTime.UtcNow));
        Assert.Equal((0, false, 0), await queries.AdoptionAsync(unknownCompany));
    }

    private static Task RunAsync(AssistantMonitoringQueries queries, Read read) => read switch
    {
        Read.Counts => queries.CountsAsync(null, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7)),
        Read.Backlog => queries.BacklogAsync(null, DateTime.UtcNow),
        Read.AdoptionPlatform => queries.AdoptionAsync(null),
        Read.AdoptionCompany => queries.AdoptionAsync(Guid.NewGuid()),
        _ => throw new ArgumentOutOfRangeException(nameof(read)),
    };
}
