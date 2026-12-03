using System.Text;
using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Api.Infrastructure.Telemetry;
using Prometheus;

namespace FiapGames.Orders.Tests;

public class PrometheusBusinessMetricsTests
{
    private static async Task<string> Export(CollectorRegistry registry)
    {
        using var stream = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static (PrometheusBusinessMetrics Metrics, CollectorRegistry Registry) Create()
    {
        var registry = Metrics.NewCustomRegistry();
        return (new PrometheusBusinessMetrics(Metrics.WithCustomRegistry(registry)), registry);
    }

    [Fact]
    public async Task Every_series_exists_at_zero_before_the_first_event()
    {
        var (_, registry) = Create();

        var text = await Export(registry);

        Assert.Contains("fiapgames_orders_created_total 0", text);
        Assert.Contains("fiapgames_orders_revenue_brl_total 0", text);
        foreach (var settlement in Enum.GetValues<OrderSettlement>())
            Assert.Contains($"fiapgames_orders_settled_total{{status=\"{PrometheusBusinessMetrics.Label(settlement)}\"}} 0", text);
    }

    [Fact]
    public async Task An_event_increments_only_its_own_series()
    {
        var (metrics, registry) = Create();

        metrics.OrderCreated();
        metrics.OrderCreated();
        metrics.OrderSettled(OrderSettlement.Paid);
        metrics.OrderSettled(OrderSettlement.Failed);
        metrics.OrderSettled(OrderSettlement.Failed);

        var text = await Export(registry);
        Assert.Contains("fiapgames_orders_created_total 2", text);
        Assert.Contains("fiapgames_orders_settled_total{status=\"paid\"} 1", text);
        Assert.Contains("fiapgames_orders_settled_total{status=\"failed\"} 2", text);
        Assert.Contains("fiapgames_orders_revenue_brl_total 0", text);
    }

    [Fact]
    public async Task Revenue_sums_the_paid_totals()
    {
        var (metrics, registry) = Create();

        metrics.OrderRevenue(29.99m);
        metrics.OrderRevenue(10.01m);

        var text = await Export(registry);
        Assert.Contains("fiapgames_orders_revenue_brl_total 40", text);
    }

    [Fact]
    public void Labels_are_distinct_snake_case_and_carry_no_user_data()
    {
        var labels = Enum.GetValues<OrderSettlement>().Select(PrometheusBusinessMetrics.Label).ToList();

        Assert.All(labels, l => Assert.Matches("^[a-z_]+$", l));
        Assert.Equal(labels.Count, labels.Distinct().Count());
    }
}
