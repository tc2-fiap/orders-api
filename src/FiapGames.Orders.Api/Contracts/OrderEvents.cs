namespace FiapGames.Contracts;

// Fixed cross-service event contracts — see instructions.md §8. Duplicated
// verbatim (namespace + shape) into every service that publishes or
// consumes them; see notes.md 21. Must match byte-for-byte across
// orders-api, payments-api, and notifications-api.
public enum PaymentStatus
{
    Approved,
    Rejected
}

public sealed record OrderPlacedEvent(Guid OrderId, Guid UserId, IReadOnlyList<Guid> GameIds, decimal TotalPrice);

public sealed record PaymentProcessedEvent(Guid OrderId, Guid UserId, PaymentStatus Status);

// Published by orders-api once, when an order actually becomes Paid (a duplicate or late PaymentProcessedEvent that
// changes nothing publishes nothing). Consumed by catalog-api only to turn the "bought it" tag on the user's existing
// reviews of those games (notes.md 109). Not part of the purchase flow itself: nothing in it waits for this event.
public sealed record OrderPaidEvent(Guid OrderId, Guid UserId, IReadOnlyList<Guid> GameIds);
