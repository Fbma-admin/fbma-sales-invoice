using System.Net;
using System.Globalization;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using FBMA.SalesManagement;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOptions<OrganizationOptions>()
    .Bind(builder.Configuration.GetSection("Organization"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
var securityOptions = builder.Services.AddOptions<SecurityOptions>()
    .Bind(builder.Configuration.GetSection("Security"));
if (builder.Environment.IsProduction())
    securityOptions.ValidateDataAnnotations().ValidateOnStart();
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection("Smtp"));
var bookingApiOptions = builder.Services.AddOptions<BookingApiOptions>()
    .Bind(builder.Configuration.GetSection("BookingApi"));
if (builder.Environment.IsProduction())
    bookingApiOptions.ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddSingleton<SalesDatabase>();
builder.Services.AddSingleton<ReceiptPdfService>();
builder.Services.AddSingleton<ReceiptEmailService>();
builder.Services.AddHttpClient<BookingWorksheetClient>((services, client) =>
{
    var options = services.GetRequiredService<IOptions<BookingApiOptions>>().Value;
    if (Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseAddress))
        client.BaseAddress = baseAddress;
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = builder.Environment.IsProduction()
            ? "__Host-FBMA.Sales.Auth"
            : "FBMA.Sales.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.LoginPath = "/login";
        options.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options => options.AddPolicy("login", context =>
    RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        })));

var app = builder.Build();
try
{
    await app.Services.GetRequiredService<SalesDatabase>().InitializeAsync();
}
catch (Exception exception) when (exception is Microsoft.Data.SqlClient.SqlException or TimeoutException or InvalidOperationException)
{
    app.Logger.LogError(exception, "Sales database initialization failed. The portal will remain available in degraded mode.");
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'";
    await next();
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseStaticFiles();

app.MapGet("/assets/fbma-logo.jpg", (IWebHostEnvironment environment,
    IOptions<OrganizationOptions> organization) =>
{
    var configuredPath = organization.Value.LogoPath.Replace('/', Path.DirectorySeparatorChar);
    var logoPath = Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
    var contentRoot = Path.GetFullPath(environment.ContentRootPath) + Path.DirectorySeparatorChar;
    return logoPath.StartsWith(contentRoot, StringComparison.Ordinal) && File.Exists(logoPath)
        ? Results.File(logoPath, "image/jpeg")
        : Results.NotFound();
});

app.MapGet("/login", (HttpContext context, IAntiforgery antiforgery, IOptions<OrganizationOptions> organization) =>
{
    if (context.User.Identity?.IsAuthenticated == true) return Results.Redirect("/");
    var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    return Results.Content(LoginPage(organization.Value.Name, token), "text/html");
});

app.MapPost("/login", async (HttpContext context, IAntiforgery antiforgery,
    IOptions<SecurityOptions> security, IOptions<OrganizationOptions> organization) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(context);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest("The sign-in form expired. Reload the page and try again.");
    }

    var form = await context.Request.ReadFormAsync();
    var username = form["username"].ToString();
    var password = form["password"].ToString();
    if (!SecureEquals(username, security.Value.AdminUsername) ||
        !SecureEquals(password, security.Value.AdminPassword))
    {
        var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
        return Results.Content(LoginPage(organization.Value.Name, token, "Invalid username or password."),
            "text/html", statusCode: StatusCodes.Status401Unauthorized);
    }

    var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, security.Value.AdminUsername), new Claim(ClaimTypes.Role, "Administrator")],
        CookieAuthenticationDefaults.AuthenticationScheme));
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
        new AuthenticationProperties { IsPersistent = false });
    return Results.Redirect("/");
}).RequireRateLimiting("login");

app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    await antiforgery.ValidateRequestAsync(context);
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
}).RequireAuthorization();

