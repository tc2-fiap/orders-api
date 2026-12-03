namespace FiapGames.Orders.Api.Application.Abstractions;

/// <summary>
/// What the service counts for the "business" Grafana dashboard. The labels are a closed set (never a user id or an order id),
/// so the number of time series stays fixed. The Prometheus implementation lives in Infrastructure.
/// </summary>
public interface IBusinessMetrics
{
    /// <summary>An order was placed and persisted (Pending).</summary>
    void OrderCreated();

    /// <summary>An order really moved from Pending to a final state (a duplicate or late event is not counted).</summary>
    void OrderSettled(OrderSettlement settlement);

    /// <summary>Revenue of an order that became Paid, in BRL.</summary>
    void OrderRevenue(decimal totalBrl);
}

public enum OrderSettlement
{
    Paid,
    Failed
}
