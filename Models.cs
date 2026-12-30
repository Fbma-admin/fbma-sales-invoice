using System.ComponentModel.DataAnnotations;

namespace FBMA.SalesManagement;

public sealed record SaleRequest(
    [Required, StringLength(80)] string OrderId,
    [Required, StringLength(200)] string CustomerName,
    [Required, EmailAddress, StringLength(254)] string CustomerEmail,
    [StringLength(40)] string? CustomerPhone,
    [Required, StringLength(240)] string ItemDescription,
    [Range(1, 10000)] int Quantity,
    [Range(typeof(decimal), "0.01", "999999999")] decimal UnitPrice,
    DateTimeOffset PaymentDate,
    [Required, StringLength(40)] string PaymentMethod,
    [StringLength(120)] string? PaymentReference,
    DateTimeOffset? BookingDate,
    [RegularExpression("^(FBMAPAD|FBMAHAL|FBMAMUL)$")] string? InvoicePrefix = null,
    [RegularExpression("^FBMABOW[0-9]{4,19}$")] string? BowlingInvoiceNumber = null,
    [StringLength(64)] string? AuthorizationCode = null,
    bool RecordOnly = false);

public sealed record CostRequest(
    [Required, StringLength(200)] string Description,
    [Required, StringLength(100)] string Category,
    [Range(typeof(decimal), "0.01", "999999999")] decimal Amount,
    DateOnly CostDate,
    [StringLength(500)] string? Notes);

public sealed record Sale(
    long Id,
    string InvoiceNumber,
    string OrderId,
    string CustomerName,
    string CustomerEmail,
    string? CustomerPhone,
    string ItemDescription,
    int Quantity,
    decimal UnitPrice,
    decimal Subtotal,
    decimal VatAmount,
    decimal Total,
    string Currency,
    DateTimeOffset PaymentDate,
    string PaymentMethod,
    string? PaymentReference,
    DateTimeOffset? BookingDate,
    string EmailStatus,
    DateTimeOffset CreatedAt,
    bool AccountsInvoiceSent = false,
    long? BowlingReceiptSequence = null)
{
    public string ReceiptNumber => BowlingReceiptSequence is long sequence
        ? "FBMABW" + sequence.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)
        : InvoiceNumber;
}

public sealed record Cost(
    long Id,
    string Description,
    string Category,
    decimal Amount,
    DateOnly CostDate,
    string? Notes,
    DateTimeOffset CreatedAt);

public sealed class OrganizationOptions
{
    public string Name { get; set; } = "Fatima Bint Mubarak Ladies Sports Academy";
    public string LogoPath { get; set; } = "";
    public string Currency { get; set; } = "AED";
    [Range(typeof(decimal), "0", "100")]
    public decimal VatPercent { get; set; } = 5m;
    public string[] InternalEmails { get; set; } = [];
}

public sealed class SecurityOptions
{
    [Required, MinLength(32)]
    public string ApiKey { get; set; } = "";
    [Required]
    public string AdminUsername { get; set; } = "admin";
    [Required, MinLength(12)]
    public string AdminPassword { get; set; } = "";
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string SenderEmail { get; set; } = "";
    public bool EnableSsl { get; set; } = true;
}

public sealed class BookingApiOptions
{
    [Required, Url]
    public string BaseUrl { get; set; } = "";

    public string BowlingBaseUrl { get; set; } = "";
}

public sealed record LiveBooking(
    string CustomerName,
    string Facility,
    string BookingType,
    DateTime BookingDate,
    string BookingTime,
    DateTime BookedOn,
    string? BookingReference = null,
    string? BookingStatus = null);

public sealed record LiveBookingResponse(IReadOnlyList<LiveBooking> Data, DateTimeOffset GeneratedAt);
