using System.Net;
using System.Net.Http.Json;
using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Tests.Fixtures;
using NSubstitute;

namespace FiapGames.Orders.Tests;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public class OrdersApiIntegrationTests : IDisposable
{
    private readonly OrdersApiFactory? _factory;

    public OrdersApiIntegrationTests(PostgresFixture postgres)
    {
        if (postgres.UnavailableReason is null)
            _factory = new OrdersApiFactory(postgres);
    }

    public void Dispose() => _factory?.Dispose();

    private OrdersApiFactory Factory => _factory ?? throw new Xunit.SkipException("Docker/Postgres is not available for the integration tests.");

    private sealed record OrderDto(Guid Id, Guid UserId, decimal TotalPrice, string Status);

    private HttpClient Player(Guid user) => Factory.ClientFor(user);

    private void CatalogHas(Guid game, decimal price = 25m) =>
        Factory.Catalog.GetGameAsync(game, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new CatalogGame(game, price));

    [SkippableFact]
    public async Task Health_and_version_are_public_and_the_rest_needs_a_token()
    {
        var anonymous = Factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/version")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/orders/mine")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/library")).StatusCode);
    }

    [SkippableFact]
    public async Task A_player_places_an_order_and_only_that_player_can_read_it()
    {
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        CatalogHas(game);

        var created = await Player(user).PostAsJsonAsync("/api/orders", new { gameIds = new[] { game } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var order = (await created.Content.ReadFromJsonAsync<OrderDto>())!;
        Assert.Equal("Pending", order.Status);
        Assert.Equal(25m, order.TotalPrice);

        Assert.Equal(HttpStatusCode.OK, (await Player(user).GetAsync($"/api/orders/{order.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Player(Guid.NewGuid()).GetAsync($"/api/orders/{order.Id}")).StatusCode);

        var mine = await Player(user).GetFromJsonAsync<System.Text.Json.JsonElement>("/api/orders/mine");
        Assert.Equal(1, mine.GetProperty("totalCount").GetInt32());
    }

    [SkippableFact]
    public async Task Metrics_are_public_and_count_a_created_order_without_exposing_who()
    {
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        CatalogHas(game);
        var created = await Player(user).PostAsJsonAsync("/api/orders", new { gameIds = new[] { game } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var response = await Factory.CreateClient().GetAsync("/metrics");
        var metrics = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches(@"fiapgames_orders_created_total [1-9]", metrics);
        Assert.Contains("fiapgames_orders_settled_total{status=\"paid\"}", metrics);
        Assert.DoesNotContain(user.ToString(), metrics);
    }

    [SkippableFact]
    public async Task Buying_a_game_twice_is_a_conflict_and_an_unknown_game_is_not_found()
    {
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        CatalogHas(game);
        await Player(user).PostAsJsonAsync("/api/orders", new { gameIds = new[] { game } });

        var again = await Player(user).PostAsJsonAsync("/api/orders", new { gameIds = new[] { game } });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var unknown = Guid.NewGuid();
        Factory.Catalog.GetGameAsync(unknown, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CatalogGame?)null);
        var missing = await Player(user).PostAsJsonAsync("/api/orders", new { gameIds = new[] { unknown } });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [SkippableFact]
    public async Task An_invalid_order_request_is_a_400()
    {
        var response = await Player(Guid.NewGuid()).PostAsJsonAsync("/api/orders", new { gameIds = Array.Empty<Guid>() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [SkippableFact]
    public async Task Admin_routes_refuse_a_player_and_serve_an_admin()
    {
        var player = Player(Guid.NewGuid());
        var admin = Factory.ClientFor(Guid.NewGuid(), "Admin");

        foreach (var path in new[] { "/api/orders/admin", "/api/orders/admin/events", $"/api/orders/{Guid.NewGuid()}/events", "/api/orders/version" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync(path)).StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, (await admin.GetAsync(path)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/orders/admin?status=Pending&minPrice=1")).StatusCode);
    }

    [SkippableFact]
    public async Task The_session_cookie_authenticates_reads_and_needs_the_csrf_header_for_writes()
    {
        var user = Guid.NewGuid(); var game = Guid.NewGuid();
        CatalogHas(game);
        var cookie = $"fiap_session={Factory.Token(user)}";

        var read = new HttpRequestMessage(HttpMethod.Get, "/api/orders/mine");
        read.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await Factory.CreateClient().SendAsync(read)).StatusCode);

        HttpRequestMessage Write(bool withHeader)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders") { Content = JsonContent.Create(new { gameIds = new[] { game } }) };
            request.Headers.Add("Cookie", cookie);
            if (withHeader) request.Headers.Add("X-Requested-With", "fiap-web");
            return request;
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Factory.CreateClient().SendAsync(Write(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Factory.CreateClient().SendAsync(Write(true))).StatusCode);
    }

    [SkippableFact]
    public async Task The_library_starts_empty_and_removing_a_game_that_is_not_owned_is_not_found()
    {
        var client = Player(Guid.NewGuid());

        var library = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/library");
        Assert.Equal(0, library.GetProperty("totalCount").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/library/{Guid.NewGuid()}")).StatusCode);
    }
}