app.MapGet("/health", async (SalesDatabase database, CancellationToken cancellationToken) =>
    await database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "healthy", database = "connected" })
        : Results.Json(new { status = "unhealthy", database = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.MapPost("/api/sales", async (HttpContext context, SaleRequest request, SalesDatabase database,
    ReceiptPdfService pdfService, ReceiptEmailService emailService, IOptions<SecurityOptions> security,
    IOptions<OrganizationOptions> organization, IConfiguration configuration) =>
{
    if (!SecureEquals(context.Request.Headers["X-API-Key"], security.Value.ApiKey)) return Results.Unauthorized();
    var validation = Validate(request);
    if (validation is not null) return validation;
    var (sale, created) = await database.CreateSaleAsync(request, organization.Value.Currency, organization.Value.VatPercent);
    if (request.RecordOnly)
        return Results.Ok(new { created, sale.Id, sale.InvoiceNumber, sale.OrderId, sale.Total, sale.Currency,
            sale.EmailStatus, AccountsEmailStatus = "Skipped" });

    var bowling = request.BowlingInvoiceNumber is not null;
    var facilityInvoice = bowling || request.InvoicePrefix is not null;
    var accountsRecipients = (configuration["FACILITY_BOOKING_ACCOUNTS_EMAILS"] ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(email => !string.Equals(email, sale.CustomerEmail, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    var sendAccounts = facilityInvoice && accountsRecipients.Length > 0;
    sale = await database.DeliverInvoiceAsync(sale.Id, async current =>
    {
        if (!bowling && !string.Equals(current.EmailStatus, "Sent", StringComparison.OrdinalIgnoreCase))
        {
            var emailed = await emailService.SendAsync(current, pdfService.Create(current), copyInternal: !facilityInvoice);
            await database.SetEmailStatusAsync(current.Id, emailed ? "Sent" : "Pending");
            current = current with { EmailStatus = emailed ? "Sent" : "Pending" };
        }

        if (sendAccounts && !current.AccountsInvoiceSent)
        {
            var code = string.IsNullOrWhiteSpace(request.AuthorizationCode) ? "Not provided" : request.AuthorizationCode.Trim();
            var accountsSale = bowling ? current with { InvoiceNumber = request.BowlingInvoiceNumber! } : current;
            if (await emailService.SendAsync(accountsSale, pdfService.Create(accountsSale, code),
                    copyInternal: false, accountsRecipients: accountsRecipients))
            {
                await database.MarkAccountsInvoiceSentAsync(current.Id);
                current = current with { AccountsInvoiceSent = true };
            }
        }
        return current;
    });
    var accountsEmailStatus = sendAccounts ? (sale.AccountsInvoiceSent ? "Sent" : "Pending") : "NotConfigured";
    return Results.Ok(new { created, sale.Id, sale.InvoiceNumber, sale.OrderId, sale.Total, sale.Currency,
        sale.EmailStatus, AccountsEmailStatus = accountsEmailStatus });
});

app.MapGet("/api/sales/{id:long}/receipt", async (HttpContext context, long id, SalesDatabase database,
    ReceiptPdfService pdfService, IOptions<SecurityOptions> security, bool inline = false) =>
{
    if (!IsAuthorized(context, security.Value)) return Results.Unauthorized();
    var sale = await database.GetSaleAsync(id);
    return sale is null ? Results.NotFound() : Results.File(pdfService.Create(sale, asReceipt: true), "application/pdf", inline ? null : $"receipt-{sale.ReceiptNumber}.pdf");
});

app.MapGet("/api/sales/{id:long}", async (long id, SalesDatabase database) =>
{
    var sale = await database.GetSaleAsync(id);
    return sale is null ? Results.NotFound() : Results.Ok(new
    {
        transactionId = sale.Id,
        sale.OrderId,
        sale.InvoiceNumber,
        sale.ReceiptNumber,
        sale.CustomerName,
        sale.CustomerEmail,
        customerPhone = sale.CustomerPhone,
        activity = sale.ItemDescription,
        bookingDate = sale.BookingDate,
        sale.Quantity,
        sale.Subtotal,
        vat = sale.VatAmount,
        totalPaid = sale.Total,
        sale.Currency,
        sale.PaymentMethod,
        paymentStatus = "Paid",
        paymentGatewayReference = sale.PaymentReference,
        transactionDate = sale.PaymentDate,
        invoiceUrl = $"/api/sales/{sale.Id}/receipt"
    });
}).RequireAuthorization();

app.MapGet("/sales/export.pdf", async (string? from, string? to, string? period, string? search,
    string? paymentMethod, string? paymentStatus,
    SalesDatabase database, ReceiptPdfService pdfService) =>
{
    var filter = ResolveDateFilter(from, to, period);
    var sales = ApplySaleFilters(await database.GetSalesAsync(1000, filter.From, filter.To),
        search, paymentMethod, paymentStatus);
    return Results.File(pdfService.CreateSalesReport(sales, filter.From, filter.To), "application/pdf",
        $"fbma-sales-{DateTime.UtcNow:yyyy-MM-dd}.pdf");
}).RequireAuthorization();

app.MapGet("/api/live-bookings", async (string? search, string? reference, DateOnly? from, DateOnly? to,
    string? facility, string? bookingType, string? status, string? sort, string? direction,
    int? page, int? pageSize, BookingWorksheetClient client, CancellationToken cancellationToken) =>
{
    try
    {
        var response = await client.GetAsync(cancellationToken);
        var filters = new LiveBookingFilters(search, reference, from, to, facility, bookingType, status);
        return Results.Ok(LiveBookingQuery.Create(response.Data, filters, sort, direction, page, pageSize));
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
    {
        return Results.Problem("Live booking data is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).RequireAuthorization();

app.MapGet("/live-bookings/export.xlsx", async (string? search, string? reference, DateOnly? from, DateOnly? to,
    string? facility, string? bookingType, string? status, BookingWorksheetClient client,
    CancellationToken cancellationToken) =>
{
    try
    {
        var response = await client.GetAsync(cancellationToken);
        var filters = new LiveBookingFilters(search, reference, from, to, facility, bookingType, status);
        var workbook = LiveBookingExport.Create(response.Data.Where(filters.Matches).ToArray());
        return Results.File(workbook,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"fbma-live-bookings-{DateTime.UtcNow:yyyy-MM-dd}.xlsx");
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
    {
        return Results.Problem("Live booking data is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).RequireAuthorization();

app.MapGet("/live-bookings/export.csv", async (string? search, string? reference, DateOnly? from, DateOnly? to,
    string? facility, string? bookingType, string? status, BookingWorksheetClient client,
    CancellationToken cancellationToken) =>
{
    try
    {
        var response = await client.GetAsync(cancellationToken);
        var filters = new LiveBookingFilters(search, reference, from, to, facility, bookingType, status);
        var csv = new StringBuilder("Customer / Staff Name,Facility,Booking Type,Booking Date,Booking Time,Booked On,Booking Reference,Booking Status\r\n");
        foreach (var booking in response.Data.Where(filters.Matches))
        {
            csv.AppendLine(string.Join(',', new[]
            {
                Csv(booking.CustomerName), Csv(booking.Facility), Csv(booking.BookingType),
                Csv(LiveBookingExport.ToDubaiTime(booking.BookingDate).ToString("dd MMM yyyy", CultureInfo.InvariantCulture)),
                Csv(LiveBookingExport.FormatBookingTime(booking.BookingTime)),
                Csv(LiveBookingExport.ToDubaiTime(booking.BookedOn).ToString("dd MMM yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                Csv(booking.BookingReference), Csv(booking.BookingStatus)
            }));
        }
        return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray(),
            "text/csv; charset=utf-8", $"fbma-live-bookings-{DateTime.UtcNow:yyyy-MM-dd}.csv");
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
    {
        return Results.Problem("Live booking data is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).RequireAuthorization();

app.MapGet("/live-bookings", (HttpContext context, IAntiforgery antiforgery,
    IOptions<OrganizationOptions> organization) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    return Results.Content(LiveBookingPage(organization.Value.Name,
        context.User.Identity?.Name ?? "Administrator", csrfToken), "text/html");
}).RequireAuthorization();

app.MapPost("/api/costs", async (HttpContext context, CostRequest request, SalesDatabase database,
    IOptions<SecurityOptions> security) =>
{
    if (!IsAuthorized(context, security.Value)) return Results.Unauthorized();
    var validation = Validate(request);
    if (validation is not null) return validation;
    return Results.Ok(await database.CreateCostAsync(request));
});

app.MapGet("/", async (HttpContext context, SalesDatabase database, IAntiforgery antiforgery,
    IOptions<OrganizationOptions> organization) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    try
    {
        var sales = await database.GetSalesAsync(1000);
        return Results.Content(DashboardPage(organization.Value.Name,
            context.User.Identity?.Name ?? "Administrator", csrfToken, sales), "text/html");
    }
    catch (Exception exception) when (IsDatabaseException(exception))
    {
        return DatabaseUnavailable(organization.Value.Name, context.User.Identity?.Name ?? "Administrator",
            csrfToken, "/");
    }
}).RequireAuthorization();

app.MapGet("/transactions", async (HttpContext context, string? from, string? to, string? period, string? search,
    string? paymentMethod, string? paymentStatus,
    SalesDatabase database, IAntiforgery antiforgery,
    IOptions<OrganizationOptions> organization) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var filter = ResolveDateFilter(from, to, period);
    var csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    try
    {
        var allPeriodSales = await database.GetSalesAsync(1000, filter.From, filter.To);
        var methods = allPeriodSales.Select(s => s.PaymentMethod).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var sales = ApplySaleFilters(allPeriodSales, search, paymentMethod, paymentStatus);
        var rows = BuildTransactionRows(sales);
        return Results.Content(TransactionsPage(organization.Value.Name,
            context.User.Identity?.Name ?? "Administrator", csrfToken, filter.From, filter.To, filter.Period,
            search, paymentMethod, paymentStatus, sales, methods, rows), "text/html");
    }
    catch (Exception exception) when (IsDatabaseException(exception))
    {
        return DatabaseUnavailable(organization.Value.Name, context.User.Identity?.Name ?? "Administrator",
            csrfToken, "/transactions");
    }
}).RequireAuthorization();

app.MapGet("/reports", async (HttpContext context, string? from, string? to,
    SalesDatabase database, IAntiforgery antiforgery, IOptions<OrganizationOptions> organization) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var filter = ResolveDateFilter(from, to, null);
    var csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    try
    {
        var sales = await database.GetSalesAsync(1000, filter.From, filter.To);
        return Results.Content(ReportsPage(organization.Value.Name,
            context.User.Identity?.Name ?? "Administrator", csrfToken, filter.From, filter.To, sales,
            BuildReportRows(sales)), "text/html");
    }
    catch (Exception exception) when (IsDatabaseException(exception))
    {
        return DatabaseUnavailable(organization.Value.Name, context.User.Identity?.Name ?? "Administrator",
            csrfToken, "/reports");
    }
}).RequireAuthorization();

app.Run();

static bool IsDatabaseException(Exception exception) =>
    exception is Microsoft.Data.SqlClient.SqlException or TimeoutException or InvalidOperationException;

static IResult DatabaseUnavailable(string organization, string username, string csrfToken, string retryPath) =>
    Results.Content(DashboardUnavailable(organization, username, csrfToken, retryPath), "text/html",
        statusCode: StatusCodes.Status503ServiceUnavailable);

static bool IsAuthorized(HttpContext context, SecurityOptions security)
{
    if (context.User.Identity?.IsAuthenticated == true) return true;
    if (SecureEquals(context.Request.Headers["X-API-Key"], security.ApiKey)) return true;
    return false;
}

static bool SecureEquals(string? supplied, string expected)
{
    if (string.IsNullOrWhiteSpace(supplied) || string.IsNullOrWhiteSpace(expected)) return false;
    var left = Encoding.UTF8.GetBytes(supplied);
    var right = Encoding.UTF8.GetBytes(expected);
    return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
}

static string H(string? value) => WebUtility.HtmlEncode(value ?? "");

static string Csv(string? value)
{
    var safe = value ?? "";
    if (safe.Length > 0 && "=+-@".Contains(safe[0])) safe = "'" + safe;
    return $"\"{safe.Replace("\"", "\"\"")}\"";
}

static IResult? Validate<T>(T request)
{
    var results = new List<ValidationResult>();
    Validator.TryValidateObject(request!, new ValidationContext(request!), results, true);
    if (request is SaleRequest sale && sale.PaymentDate == default)
        results.Add(new ValidationResult("Payment date is required.", [nameof(SaleRequest.PaymentDate)]));
    if (request is CostRequest cost && cost.CostDate == default)
        results.Add(new ValidationResult("Cost date is required.", [nameof(CostRequest.CostDate)]));
    if (results.Count == 0) return null;
    var errors = results
        .SelectMany(result => result.MemberNames.DefaultIfEmpty(string.Empty)
            .Select(member => (member, message: result.ErrorMessage ?? "Invalid value.")))
        .GroupBy(item => item.member)
        .ToDictionary(group => group.Key, group => group.Select(item => item.message).Distinct().ToArray());
    return Results.ValidationProblem(errors);
}

static (DateOnly? From, DateOnly? To, string Period) ResolveDateFilter(string? from, string? to, string? period)
{
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Dubai").DateTime);
    if (string.Equals(period, "today", StringComparison.OrdinalIgnoreCase))
        return (today, today, "today");
    if (string.Equals(period, "week", StringComparison.OrdinalIgnoreCase))
    {
        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        return (today.AddDays(-daysSinceMonday), today, "week");
    }
    if (string.Equals(period, "month", StringComparison.OrdinalIgnoreCase))
        return (new DateOnly(today.Year, today.Month, 1), today, "month");

    var hasFrom = DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var parsedFrom);
    var hasTo = DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var parsedTo);
    DateOnly? filterFrom = hasFrom ? parsedFrom : null;
    DateOnly? filterTo = hasTo ? parsedTo : null;
    if (filterFrom is not null && filterTo is not null && filterFrom > filterTo)
        (filterFrom, filterTo) = (filterTo, filterFrom);
    return (filterFrom, filterTo, filterFrom is not null || filterTo is not null ? "custom" : "all");
}

static IReadOnlyList<Sale> ApplySaleFilters(IReadOnlyList<Sale> sales, string? search,
    string? paymentMethod, string? paymentStatus)
{
    IEnumerable<Sale> query = sales;
    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim();
        query = query.Where(s => s.CustomerName.Contains(term, StringComparison.OrdinalIgnoreCase)
            || s.OrderId.Contains(term, StringComparison.OrdinalIgnoreCase)
            || s.InvoiceNumber.Contains(term, StringComparison.OrdinalIgnoreCase)
            || s.ReceiptNumber.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
    if (!string.IsNullOrWhiteSpace(paymentMethod))
        query = query.Where(s => string.Equals(s.PaymentMethod, paymentMethod.Trim(), StringComparison.OrdinalIgnoreCase));
    if (!string.IsNullOrWhiteSpace(paymentStatus)
        && !string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
        return [];
    return query.ToArray();
}

static DateTimeOffset ToDubaiTime(DateTimeOffset value) =>
    TimeZoneInfo.ConvertTimeBySystemTimeZoneId(value, "Asia/Dubai");

static string BuildTransactionRows(IReadOnlyList<Sale> sales) => string.Join("", sales.Select(s =>
    $"<tr><td data-sort='{s.PaymentDate:O}'>{ToDubaiTime(s.PaymentDate):dd MMM yyyy}<small>{ToDubaiTime(s.PaymentDate):hh:mm tt}</small></td>" +
    $"<td class='invoice'>{H(s.ReceiptNumber)}</td><td>{H(s.OrderId)}</td><td><strong>{H(s.CustomerName)}</strong></td><td>{H(s.CustomerEmail)}</td>" +
    $"<td>{H(s.ItemDescription)}</td><td>{H(s.PaymentMethod)}</td><td><span class='status paid'>Paid</span></td>" +
    $"<td class='money' data-sort='{s.Total}'>{s.Total:N2}</td><td class='row-actions'><button class='row-action details-button' type='button' data-transaction-id='{s.Id}'>View Details</button><a class='row-action' href='/api/sales/{s.Id}/receipt'>Download Receipt</a></td></tr>"));

static string BuildRecentRows(IReadOnlyList<Sale> sales) => string.Join("", sales.Take(10).Select(s =>
    $"<tr><td>{ToDubaiTime(s.PaymentDate):dd MMM yyyy}<small>{ToDubaiTime(s.PaymentDate):hh:mm tt}</small></td>" +
    $"<td class='invoice'>{H(s.ReceiptNumber)}</td><td>{H(s.OrderId)}</td><td><strong>{H(s.CustomerName)}</strong></td>" +
    $"<td>{H(s.ItemDescription)}</td><td class='money'>{s.Total:N2}</td><td><a class='row-action' href='/transactions?search={Uri.EscapeDataString(s.ReceiptNumber)}'>View</a></td></tr>"));

static string BuildReportRows(IReadOnlyList<Sale> sales) => string.Join("", sales.Select(s =>
    $"<tr><td>{ToDubaiTime(s.PaymentDate):dd MMM yyyy}<small>{ToDubaiTime(s.PaymentDate):hh:mm tt}</small></td>" +
    $"<td class='invoice'>{H(s.ReceiptNumber)}</td><td>{H(s.OrderId)}</td><td>{H(s.CustomerName)}</td>" +
    $"<td>{H(s.ItemDescription)}</td><td>{H(s.PaymentMethod)}</td><td class='money'>{s.Total:N2}</td></tr>"));

static string TransactionFilterQuery(DateOnly? from, DateOnly? to, string? search,
    string? paymentMethod, string? paymentStatus)
{
    var values = new List<string>();
    if (from is not null) values.Add($"from={from:yyyy-MM-dd}");
    if (to is not null) values.Add($"to={to:yyyy-MM-dd}");
    if (!string.IsNullOrWhiteSpace(search)) values.Add($"search={Uri.EscapeDataString(search)}");
    if (!string.IsNullOrWhiteSpace(paymentMethod)) values.Add($"paymentMethod={Uri.EscapeDataString(paymentMethod)}");
    if (!string.IsNullOrWhiteSpace(paymentStatus)) values.Add($"paymentStatus={Uri.EscapeDataString(paymentStatus)}");
    return values.Count == 0 ? "" : "?" + string.Join("&", values);
}

static string LoginPage(string organization, string csrfToken, string? error = null) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="theme-color" content="#f8f9fa"><title>Sign in | Sales &amp; Receipt Management</title><link rel="stylesheet" href="/css/login.css"></head>
<body><div class="auth-layout"><main class="login-card" aria-labelledby="login-title"><header class="login-header"><img class="login-logo" src="/assets/fbma-logo.jpg" alt="Fatima Bint Mubarak Ladies Sports Academy"><h1 id="login-title">Sales &amp; Receipt Management</h1><p>Sign in to your account</p></header>
{{{(error is null ? "" : $"<div class='form-alert' role='alert'><span aria-hidden='true'>!</span><p>{H(error)}</p></div>")}}}
<form id="login-form" method="post" action="/login" novalidate><input type="hidden" name="__RequestVerificationToken" value="{{{H(csrfToken)}}}"><div class="field"><label for="username">User ID</label><input id="username" name="username" type="text" autocomplete="username" aria-describedby="username-error" required autofocus><p class="field-error" id="username-error" aria-live="polite"></p></div><div class="field"><label for="password">Password</label><div class="password-control"><input id="password" name="password" type="password" autocomplete="current-password" aria-describedby="password-error" required><button id="password-toggle" class="password-toggle" type="button" aria-label="Show password" aria-pressed="false"><svg class="eye-open" viewBox="0 0 24 24" aria-hidden="true"><path d="M2.5 12s3.5-6 9.5-6 9.5 6 9.5 6-3.5 6-9.5 6-9.5-6-9.5-6Z"/><circle cx="12" cy="12" r="2.5"/></svg><svg class="eye-closed" viewBox="0 0 24 24" aria-hidden="true"><path d="m3 3 18 18M10.6 6.2A10.4 10.4 0 0 1 12 6c6 0 9.5 6 9.5 6a17 17 0 0 1-2.3 3M6.1 6.1C3.7 7.8 2.5 12 2.5 12s3.5 6 9.5 6c1.4 0 2.7-.3 3.8-.8M9.9 9.9a3 3 0 0 0 4.2 4.2"/></svg></button></div><p class="field-error" id="password-error" aria-live="polite"></p></div><button id="submit-button" class="submit-button" type="submit"><span class="button-label">Sign In</span><span class="button-loading" aria-hidden="true"><span class="spinner"></span>Signing in…</span></button></form></main><footer class="auth-footer"><p>Authorized personnel only.</p><p>© {{{DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(4)).Year}}} Fatima Bint Mubarak Ladies Sports Academy. All rights reserved.</p></footer></div><script src="/js/login.js" defer></script></body></html>
""";

static string DashboardPage(string organization, string username, string csrfToken,
    IReadOnlyList<Sale> transactions) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="theme-color" content="#781832"><title>Dashboard | {{{H(organization)}}}</title><link rel="stylesheet" href="/css/dashboard.css"></head><body>
{{{PortalHeader(organization, username, csrfToken, "dashboard")}}}
<main class="wrap"><div class="page-title"><div><h1>Dashboard</h1><p>Overview of verified customer payments and receipts.</p></div></div>
<section class="kpis dashboard-kpis" aria-label="Transaction summary"><article class="kpi"><div class="kpi-head"><span class="icon collected">↗</span><span>Total Collected</span></div><strong>{{{transactions.Sum(s => s.Total):N2}}} <small>AED</small></strong></article><article class="kpi"><div class="kpi-head"><span class="icon transactions">≡</span><span>Total Transactions</span></div><strong>{{{transactions.Count:N0}}}</strong></article><article class="kpi"><div class="kpi-head"><span class="icon invoices">▤</span><span>Total Receipts</span></div><strong>{{{transactions.Select(s => s.ReceiptNumber).Distinct().Count():N0}}}</strong></article></section>
<section class="panel table-panel"><div class="panel-head"><div><h2>Recent Transactions</h2></div><a class="button secondary" href="/transactions">View all transactions</a></div><div class="table-scroll"><table class="recent-table"><thead><tr><th>Date &amp; Time</th><th>Receipt</th><th>Order ID</th><th>Customer</th><th>Item / Activity</th><th>Total (AED)</th><th>Actions</th></tr></thead><tbody>{{{(transactions.Count == 0 ? "<tr class='server-empty'><td colspan='7'><div class='empty-state'><strong>No transactions recorded</strong><p>The database connection succeeded, but no transaction records were found.</p></div></td></tr>" : BuildRecentRows(transactions))}}}</tbody></table></div></section>
</main><script src="/js/dashboard.js" defer></script></body></html>
""";

static string ReportsPage(string organization, string username, string csrfToken, DateOnly? from, DateOnly? to,
    IReadOnlyList<Sale> transactions, string rows) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="theme-color" content="#781832"><title>Reports | {{{H(organization)}}}</title><link rel="stylesheet" href="/css/dashboard.css"></head><body>
{{{PortalHeader(organization, username, csrfToken, "reports")}}}
<main class="wrap"><div class="page-title"><div><h1>Reports</h1><p>Date-wise transaction reporting and exports.</p></div></div>
<form class="report-filters panel" method="get" action="/reports"><label><span>From date</span><input type="date" name="from" value="{{{from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""}}}"></label><label><span>To date</span><input type="date" name="to" value="{{{to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""}}}"></label><button class="button primary" type="submit">Apply dates</button><a class="button secondary" href="/reports">Reset</a><a class="button secondary export-action" href="/sales/export.pdf{{{TransactionFilterQuery(from, to, null, null, null)}}}">Export PDF</a></form>
<section class="report-summary" aria-label="Report summary"><div><span>Total Collected</span><strong>{{{transactions.Sum(s => s.Total):N2}}} <small>AED</small></strong></div><div><span>Total Transactions</span><strong>{{{transactions.Count:N0}}}</strong></div></section>
<section class="panel table-panel"><div class="panel-head"><div><h2>Filtered Transaction Records</h2></div></div><div class="table-scroll"><table class="report-table"><thead><tr><th>Date &amp; Time</th><th>Receipt</th><th>Order ID</th><th>Customer</th><th>Item / Activity</th><th>Payment Method</th><th>Total (AED)</th></tr></thead><tbody>{{{(string.IsNullOrEmpty(rows) ? "<tr class='server-empty'><td colspan='7'><div class='empty-state'><strong>No transactions found</strong><p>The database connection succeeded, but no records match this date range.</p></div></td></tr>" : rows)}}}</tbody></table></div></section>
</main><script src="/js/dashboard.js" defer></script></body></html>
""";

static string PortalHeader(string organization, string username, string csrfToken, string active) => $$$"""
<header class="topbar"><a class="brand" href="/" aria-label="FBMA dashboard"><img src="/assets/fbma-logo.jpg" alt="FBMA"><span><strong>{{{H(organization)}}}</strong><small>Sales &amp; Receipt Management</small></span></a><button class="nav-toggle" type="button" aria-label="Toggle navigation" aria-expanded="false">☰</button><nav class="main-nav" aria-label="Primary navigation"><a class="{{{(active == "dashboard" ? "active" : "")}}}" href="/">Dashboard</a><a class="{{{(active == "transactions" ? "active" : "")}}}" href="/transactions">Transactions</a><a class="{{{(active == "bookings" ? "active" : "")}}}" href="/live-bookings">Live Booking Management</a><a class="{{{(active == "reports" ? "active" : "")}}}" href="/reports">Reports</a></nav><div class="account"><span class="avatar" aria-hidden="true">{{{H(username[..1].ToUpperInvariant())}}}</span><span><strong>{{{H(username)}}}</strong><small>Administrator</small></span><form method="post" action="/logout"><input type="hidden" name="__RequestVerificationToken" value="{{{H(csrfToken)}}}"><button class="signout" type="submit">Sign out</button></form></div></header>
""";

static string TransactionsPage(string organization, string username, string csrfToken, DateOnly? from, DateOnly? to,
    string period, string? search, string? paymentMethod, string? paymentStatus, IReadOnlyList<Sale> transactions,
    IReadOnlyList<string> methods, string rows) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="theme-color" content="#781832"><title>Sales &amp; Receipt Management | {{{H(organization)}}}</title>
<link rel="stylesheet" href="/css/dashboard.css"></head><body>
{{{PortalHeader(organization, username, csrfToken, "transactions")}}}
<main class="wrap"><div class="page-title"><div><h1>Transactions</h1><p>Search and manage verified customer payments and generated receipts.</p></div><div class="period-label">{{{PeriodLabel(period, from, to)}}}</div></div>
<section class="panel table-panel primary-section"><div class="panel-head"><div><h2>Transaction Records</h2></div><a class="button primary" href="/sales/export.pdf{{{TransactionFilterQuery(from, to, search, paymentMethod, paymentStatus)}}}">Export filtered PDF</a></div><form class="transaction-filters" method="get" action="/transactions"><label class="search"><span>Search</span><input name="search" type="search" value="{{{H(search)}}}" placeholder="Customer, order ID or receipt number"></label><label><span>From date</span><input type="date" name="from" value="{{{from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""}}}"></label><label><span>To date</span><input type="date" name="to" value="{{{to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""}}}"></label><label><span>Payment method</span><select name="paymentMethod"><option value="">All methods</option>{{{string.Join("", methods.Select(method => $"<option value='{H(method)}' {(string.Equals(method, paymentMethod, StringComparison.OrdinalIgnoreCase) ? "selected" : "")}>{H(method)}</option>"))}}}</select></label><label><span>Payment status</span><select name="paymentStatus"><option value="">All statuses</option><option value="paid" {{{(string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase) ? "selected" : "")}}}>Paid</option></select></label><div class="filter-actions"><button class="button primary" type="submit">Apply filters</button><a class="button secondary" href="/transactions">Reset</a></div></form><div class="quick-dates"><span>Quick range:</span><a class="{{{(period == "today" ? "active" : "")}}}" href="/transactions?period=today">Today</a><a class="{{{(period == "week" ? "active" : "")}}}" href="/transactions?period=week">This week</a><a class="{{{(period == "month" ? "active" : "")}}}" href="/transactions?period=month">This month</a><a class="{{{(period == "all" ? "active" : "")}}}" href="/transactions">All time</a></div><div class="table-scroll"><table id="sales-table"><thead><tr><th data-column="0">Transaction Date &amp; Time</th><th data-column="1">Receipt Number</th><th data-column="2">Order ID</th><th data-column="3">Customer Name</th><th>Customer Email</th><th data-column="5">Item / Activity</th><th data-column="6">Payment Method</th><th>Payment Status</th><th data-column="8" data-type="number">Total Amount (AED)</th><th>Actions</th></tr></thead><tbody>{{{(string.IsNullOrEmpty(rows) ? "<tr class='server-empty'><td colspan='10'><div class='empty-state'><strong>No transactions found</strong><p>The database connection succeeded, but no records match the selected filters.</p></div></td></tr>" : rows)}}}</tbody></table></div><div class="table-footer"><span id="sales-count">{{{transactions.Count}}} transactions</span><div class="pagination"><button id="prev-page" type="button">Previous</button><span id="page-label">Page 1</span><button id="next-page" type="button">Next</button></div></div></section>
</main><div id="details-backdrop" class="drawer-backdrop" hidden></div><aside id="transaction-drawer" class="transaction-drawer" aria-hidden="true" aria-labelledby="drawer-title"><div class="drawer-head"><div><small>Transaction details</small><h2 id="drawer-title">Payment record</h2></div><button id="close-drawer" type="button" aria-label="Close transaction details">×</button></div><div id="drawer-content" class="drawer-content"><div class="drawer-loading">Loading transaction…</div></div></aside><script src="/js/dashboard.js" defer></script></body></html>
""";

static string DashboardUnavailable(string organization, string username, string csrfToken, string retryPath) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Dashboard unavailable | {{{H(organization)}}}</title><link rel="stylesheet" href="/css/dashboard.css"></head><body><header class="topbar"><a class="brand" href="/"><img src="/assets/fbma-logo.jpg" alt="FBMA"><span><strong>{{{H(organization)}}}</strong><small>Sales &amp; Receipt Management</small></span></a><div class="account"><span class="avatar">{{{H(username[..1].ToUpperInvariant())}}}</span><span><strong>{{{H(username)}}}</strong><small>Administrator</small></span><form method="post" action="/logout"><input type="hidden" name="__RequestVerificationToken" value="{{{H(csrfToken)}}}"><button class="signout" type="submit">Sign out</button></form></div></header><main class="unavailable"><div class="error-icon">!</div><h1>Transaction data is unavailable</h1><p>The portal could not connect to the transaction database. No zero values have been substituted. Please try again.</p><a class="button primary" href="{{{H(retryPath)}}}">Retry</a></main></body></html>
""";

static string PeriodLabel(string period, DateOnly? from, DateOnly? to) => period switch
{
    "today" => "Today",
    "week" => "This week",
    "month" => "This month",
    "custom" => $"{from?.ToString("dd MMM yyyy") ?? "Start"} – {to?.ToString("dd MMM yyyy") ?? "Today"}",
    _ => "All time"
};

static string LiveBookingPage(string organization, string username, string csrfToken) => $$$"""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Live Booking Management | {{{H(organization)}}}</title><style>
:root{color-scheme:light;--ink:#18181b;--muted:#71717a;--line:#e4e4e7;--surface:#fff;--canvas:#f5f5f6;--brand:#6c1830;--green:#15803d;--red:#b42318}
*{box-sizing:border-box}body{margin:0;background:var(--canvas);color:var(--ink);font:14px/1.45 Arial,"Noto Sans Arabic",sans-serif}
a{color:inherit;text-decoration:none}.top{min-height:72px;padding:12px clamp(16px,3vw,40px);background:var(--surface);border-bottom:1px solid var(--line);display:flex;justify-content:space-between;align-items:center;gap:18px}
.top h1{font-size:21px;line-height:1.25;margin:0 0 3px;font-weight:650;letter-spacing:-.02em}.subtitle{color:var(--muted);font-size:13px}.account,.actions,.quick-filters{display:flex;align-items:center;flex-wrap:wrap;gap:9px}
.account{font-size:13px}.account form{margin:0}.button,button{min-height:38px;border:1px solid var(--line);border-radius:7px;padding:8px 12px;background:#fff;color:var(--ink);font:inherit;font-weight:600;cursor:pointer;display:inline-flex;align-items:center;justify-content:center;gap:7px}.button:hover,button:hover{background:#fafafa}.primary{background:var(--brand);color:#fff;border-color:var(--brand)}.primary:hover{background:#571227}.button:disabled,button:disabled{opacity:.6;cursor:wait}
.wrap{width:min(1480px,96%);margin:24px auto 28px}.live-meta{display:flex;align-items:center;gap:12px;margin:0 0 16px;color:var(--muted);font-size:12px}.live-pill{display:inline-flex;align-items:center;gap:6px;border-radius:20px;padding:3px 9px;background:#ecfdf3;color:#166534;font-weight:600}.live-pill:before{content:"";width:7px;height:7px;border-radius:50%;background:#22a447}.live-pill.pending{background:#f4f4f5;color:#52525b}.live-pill.pending:before{background:#a1a1aa}.live-pill.offline{background:#fef2f2;color:#991b1b}.live-pill.offline:before{background:#dc2626}
.cards{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:14px;margin-bottom:20px}.card{background:var(--surface);border:1px solid var(--line);border-radius:9px;padding:16px 18px;min-height:98px}.card-label{color:var(--muted);font-size:13px}.card-value{font-size:27px;font-weight:650;letter-spacing:-.03em;margin-top:6px}.card-note{color:var(--muted);font-size:11px;margin-top:3px}
.panel{background:var(--surface);border:1px solid var(--line);border-radius:9px;overflow:hidden}.panel-head{padding:17px 18px 14px;display:flex;justify-content:space-between;align-items:center;gap:12px}.panel-head h2{margin:0;font-size:16px;font-weight:650}.filter-area{padding:0 18px 16px;border-bottom:1px solid var(--line)}.filters{display:grid;grid-template-columns:minmax(200px,1.8fr) minmax(150px,1fr) repeat(4,minmax(135px,1fr));gap:10px}
[hidden]{display:none!important}.filters label{display:grid;gap:5px;color:#52525b;font-size:12px;font-weight:600}.filters input,.filters select{width:100%;min-height:38px;padding:8px 10px;border:1px solid #d4d4d8;border-radius:6px;background:#fff;color:var(--ink);font:inherit;font-weight:400}.filters input:focus,.filters select:focus{outline:2px solid #6c183033;border-color:var(--brand)}
.quick-row{display:flex;justify-content:space-between;align-items:center;gap:12px;margin-top:12px}.quick-filters{gap:6px}.quick-filters button{min-height:31px;padding:5px 10px;font-size:12px;font-weight:500;color:#52525b}.quick-filters button.active{border-color:#a1a1aa;color:var(--ink);background:#f4f4f5}.clear{padding-inline:10px;color:#52525b;font-size:12px;min-height:31px}
.table-scroll{max-height:min(65vh,760px);min-height:160px;overflow:auto}table{width:100%;border-collapse:separate;border-spacing:0;text-align:left;white-space:nowrap}th,td{padding:0 14px;text-align:left;border-bottom:1px solid #eeeeef}th{position:sticky;top:0;z-index:2;height:42px;background:#fafafa;color:#52525b;font-size:12px;font-weight:650}th button{border:0;background:transparent;padding:0;min-height:unset;font:inherit;color:inherit;font-weight:inherit}th button:hover{background:transparent;color:var(--ink)}td{height:50px;font-size:13px;color:#3f3f46}tbody tr:hover{background:#fafafa}.customer{font-weight:600;color:#18181b}.subtle{color:#71717a}.tag{display:inline-flex;border:1px solid #e4e4e7;border-radius:20px;padding:3px 8px;color:#52525b;font-size:11px}.empty{text-align:center;color:var(--muted);padding:48px 16px;white-space:normal}.skeleton{display:inline-block;width:90px;height:12px;border-radius:4px;background:#ededee}
.table-footer{min-height:55px;padding:10px 16px;display:flex;justify-content:space-between;align-items:center;gap:14px;color:var(--muted);font-size:12px}.pagination{display:flex;align-items:center;gap:8px}.pagination select{min-height:32px;border:1px solid var(--line);border-radius:6px;background:#fff;padding:4px 8px;font:inherit}.pagination button{min-height:31px;padding:5px 10px;font-size:12px}.error-banner{display:none;margin:0 0 16px;padding:10px 13px;border:1px solid #fecaca;border-radius:7px;background:#fff7f7;color:#991b1b;font-size:13px}.error-banner.visible{display:block}
@media(max-width:1050px){.filters{grid-template-columns:repeat(3,minmax(0,1fr))}.cards{gap:10px}}
@media(max-width:700px){.top{align-items:flex-start;flex-direction:column;padding:14px 4%}.account{width:100%;justify-content:space-between}.wrap{width:92%;margin:18px auto}.cards{grid-template-columns:repeat(2,minmax(0,1fr));gap:9px}.card{min-height:88px;padding:13px}.card-value{font-size:23px}.filters{grid-template-columns:repeat(2,minmax(0,1fr))}.filter-search{grid-column:span 2}.panel-head{align-items:flex-start;padding:14px}.filter-area{padding:0 14px 14px}.quick-row{align-items:flex-start;flex-direction:column}.table-scroll{max-height:62vh}table{min-width:940px}.table-footer{align-items:flex-start;flex-direction:column}.pagination{width:100%;justify-content:space-between}}
@media(max-width:420px){.account{gap:6px;font-size:12px}.account .button, .account button{padding:7px 9px}.cards{gap:7px}.filters{grid-template-columns:1fr}.filter-search{grid-column:auto}.actions .button,.actions button{padding-inline:9px}}
</style></head><body><header class="top"><div><h1>Live Booking Management</h1><div class="subtitle">{{{H(organization)}}}</div></div><div class="account"><a class="button" href="/">Dashboard</a><a class="button" href="/transactions">Transactions</a><a class="button primary" href="/live-bookings" aria-current="page">Live Booking Management</a><a class="button" href="/reports">Reports</a><span>{{{H(username)}}}</span><form method="post" action="/logout"><input type="hidden" name="__RequestVerificationToken" value="{{{H(csrfToken)}}}"><button type="submit">Sign Out</button></form></div></header><main class="wrap">
<div class="live-meta"><span id="live-indicator" class="live-pill pending">Connecting</span><span id="updated">Waiting for first synchronization…</span></div><div id="connection-warning" class="error-banner" role="status"></div>
<section class="cards" aria-label="Booking summary"><article class="card"><div class="card-label">Total Bookings</div><div class="card-value" id="total-count"><span class="skeleton"></span></div><div class="card-note">All active confirmed bookings</div></article><article class="card"><div class="card-label">Today's Bookings</div><div class="card-value" id="today-count"><span class="skeleton"></span></div><div class="card-note">Booking date in Asia/Dubai</div></article><article class="card"><div class="card-label">Paid Facility Bookings</div><div class="card-value" id="paid-count"><span class="skeleton"></span></div><div class="card-note">Classified as Paid Facility</div></article><article class="card"><div class="card-label">Community Hub Bookings</div><div class="card-value" id="community-count"><span class="skeleton"></span></div><div class="card-note">Classified as Community Hub free</div></article></section>
<section class="panel"><div class="panel-head"><h2>Booking Records</h2><div class="actions"><button id="refresh" type="button" aria-label="Refresh bookings">Refresh</button><a id="export" class="button primary" href="/live-bookings/export.xlsx" aria-label="Export all filtered bookings to Excel">↓ Export Excel</a></div></div>
<div class="filter-area"><div class="filters"><label class="filter-search">Customer or staff name<input id="search" type="search" placeholder="Search names"></label><label id="reference-filter" hidden>Booking reference<input id="reference" type="search" placeholder="Search reference"></label><label>From date<input id="from-date" type="date"></label><label>To date<input id="to-date" type="date"></label><label>Facility<select id="facility"><option value="">All facilities</option></select></label><label>Booking type<select id="booking-type"><option value="">All types</option><option value="Paid Facility">Paid Facility</option><option value="Community Hub – Free">Community Hub – Free</option></select></label><label id="status-filter" hidden>Booking status<select id="status"><option value="">All statuses</option></select></label></div><div class="quick-row"><div class="quick-filters" aria-label="Quick date filters"><button type="button" data-range="today">Today</button><button type="button" data-range="tomorrow">Tomorrow</button><button type="button" data-range="week">This Week</button><button type="button" data-range="month">This Month</button><button type="button" data-range="all" class="active">All Dates</button></div><button id="clear-filters" class="clear" type="button">Clear Filters</button></div></div>
<div class="table-scroll" id="table-scroll"><table><thead><tr><th><button data-sort="customerName">Customer / Staff Name <span></span></button></th><th><button data-sort="facility">Facility <span></span></button></th><th>Booking Type</th><th><button data-sort="bookingDate">Booking Date <span></span></button></th><th>Booking Time</th><th><button data-sort="bookedOn">Booked On <span></span></button></th><th id="reference-heading" hidden>Booking Reference</th><th id="status-heading" hidden>Booking Status</th></tr></thead><tbody id="rows"><tr><td class="empty" colspan="8"><span class="skeleton"></span> &nbsp; Loading bookings…</td></tr></tbody></table></div>
<div class="table-footer"><span id="record-count">Loading bookings…</span><div class="pagination"><label for="page-size">Rows</label><select id="page-size"><option>25</option><option>50</option><option>100</option></select><button id="previous" type="button" aria-label="Previous page">‹</button><span id="page-label">Page 1 of 1</span><button id="next" type="button" aria-label="Next page">›</button></div></div></section></main><script src="/js/live-bookings.js" defer></script></body></html>
""";
