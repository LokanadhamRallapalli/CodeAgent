using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Runtime.Serialization;

namespace OrderService.Contracts;

/// <summary>An order placed by a customer.</summary>
public sealed record Order
{
    public Guid Id { get; init; }
    /// <summary>Who the order is for.</summary>
    [StringLength(100)]
    public required string Customer { get; init; }
    [Range(typeof(decimal), "0.01", "1000000")]
    [Column(TypeName = "decimal(18,2)")]
    public decimal Total { get; init; }
    public OrderStatus Status { get; init; } = OrderStatus.New;
    public DateTimeOffset PlacedAt { get; init; }
    public List<OrderLine>? Lines { get; init; } = [];
    public string? Note { get; init; }
}

public sealed record OrderLine
{
    public string? Sku { get; init; }
    [Range(1, 1000)]
    public int Quantity { get; init; }
    [Column(TypeName = "decimal(18,2)")]
    public decimal Price { get; init; }
}

public enum OrderStatus
{
    Unknown,
    New,
    Paid,
    Shipped,
}
