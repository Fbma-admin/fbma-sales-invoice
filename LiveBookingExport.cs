using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace FBMA.SalesManagement;

public sealed record LiveBookingFilters(
    string? Search,
    string? Reference,
    DateOnly? From,
    DateOnly? To,
    string? Facility,
    string? BookingType,
    string? Status)
{
    public bool Matches(LiveBooking booking)
    {
        var bookingDate = LiveBookingExport.ToDubaiTime(booking.BookingDate);
        return (string.IsNullOrWhiteSpace(Search) ||
                (booking.CustomerName?.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase) ?? false)) &&
               (string.IsNullOrWhiteSpace(Reference) ||
                (booking.BookingReference?.Contains(Reference.Trim(), StringComparison.OrdinalIgnoreCase) ?? false)) &&
               (!From.HasValue || DateOnly.FromDateTime(bookingDate) >= From.Value) &&
               (!To.HasValue || DateOnly.FromDateTime(bookingDate) <= To.Value) &&
               (string.IsNullOrWhiteSpace(Facility) ||
                string.Equals(booking.Facility, Facility, StringComparison.OrdinalIgnoreCase)) &&
               (string.IsNullOrWhiteSpace(BookingType) ||
                string.Equals(booking.BookingType, BookingType, StringComparison.OrdinalIgnoreCase)) &&
               (string.IsNullOrWhiteSpace(Status) ||
                string.Equals(booking.BookingStatus, Status, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record LiveBookingSummary(
    int TotalBookings,
    int TodaysBookings,
    int PaidFacilityBookings,
    int CommunityHubBookings);

public sealed record LiveBookingPageResponse(
    IReadOnlyList<LiveBooking> Data,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<string> Facilities,
    IReadOnlyList<string> Statuses,
    bool HasReference,
    bool HasStatus,
    LiveBookingSummary Summary);

public static class LiveBookingQuery
{
    public static LiveBookingPageResponse Create(
        IReadOnlyList<LiveBooking> bookings,
        LiveBookingFilters filters,
        string? sort,
        string? direction,
        int? requestedPage,
        int? requestedPageSize)
    {
        var pageSize = requestedPageSize is 25 or 50 or 100 ? requestedPageSize.Value : 25;
        var page = Math.Max(1, requestedPage ?? 1);
        var matches = bookings.Where(filters.Matches).ToArray();
        page = Math.Min(page, Math.Max(1, (matches.Length + pageSize - 1) / pageSize));
        var descending = !string.Equals(direction, "asc", StringComparison.OrdinalIgnoreCase);
        var ordered = sort?.ToLowerInvariant() switch
        {
            "customername" => descending
                ? matches.OrderBy(booking => booking.CustomerName, StringComparer.OrdinalIgnoreCase).Reverse()
                : matches.OrderBy(booking => booking.CustomerName, StringComparer.OrdinalIgnoreCase),
            "facility" => descending
                ? matches.OrderBy(booking => booking.Facility, StringComparer.OrdinalIgnoreCase).Reverse()
                : matches.OrderBy(booking => booking.Facility, StringComparer.OrdinalIgnoreCase),
            "bookingdate" => descending
                ? matches.OrderByDescending(booking => LiveBookingExport.ToDubaiTime(booking.BookingDate))
                : matches.OrderBy(booking => LiveBookingExport.ToDubaiTime(booking.BookingDate)),
            _ => descending
                ? matches.OrderByDescending(booking => LiveBookingExport.ToDubaiTime(booking.BookedOn))
                : matches.OrderBy(booking => LiveBookingExport.ToDubaiTime(booking.BookedOn))
        };
        var dubaiToday = DateOnly.FromDateTime(LiveBookingExport.ToDubaiTime(DateTime.UtcNow));
        var summary = new LiveBookingSummary(
            bookings.Count,
            bookings.Count(booking => DateOnly.FromDateTime(LiveBookingExport.ToDubaiTime(booking.BookingDate)) == dubaiToday),
            bookings.Count(booking => IsPaidFacility(booking.BookingType)),
            bookings.Count(booking => booking.BookingType?.Contains("Community Hub", StringComparison.OrdinalIgnoreCase) == true));
        var facilities = bookings.Select(booking => booking.Facility).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var statuses = bookings.Select(booking => booking.BookingStatus).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        return new LiveBookingPageResponse(
            ordered.Skip((page - 1) * pageSize).Take(pageSize).ToArray(),
            matches.Length,
            page,
            pageSize,
            facilities.Select(value => value!).ToArray(),
            statuses.Select(value => value!).ToArray(),
            bookings.Any(booking => !string.IsNullOrWhiteSpace(booking.BookingReference)),
            statuses.Length > 0,
            summary);
    }

    private static bool IsPaidFacility(string? bookingType) =>
        string.Equals(bookingType, "Paid", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(bookingType, "Paid Facility", StringComparison.OrdinalIgnoreCase);
}

public static class LiveBookingExport
{
    private static readonly TimeZoneInfo DubaiTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Dubai");
    private static readonly string[] Headings =
    [
        "Customer / Staff Name", "Facility", "Booking Type", "Booking Date",
        "Booking Time", "Booked On", "Booking Reference", "Booking Status"
    ];

    public static DateTime ToDubaiTime(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => TimeZoneInfo.ConvertTimeFromUtc(value, DubaiTimeZone),
        DateTimeKind.Local => TimeZoneInfo.ConvertTime(value, DubaiTimeZone),
        _ => value
    };

    public static string FormatBookingTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return Regex.Replace(value, @"\b(\d{1,2}):(\d{2})(?::\d{2})?\s*(AM|PM)?\b", match =>
        {
            var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = match.Groups[2].Value;
            var period = match.Groups[3].Value;
            if (period.Length > 0)
            {
                var isPm = period.Equals("PM", StringComparison.OrdinalIgnoreCase);
                hour = hour % 12 + (isPm ? 12 : 0);
            }
            else if (hour > 23)
            {
                return match.Value;
            }
            var suffix = hour >= 12 ? "PM" : "AM";
            var displayHour = hour % 12 is 0 ? 12 : hour % 12;
            return $"{displayHour}:{minute} {suffix}";
        });
    }

    public static byte[] Create(IReadOnlyList<LiveBooking> bookings)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(archive, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Add(archive, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Add(archive, "xl/workbook.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Live Bookings" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Add(archive, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Add(archive, "xl/styles.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <numFmts count="2"><numFmt numFmtId="164" formatCode="dd mmm yyyy"/><numFmt numFmtId="165" formatCode="dd mmm yyyy hh:mm AM/PM"/></numFmts>
                  <fonts count="2"><font><sz val="11"/><name val="Arial"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Arial"/></font></fonts>
                  <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF3F3F46"/><bgColor indexed="64"/></patternFill></fill></fills>
                  <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                  <cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>
                  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
            Add(archive, "xl/worksheets/sheet1.xml", CreateWorksheet(bookings));
        }
        return output.ToArray();
    }

    private static string CreateWorksheet(IReadOnlyList<LiveBooking> bookings)
    {
        var widths = new[] { 30, 24, 25, 16, 24, 21, 24, 18 };
        var xml = new StringBuilder("""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <cols>
            """);
        for (var index = 0; index < widths.Length; index++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{index + 1}\" max=\"{index + 1}\" width=\"{widths[index]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData><row r=\"1\">");
        for (var column = 0; column < Headings.Length; column++)
            AppendTextCell(xml, CellReference(column, 1), Headings[column], 1);
        xml.Append("</row>");

        for (var index = 0; index < bookings.Count; index++)
        {
            var booking = bookings[index];
            var row = index + 2;
            var bookingDate = ToDubaiTime(booking.BookingDate);
            var bookedOn = ToDubaiTime(booking.BookedOn);
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{row}\">");
            AppendTextCell(xml, CellReference(0, row), booking.CustomerName ?? "");
            AppendTextCell(xml, CellReference(1, row), booking.Facility ?? "");
            AppendTextCell(xml, CellReference(2, row), booking.BookingType ?? "");
            AppendDateCell(xml, CellReference(3, row), bookingDate.Date, 2);
            AppendTextCell(xml, CellReference(4, row), FormatBookingTime(booking.BookingTime));
            AppendDateCell(xml, CellReference(5, row), bookedOn, 3);
            AppendTextCell(xml, CellReference(6, row), booking.BookingReference ?? "");
            AppendTextCell(xml, CellReference(7, row), booking.BookingStatus ?? "");
            xml.Append("</row>");
        }

        var lastRow = bookings.Count + 1;
        xml.Append(CultureInfo.InvariantCulture, $"</sheetData><autoFilter ref=\"A1:H{lastRow}\"/></worksheet>");
        return xml.ToString();
    }

    private static void AppendTextCell(StringBuilder xml, string reference, string value, int style = 0)
    {
        xml.Append(CultureInfo.InvariantCulture, $"<c r=\"{reference}\" t=\"inlineStr\" s=\"{style}\"><is><t xml:space=\"preserve\">{Escape(value)}</t></is></c>");
    }

    private static void AppendDateCell(StringBuilder xml, string reference, DateTime value, int style)
    {
        xml.Append(CultureInfo.InvariantCulture, $"<c r=\"{reference}\" s=\"{style}\"><v>{value.ToOADate().ToString(CultureInfo.InvariantCulture)}</v></c>");
    }

    private static string CellReference(int column, int row)
    {
        var letter = (char)('A' + column);
        return $"{letter}{row}";
    }

    private static string Escape(string value)
    {
        var safeText = new string(value.Where(character =>
            character is '\t' or '\n' or '\r' || character >= ' ').ToArray());
        return SecurityElement.Escape(safeText) ?? "";
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
