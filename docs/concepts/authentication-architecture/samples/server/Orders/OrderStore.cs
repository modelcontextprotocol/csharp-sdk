using System.Collections.Concurrent;

namespace AuthArchitecture.Orders;

public sealed record Order(int Id, string Owner, string Item, string Status);

/// <summary>
/// Stands in for the business logic the REST API and the MCP tools share. In a
/// larger app this would live in a class library referenced by both hosts.
/// </summary>
public sealed class OrderStore
{
    private readonly ConcurrentDictionary<int, Order> _orders = new(
    [
        new(1, new Order(1, "Alice", "Keyboard", "Open")),
        new(2, new Order(2, "Bob", "Monitor", "Open")),
        new(3, new Order(3, "Alice", "Dock", "Shipped")),
    ]);

    public IReadOnlyList<Order> GetOrdersFor(string owner) =>
        [.. _orders.Values.Where(o => o.Owner == owner).OrderBy(o => o.Id)];

    public Order? Cancel(int id) =>
        _orders.TryGetValue(id, out var order)
            ? _orders[id] = order with { Status = "Cancelled" }
            : null;
}
