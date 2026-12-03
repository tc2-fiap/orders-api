using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Api.Application.Services;
using FiapGames.Orders.Api.Application.Validators;
using FiapGames.Orders.Api.Endpoints;
using FiapGames.Orders.Api.Infrastructure.Http;
using FiapGames.Orders.Api.Infrastructure.Messaging;
using FiapGames.Orders.Api.Infrastructure.Persistence;
using FiapGames.Orders.Api.Infrastructure.Telemetry;
using FiapGames.Shared.Infrastructure.Extensions;
using FluentValidation;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Prometheus;
using Serilog;
using Serilog.Formatting.Compact;

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter())
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);

// Do not announce the web server ("Server: Kestrel") to every client (notes.md 110).
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter()));

// Built from parts, not a single ConnectionStrings entry, so only the
// password needs to come from a Kubernetes Secret — host/port/database/
// username/schema are non-secret ConfigMap values.
var postgresConnectionString =
    $"Host={builder.Configuration["Postgres:Host"] ?? "localhost"};" +
    $"Port={builder.Configuration["Postgres:Port"] ?? "5432"};" +
    $"Database={builder.Configuration["Postgres:Database"] ?? "fiap_games"};" +
    $"Username={builder.Configuration["Postgres:Username"] ?? "orders_role"};" +
    $"Password={builder.Configuration["Postgres:Password"]};" +
    $"Search Path={builder.Configuration["Postgres:SearchPath"] ?? "orders"}";

builder.Services.AddDbContext<OrdersDbContext>(options =>
    options.UseNpgsql(postgresConnectionString));

builder.Services.AddJwtAuthentication(builder.Configuration);
builder.Services.AddGlobalExceptionHandling();

builder.Services.AddSingleton<IBusinessMetrics, PrometheusBusinessMetrics>();
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddSingleton<IOrderStatusBroadcaster, OrderStatusBroadcaster>();
builder.Services.AddValidatorsFromAssemblyContaining<CreateOrderRequestValidator>();

builder.Services.AddHttpClient<ICatalogClient, CatalogApiClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Catalog:BaseUrl"] ?? "http://catalog-api:8080");
});

builder.Services.AddMassTransit(x =>
{
    // Transactional outbox: the order write and OrderPlacedEvent commit in
    // one Postgres transaction via this DbContext. See notes.md 15.
    x.AddEntityFrameworkOutbox<OrdersDbContext>(o =>
    {
        o.UsePostgres();
        o.UseBusOutbox();
    });

    x.AddConsumer<PaymentProcessedConsumer>();
    x.AddConsumer<TokenRevokedConsumer>();

    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.Host(
            builder.Configuration["RabbitMq:Host"] ?? "localhost",
            builder.Configuration["RabbitMq:VirtualHost"] ?? "/",
            h =>
            {
                h.Username(builder.Configuration["RabbitMq:Username"] ?? "guest");
                h.Password(builder.Configuration["RabbitMq:Password"] ?? "guest");
            });

        // Explicit, service-scoped endpoint name — MassTransit's default
        // naming derives the queue name from the consumer type without the
        // namespace, so a same-named consumer class in another service
        // (e.g. notifications-api's own PaymentProcessedConsumer) would
        // collide onto the same queue and the two services would compete
        // for messages instead of each getting an independent fanout copy.
        cfg.ReceiveEndpoint("orders-api-payment-processed", e =>
        {
            e.ConfigureConsumer<PaymentProcessedConsumer>(context);
        });

        cfg.ReceiveEndpoint("orders-api-token-revoked", e =>
        {
            e.ConfigureConsumer<TokenRevokedConsumer>(context);
        });
    });
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "FIAP Games — Orders API", Version = "v1" });

    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter a valid JWT token."
    };
    options.AddSecurityDefinition("Bearer", securityScheme);
    options.AddSecurityRequirement(document =>
    {
        var requirement = new OpenApiSecurityRequirement();
        requirement.Add(new OpenApiSecuritySchemeReference("Bearer", document, null), []);
        return requirement;
    });
});

builder.Services.AddHealthChecks();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
    db.Database.Migrate();
}

// Prometheus request metrics (latency histogram, count by status code).
// Deliberately the FIRST middleware, outside UseExceptionHandler: an unhandled
// exception only becomes a 500 once the exception handler has run, so metrics
// placed inside it never see that status and silently drop every 5xx -- found
// by measurement (6 real 500s absent from the error-rate panel). It also runs
// before authentication, so 401/403 are counted. The /metrics endpoint is
// cluster-internal only: Kong has no route to it and a NetworkPolicy lets
// only Prometheus reach this pod's port.
app.UseHttpMetrics();

app.UseExceptionHandler();

app.UseSerilogRequestLogging();

// The API documentation is a development aid: on by default only in Development, and switched on elsewhere with
// Swagger__Enabled=true (the standalone docker-compose files do). In the cluster it is off (notes.md 110).
if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// A write authenticated only by the session cookie must carry X-Requested-With (CSRF, notes.md 111).
app.UseCookieCsrfProtection();
app.UseAuthentication();
app.UseAuthorization();

// Shared by two routes below: the bare /version (unauthenticated, reached
// only via kubectl port-forward — not under /api/* so the Ingress can't
// route to it) and /api/orders/version (Admin-gated, reached through the
// Ingress like any other route — the admin dashboard's source for this).
// Same handler, not duplicated logic, registered at two paths because
// nothing else makes the unauthenticated one reachable from a browser.
static IResult GetVersion()
{
    var (sha, buildTime) = FiapGames.Shared.Infrastructure.BuildInfo.Read();
    return Results.Ok(new { sha, buildTime });
}

app.MapHealthChecks("/health");
app.MapMetrics();
app.MapGet("/version", GetVersion);

app.MapOrderEndpoints(GetVersion);

try
{
    app.Run();
}
finally
{
    Log.CloseAndFlush();
}

public partial class Program;
