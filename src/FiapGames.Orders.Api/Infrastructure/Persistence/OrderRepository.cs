using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Api.Application.Dtos;
using FiapGames.Orders.Api.Domain;
using FiapGames.Shared.Kernel.Pagination;
using FiapGames.Shared.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace FiapGames.Orders.Api.Infrastructure.Persistence;

public sealed class OrderRepository : IOrderRepository
{
    private readonly OrdersDbContext _context;

    public OrderRepository(OrdersDbContext context)
    {
        _context = context;
    }

    public Task<Order?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _context.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

    public async Task<PagedResult<Order>> GetPagedAsync(PagedRequest request, CancellationToken cancellationToken = default)
    {
        var query = _context.Orders.Include(o => o.Items).OrderBy(o => o.CreatedAtUtc);

        var totalCount = await query.LongCountAsync(cancellationToken);
        var items = await query.Skip(request.Skip).Take(request.PageSize ?? 10).ToListAsync(cancellationToken);

        return new PagedResult<Order>(items, totalCount, request.Page ?? 1, request.PageSize ?? 10);
    }

    public async Task<PagedResult<LibraryItemResponse>> GetLibraryItemsByUserIdAsync(Guid userId, PagedRequest request, CancellationToken cancellationToken = default)
    {
        // Order by the raw column before projecting — EF Core can't
        // translate OrderByDescending over a property of an already
        // constructed LibraryItemResponse record.
        var query = _context.OrderItems
            .Where(i => i.UserId == userId && i.Status == OrderStatus.Paid && i.RemovedFromLibraryAtUtc == null)
            .OrderByDescending(i => i.UpdatedAtUtc ?? i.CreatedAtUtc)
            .Select(i => new LibraryItemResponse(i.GameId, i.OrderId, i.UpdatedAtUtc ?? i.CreatedAtUtc));

        var totalCount = await query.LongCountAsync(cancellationToken);
        var items = await query.Skip(request.Skip).Take(request.PageSize ?? 10).ToListAsync(cancellationToken);

        return new PagedResult<LibraryItemResponse>(items, totalCount, request.Page ?? 1, request.PageSize ?? 10);
    }

    public Task<bool> HasPurchasedAsync(Guid userId, Guid gameId, CancellationToken cancellationToken = default) =>
        _context.OrderItems.AnyAsync(i => i.UserId == userId && i.GameId == gameId && i.Status == OrderStatus.Paid, cancellationToken);

    public async Task<OrderItem?> GetOwnedLibraryItemAsync(Guid userId, Guid gameId, CancellationToken cancellationToken = default) =>
        await _context.OrderItems.FirstOrDefaultAsync(
            i => i.UserId == userId && i.GameId == gameId && i.Status == OrderStatus.Paid && i.RemovedFromLibraryAtUtc == null,
            cancellationToken);

    // A fast, friendly pre-flight check — the actual, race-proof
    // enforcement is the partial unique index on order_items(user_id,
    // game_id) (see OrdersDbContext), which OrderService falls back to
    // catching as a DbUpdateException if two concurrent requests both pass
    // this check for the same user+game.
    public async Task<IReadOnlyList<Guid>> GetConflictingGameIdsAsync(Guid userId, IEnumerable<Guid> gameIds, CancellationToken cancellationToken = default)
    {
        var requestedIds = gameIds.ToList();

        return await _context.OrderItems
            .Where(i => i.UserId == userId && requestedIds.Contains(i.GameId) && i.Status != OrderStatus.Failed && i.RemovedFromLibraryAtUtc == null)
            .Select(i => i.GameId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OrderEvent>> GetEventsByOrderIdAsync(Guid orderId, CancellationToken cancellationToken = default) =>
        await _context.OrderEvents
            .Where(e => e.OrderId == orderId)
            .OrderBy(e => e.OccurredAtUtc)
            .ToListAsync(cancellationToken);

    public async Task<PagedResult<OrderEvent>> GetAllEventsAdminAsync(PagedRequest request, string? eventType, DateTime? from, DateTime? to, CancellationToken cancellationToken = default)
    {
        var query = _context.OrderEvents.AsQueryable();

        if (!string.IsNullOrWhiteSpace(eventType))
            query = query.Where(e => e.EventType == eventType);
        if (from.HasValue)
            query = query.Where(e => e.OccurredAtUtc >= from.Value);
        if (to.HasValue)
            query = query.Where(e => e.OccurredAtUtc <= to.Value);

        query = query.OrderByDescending(e => e.OccurredAtUtc);

        var totalCount = await query.LongCountAsync(cancellationToken);
        var items = await query.Skip(request.Skip).Take(request.PageSize ?? 10).ToListAsync(cancellationToken);

        return new PagedResult<OrderEvent>(items, totalCount, request.Page ?? 1, request.PageSize ?? 10);
    }

    public async Task<PagedResult<Order>> GetOrdersPagedAdminAsync(PagedRequest request, OrderStatus? status, DateTime? from, DateTime? to, string? orderId, List<Guid>? userIds, List<Guid>? gameIds, decimal? minPrice, decimal? maxPrice, CancellationToken cancellationToken = default)
    {
        var query = _context.Orders.Include(o => o.Items).AsQueryable();

        if (status.HasValue)
            query = query.Where(o => o.Status == status.Value);
        if (from.HasValue)
            query = query.Where(o => o.CreatedAtUtc >= from.Value);
        if (to.HasValue)
            query = query.Where(o => o.CreatedAtUtc <= to.Value);
        if (!string.IsNullOrWhiteSpace(orderId))
            query = query.Where(o => EF.Functions.ILike(o.Id.ToString(), $"%{LikePattern.Escape(orderId)}%", LikePattern.EscapeCharacter));
        if (userIds is not null)
            query = query.Where(o => userIds.Contains(o.UserId));
        if (gameIds is not null)
            query = query.Where(o => o.Items.Any(oi => gameIds.Contains(oi.GameId)));
        // o.TotalPrice is a computed, unmapped C# property (sum over the
        // Items navigation) — EF Core can't translate a direct reference to
        // it into SQL, so the equivalent Items.Sum(...) is used here instead.
        if (minPrice.HasValue)
            query = query.Where(o => o.Items.Sum(i => i.Price) >= minPrice.Value);
        if (maxPrice.HasValue)
            query = query.Where(o => o.Items.Sum(i => i.Price) <= maxPrice.Value);

        query = query.OrderBy(o => o.CreatedAtUtc);

        var totalCount = await query.LongCountAsync(cancellationToken);
        var items = await query.Skip(request.Skip).Take(request.PageSize ?? 10).ToListAsync(cancellationToken);

        return new PagedResult<Order>(items, totalCount, request.Page ?? 1, request.PageSize ?? 10);
    }

    public Task AddEventAsync(OrderEvent orderEvent, CancellationToken cancellationToken = default)
    {
        _context.OrderEvents.Add(orderEvent);
        return Task.CompletedTask;
    }

    public Task AddAsync(Order entity, CancellationToken cancellationToken = default)
    {
        _context.Orders.Add(entity);
        return Task.CompletedTask;
    }

    public void Update(Order entity) => _context.Orders.Update(entity);

    public void Remove(Order entity) => _context.Orders.Remove(entity);

    public async Task<bool> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        await _context.SaveChangesAsync(cancellationToken) >= 0;
}
