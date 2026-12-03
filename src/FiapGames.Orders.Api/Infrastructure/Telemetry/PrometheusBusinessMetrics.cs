using FiapGames.Orders.Api.Application.Abstractions;
using Prometheus;

namespace FiapGames.Orders.Api.Infrastructure.Telemetry;

/// <summary>Counters exposed on /metrics (scraped by Prometheus, shown on the Grafana business dashboard).</summary>
public sealed class PrometheusBusinessMetrics : IBusinessMetrics
{
    private readonly Counter _created;
    private readonly Counter _settled;
    private readonly Counter _revenue;

    // A registry can be passed in so tests read their own counters; the application uses the default one (the one /metrics serves).
    public PrometheusBusinessMetrics(IMetricFactory? factory = null)
    {
        factory ??= Metrics.DefaultFactory;

        _created = factory.CreateCounter(
            "fiapgames_orders_created_total",
            "Orders placed.");
        _settled = factory.CreateCounter(
            "fiapgames_orders_settled_total",
            "Orders settled by final status.",
            new CounterConfiguration { LabelNames = ["status"] });
        _revenue = factory.CreateCounter(
            "fiapgames_orders_revenue_brl_total",
            "Revenue of paid orders, in BRL.");

        // Every series exists from the first scrape, at zero, so rate() and "no orders yet" both work.
        _created.Publish();
        _revenue.Publish();
        foreach (var settlement in Enum.GetValues<OrderSettlement>()) _settled.WithLabels(Label(settlement)).Publish();
    }

    public void OrderCreated() => _created.Inc();

    public void OrderSettled(OrderSettlement settlement) => _settled.WithLabels(Label(settlement)).Inc();

    public void OrderRevenue(decimal totalBrl) => _revenue.Inc((double)totalBrl);

    public static string Label(OrderSettlement settlement) => settlement switch
    {
        OrderSettlement.Paid => "paid",
        OrderSettlement.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(settlement), settlement, null)
    };
}
