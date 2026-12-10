using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Guides;

namespace Nabu.IntegrationTests.Permissions;

/// <summary>
/// WP-1.1 (ADR 0025): a person's effective level on an item is worked out once per request. The permission service is
/// scoped, and within its scope the same question again asks the database nothing; a request that changes grants
/// calls <see cref="IPermissionService.Forget"/>, and the next answer sees the change.
/// </summary>
public sealed class PermissionCacheTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_same_question_in_a_request_asks_the_database_once_and_Forget_sees_a_new_grant_WP_1_1()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Asked twice");
        var folder = await GuideData.QueryAsync(app.Factory, db => db.Guides.Where(g => g.Id == guide.Id).Select(g => g.FolderId).SingleAsync(Ct));
        var nia = await app.Factory.UserIdAsync(GuideFixture.Nia);
        var commands = new CommandCounter();
        await using var db = new NabuDbContext(new DbContextOptionsBuilder<NabuDbContext>()
            .UseSqlServer(app.Factory.AppConnectionStrings.App)
            .AddInterceptors(commands)
            .Options);
        var permissions = new PermissionService(db);

        // The first answers come from the database: the guide is in Ed's own space, which Nia cannot see.
        (await permissions.GetLevelAsync(nia, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.None);
        (await permissions.GetLevelAsync(nia, ItemRef.Folder(folder), Ct)).Should().Be(AccessLevel.None);
        commands.Count.Should().BePositive();

        // The same questions again, or the guide's level as part of a list, ask nothing more.
        var asked = commands.Count;
        (await permissions.GetLevelAsync(nia, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.None);
        (await permissions.GetLevelAsync(nia, ItemRef.Folder(folder), Ct)).Should().Be(AccessLevel.None);
        (await permissions.GetGuideLevelsAsync(nia, [guide.Id], Ct))[guide.Id].Level.Should().Be(AccessLevel.None);
        (await permissions.FindGuideAsync(guide.Id, nia, Ct)).Should().BeNull();
        commands.Count.Should().Be(asked, "the answers are kept for the request");

        // Ed shares the guide with Nia: the answer kept for this request stays until the request forgets it.
        await app.Factory.ShareAsync(guide.Id, GuideFixture.Nia, SharePermission.Edit);
        (await permissions.GetLevelAsync(nia, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.None);
        commands.Count.Should().Be(asked);
        permissions.Forget();
        (await permissions.GetLevelAsync(nia, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.Edit);
        commands.Count.Should().BeGreaterThan(asked, "after Forget the level is worked out again");
        asked = commands.Count;
        (await permissions.GetLevelAsync(nia, ItemRef.Guide(guide.Id), Ct)).Should().Be(AccessLevel.Edit);
        commands.Count.Should().Be(asked, "and kept again");
    }

    [Fact]
    public async Task Each_request_has_its_own_answers_WP_1_1()
    {
        await using var first = app.Factory.Services.CreateAsyncScope();
        await using var second = app.Factory.Services.CreateAsyncScope();

        var service = first.ServiceProvider.GetRequiredService<IPermissionService>();

        first.ServiceProvider.GetRequiredService<IPermissionService>().Should().BeSameAs(service, "one request asks one service");
        second.ServiceProvider.GetRequiredService<IPermissionService>().Should().NotBeSameAs(service, "another request starts with nothing kept");
    }

    /// <summary>Counts the commands a context sends to SQL Server.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}
