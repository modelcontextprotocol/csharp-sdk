using System.ComponentModel;
using System.Security.Claims;
using AuthArchitecture.Orders;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace AuthArchitecture.Tools;

// <snippet_Tools>
[McpServerToolType]
public sealed class OrderTools(OrderStore orders)
{
    // ClaimsPrincipal is injected from the authenticated request and is not part
    // of the tool's input schema.
    [McpServerTool(Name = "whoami"), Description("Returns the signed-in user's name.")]
    public static string WhoAmI(ClaimsPrincipal user) =>
        user.Identity?.Name ?? "anonymous";

    [McpServerTool(Name = "get_my_orders"), Description("Lists the signed-in user's orders.")]
    public IReadOnlyList<Order> GetMyOrders(ClaimsPrincipal user) =>
        orders.GetOrdersFor(user.Identity!.Name!);

    // Hidden from tools/list and rejected on tools/call unless the token carries
    // the Orders.Admin app role.
    [McpServerTool(Name = "cancel_order"), Description("Cancels any order by ID.")]
    [Authorize(Roles = "Orders.Admin")]
    public string CancelOrder(int orderId) =>
        orders.Cancel(orderId) is { } order
            ? $"Order {order.Id} is now {order.Status}."
            : $"Order {orderId} was not found.";
}
// </snippet_Tools>
