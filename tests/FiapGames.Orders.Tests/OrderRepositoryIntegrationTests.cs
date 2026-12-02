using FiapGames.Orders.Api.Domain;
using FiapGames.Orders.Api.Infrastructure.Persistence;
using FiapGames.Orders.Tests.Fixtures;
using FiapGames.Shared.Kernel.Pagination;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiapGames.Orders.Tests;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public class OrderRepositoryIntegrationTests(PostgresFixture postgres)
{
    private static Order NewOrder(Guid userId, params Guid[] games) =>
        new(userId, games.Select(g => (g, 10m)));

    private async Task Save(Order order)
    {
        await using var db = postgres.NewContext();
        var repo = new OrderRepository(db);
        await repo.AddAsync(order);
        await repo.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task Migrations_create_the_whole_schema_from_scratch()
    {
        postgres.SkipIfUnavailable();
        await using var db = postgres.NewContext();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.Orders.CountAsync(o => o.Id == Guid.Empty));
        Assert.Equal(0, await db.OrderEvents.CountAsync(o => o.Id == Guid.Empty));
    }

    [SkippableFact]
    public async Task An_order_round_trips_with_its_items_and_snapshotted_prices()
    {
        postgres.SkipIfUnavailable();
        var user = Guid.NewGuid(); var g1 = Guid.NewGuid(); var g2 = Guid.NewGuid();
        var order = new Order(user, [(g1, 19.90m), (g2, 5m)]);
        await Save(order);

        await using var db = postgres.NewContext();
        var loaded = await new OrderRepository(db).GetByIdAsync(order.Id);

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Items.Count);
        Assert.Equal(24.90m, loaded.TotalPrice);
        Assert.Equal(OrderStatus.Pending, loaded.Status);
    }

    [SkippableFact]
    public async Task The_database_itself_refuses_a_second_pending_order_for_the_same_user_and_game()
    {
        postgres.SkipIfUnavailable();
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        await Save(NewOrder(user, game));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Save(NewOrder(user, game)));

        Assert.Equal("23505", (ex.InnerException as PostgresException)?.SqlState);
    }

    [SkippableFact]
    public async Task A_failed_order_does_not_block_a_retry()
    {
        postgres.SkipIfUnavailable();
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        var first = NewOrder(user, game);
        await Save(first);

        await using (var db = postgres.NewContext())
        {
            var repo = new OrderRepository(db);
            var loaded = (await repo.GetByIdAsync(first.Id))!;
            loaded.MarkFailed();
            await repo.SaveChangesAsync();
        }

        await Save(NewOrder(user, game)); // would throw if the index still covered the failed item
        await using var check = postgres.NewContext();
        Assert.Empty(await new OrderRepository(check).GetConflictingGameIdsAsync(Guid.NewGuid(), [game]));
    }

    [SkippableFact]
    public async Task Paid_games_form_the_library_and_removing_one_frees_it_for_repurchase()
    {
        postgres.SkipIfUnavailable();
        var user = Guid.NewGuid(); var game = Guid.NewGuid(); var other = Guid.NewGuid();
        var order = NewOrder(user, game, other);
        await Save(order);

        await using (var db = postgres.NewContext())
        {
            var repo = new OrderRepository(db);
            Assert.False(await repo.HasPurchasedAsync(user, game));
            Assert.Equal(2, (await repo.GetConflictingGameIdsAsync(user, [game, other])).Count);
            (await repo.GetByIdAsync(order.Id))!.MarkPaid();
            await repo.SaveChangesAsync();
        }

        await using (var db = postgres.NewContext())
        {
            var repo = new OrderRepository(db);
            Assert.True(await repo.HasPurchasedAsync(user, game));
            var library = await repo.GetLibraryItemsByUserIdAsync(user, new PagedRequest());
            Assert.Equal(2, library.TotalCount);

            var owned = await repo.GetOwnedLibraryItemAsync(user, game);
            Assert.NotNull(owned);
            Assert.True(owned!.RemoveFromLibrary());
            await repo.SaveChangesAsync();
        }

        await using (var db = postgres.NewContext())
        {
            var repo = new OrderRepository(db);
            Assert.Equal(1, (await repo.GetLibraryItemsByUserIdAsync(user, new PagedRequest())).TotalCount);
            Assert.Null(await repo.GetOwnedLibraryItemAsync(user, game));
        }

        await Save(NewOrder(user, game)); // the removed game can be bought again
    }

    [SkippableFact]
    public async Task Order_events_are_listed_per_order_and_filtered_for_admins()
    {
        postgres.SkipIfUnavailable();
        var order = NewOrder(Guid.NewGuid(), Guid.NewGuid());
        await Save(order);

        await using var db = postgres.NewContext();
        var repo = new OrderRepository(db);
        await repo.AddEventAsync(new OrderEvent(order.Id, "OrderPlaced", "{}"));
        await repo.SaveChangesAsync();

        Assert.Single(await repo.GetEventsByOrderIdAsync(order.Id));
        var all = await repo.GetAllEventsAdminAsync(new PagedRequest(), "OrderPlaced", DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.True(all.TotalCount >= 1);
        var admin = await repo.GetOrdersPagedAdminAsync(new PagedRequest(), OrderStatus.Pending, null, null, order.Id.ToString(), null, null, null, null);
        Assert.Equal(1, admin.TotalCount);
    }
}
