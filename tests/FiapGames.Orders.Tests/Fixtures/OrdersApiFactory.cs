using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using System.Security.Cryptography;
using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Api.Infrastructure.Persistence;
using FiapGames.Shared.Infrastructure.Auth;
using FiapGames.Shared.Infrastructure.Settings;
using MassTransit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace FiapGames.Orders.Tests.Fixtures;

/// <summary>
/// The real orders-api (Program.cs, endpoints, authentication, migrations) running in memory against the fixture's Postgres.
/// Only two things are replaced: RabbitMQ by MassTransit's in-memory test harness (the real broker is what smoke.sh covers)
/// and the HTTP call to catalog-api by a fake.
/// </summary>
public sealed class OrdersApiFactory : WebApplicationFactory<Program>
{
    private readonly PostgresFixture _postgres;
    private readonly string _privatePem;
    private readonly string _publicPem;

    public ICatalogClient Catalog { get; } = Substitute.For<ICatalogClient>();

    public OrdersApiFactory(PostgresFixture postgres)
    {
        _postgres = postgres;
        using var rsa = RSA.Create(2048);
        _privatePem = rsa.ExportPkcs8PrivateKeyPem();
        _publicPem = rsa.ExportSubjectPublicKeyInfoPem();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Postgres:Host", _postgres.Host);
        builder.UseSetting("Postgres:Port", _postgres.Port.ToString());
        builder.UseSetting("Postgres:Database", "postgres");
        builder.UseSetting("Postgres:Username", "postgres");
        builder.UseSetting("Postgres:Password", "postgres");
        builder.UseSetting("Postgres:SearchPath", "public");
        builder.UseSetting("Jwt:PublicKeyPem", _publicPem);
        builder.UseSetting("Jwt:PrivateKeyPem", _privatePem);
        builder.UseSetting("Jwt:Issuer", "FiapGames");
        builder.UseSetting("Jwt:Audience", "FiapGames.Client");

        builder.ConfigureTestServices(services =>
        {
            RemoveRabbitMqBus(services);
            services.AddMassTransitTestHarness(x =>
            {
                x.AddEntityFrameworkOutbox<OrdersDbContext>(o =>
                {
                    o.UsePostgres();
                    o.UseBusOutbox();
                });
            });

            services.RemoveAll<ICatalogClient>();
            services.AddSingleton(Catalog);
        });
    }

    // MassTransit 8.3 has no public "remove my registration": drop every descriptor it added (and the hosted service) so the
    // harness can register the same consumers and outbox on an in-memory bus instead of RabbitMQ.
    private static void RemoveRabbitMqBus(IServiceCollection services)
    {
        var mt = services.Where(d =>
            (d.ServiceType.Assembly.GetName().Name?.StartsWith("MassTransit", StringComparison.Ordinal) ?? false)
            || (d.ImplementationType?.Assembly.GetName().Name?.StartsWith("MassTransit", StringComparison.Ordinal) ?? false)).ToList();
        foreach (var descriptor in mt)
            services.Remove(descriptor);
    }

    /// <summary>A signed token for a user, the way users-api would issue it.</summary>
    public string Token(Guid userId, string role = "Player")
    {
        var settings = Options.Create(new JwtSettings
        {
            PrivateKeyPem = _privatePem, PublicKeyPem = _publicPem, Issuer = "FiapGames", Audience = "FiapGames.Client", ExpiryMinutes = 30
        });
        return new JwtTokenService(settings).GenerateToken(userId, $"{userId:N}@test.local", role);
    }

    public HttpClient ClientFor(Guid userId, string role = "Player")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId, role));
        return client;
    }
}
