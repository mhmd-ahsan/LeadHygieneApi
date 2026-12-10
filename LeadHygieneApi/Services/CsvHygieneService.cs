using DnsClient;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DnsClient;
using LeadHygieneApi.Models;
using Microsoft.VisualBasic.FileIO;

namespace LeadHygieneApi.Services;

public class CsvHygieneService
{
    private const int MaxRows = 200_000;
    private const int MaxUniqueDomains = 50_000;
    private const int StaleAfterDays = 90;
    private const int MaxDnsConcurrency = 20;

    private static readonly LookupClient _dnsClient =
       new LookupClient(new LookupClientOptions
       {
           Timeout = TimeSpan.FromSeconds(4),
           Retries = 2,
           UseCache = true
       });

    // Basic email syntax validation.
    private static readonly Regex EmailRegex = new(
        @"^(?=.{1,254}$)(?!\.)(?!.*\.\.)[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+(?:[A-Za-z]{2,63}|xn--[A-Za-z0-9-]{2,59})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Common phone-number formats.
    private static readonly Regex PhoneRegex = new(
        @"^(?=.{5,25}$)(?=(?:\D*\d){5,})\+?\(?\d[\d\s().-]*\d\)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private enum MxStatus
    {
        Valid,
        Invalid,
        Unknown
    }

    // ISO dates first, then day-first dates.
    // Ambiguous dates such as 03/04/2026 are interpreted as 3 April 2026.
    private static readonly string[] SupportedDateFormats =
    {
        "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ssK",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFFK",
        "d/M/yyyy",
        "dd/MM/yyyy",
        "d-M-yyyy",
        "dd-MM-yyyy",
        "d.M.yyyy",
        "dd.MM.yyyy",
        "dd MMM yyyy",
        "d MMMM yyyy"
    };

    private const DateTimeStyles UtcStyles =
        DateTimeStyles.AssumeUniversal |
        DateTimeStyles.AdjustToUniversal;

    public CsvHygieneService()
    {
        //_dnsClient = new LookupClient(new LookupClientOptions
        //{
        //    Timeout = TimeSpan.FromSeconds(3),
        //    Retries = 1,
        //    UseCache = true
        //});
    }

    // =========================================================
    // MAIN CSV PROCESSING
    // =========================================================

    public async Task<CleanSummaryResponse> CleanCsvAsync(
        Stream csvStream,
        CancellationToken cancellationToken = default)
    {
        var headers = new List<string>();

        var records = new List<Dictionary<string, string>>();

        var extraFieldsPerRow = new List<string[]>();

        int maxExtraColumns = 0;

        // -----------------------------------------------------
        // 1. READ CSV
        // -----------------------------------------------------

        using (var parser = new TextFieldParser(
            csvStream,
            Encoding.UTF8,
            detectEncoding: true,
            leaveOpen: true))
        {
            parser.TextFieldType = FieldType.Delimited;
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;

            if (parser.EndOfData)
            {
                throw new InvalidDataException(
                    "The CSV file is empty.");
            }

            var headerFields = parser.ReadFields();

            if (headerFields == null || headerFields.Length == 0)
            {
                throw new InvalidDataException(
                    "CSV header row is missing.");
            }

            var seenHeaders = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            // Read and normalize headers.
            for (int i = 0; i < headerFields.Length; i++)
            {
                string header = headerFields[i].Trim();

                if (string.IsNullOrWhiteSpace(header))
                    header = $"column_{i + 1}";

                // Preserve original audit-related columns.
                if (header.Equals(
                        "hygiene_status",
                        StringComparison.OrdinalIgnoreCase) ||
                    header.Equals(
                        "status_reason",
                        StringComparison.OrdinalIgnoreCase))
                {
                    header = "original_" + header;
                }

                headers.Add(
                    GetUniqueHeader(header, seenHeaders));
            }

            // Read data rows.
            while (!parser.EndOfData)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fields = parser.ReadFields();

                // Skip completely blank rows.
                if (fields == null ||
                    fields.All(string.IsNullOrWhiteSpace))
                {
                    continue;
                }

                if (records.Count >= MaxRows)
                {
                    throw new InvalidDataException(
                        $"CSV exceeds the maximum of {MaxRows} rows.");
                }

                var row = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);

                // Map existing columns.
                for (int i = 0; i < headers.Count; i++)
                {
                    row[headers[i]] =
                        i < fields.Length
                            ? fields[i]
                            : string.Empty;
                }

                // Preserve extra values.
                string[] extraFields =
                    fields.Length > headers.Count
                        ? fields.Skip(headers.Count).ToArray()
                        : Array.Empty<string>();

                maxExtraColumns = Math.Max(
                    maxExtraColumns,
                    extraFields.Length);

                records.Add(row);
                extraFieldsPerRow.Add(extraFields);
            }
        }

        // -----------------------------------------------------
        // 2. EMPTY DATA CHECK
        // -----------------------------------------------------

        if (records.Count == 0)
            return new CleanSummaryResponse();

        // -----------------------------------------------------
        // 3. PRESERVE EXTRA CSV COLUMNS
        // -----------------------------------------------------

        var usedHeaders = new HashSet<string>(
            headers,
            StringComparer.OrdinalIgnoreCase);

        var extraColumnNames = new List<string>();

        for (int i = 1; i <= maxExtraColumns; i++)
        {
            string name = GetUniqueHeader(
                $"extra_column_{i}",
                usedHeaders);

            extraColumnNames.Add(name);
            headers.Add(name);
        }

        for (int i = 0; i < records.Count; i++)
        {
            var row = records[i];

            var extraFields = extraFieldsPerRow[i];

            for (int j = 0; j < extraFields.Length; j++)
            {
                row[extraColumnNames[j]] = extraFields[j];
            }
        }

        // -----------------------------------------------------
        // 4. DETECT COLUMNS
        // -----------------------------------------------------

        string emailCol = FindColumn(
            headers,
            "email",
            "email_1",
            "e-mail",
            "work_email",
            "business_email",
            "primary_email",
            "contact_email",
            "email_address",
            "work_email_address");

        if (string.IsNullOrWhiteSpace(emailCol))
        {
            throw new InvalidDataException(
                "No email column found. Add a header such as 'email' or 'work_email'.");
        }

        string dateCol = FindColumn(
            headers,
            "verified_date",
            "last_verified",
            "date_verified",
            "verified_on",
            "updated_at",
            "last_verification_date");

        string websiteCol = FindColumn(
            headers,
            "website",
            "website_1",
            "company_website",
            "company_url",
            "domain",
            "url");

        // -----------------------------------------------------
        // 5. GET UNIQUE DOMAINS
        // -----------------------------------------------------

        var allDomains = records
            .Select(r => ExtractDomain(
                GetVal(r, emailCol).Trim()))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Only first MaxUniqueDomains are checked.
        // Remaining domains will be REVIEW, not CLEAN.
        var uniqueDomains = allDomains
            .Take(MaxUniqueDomains)
            .ToList();

        var mxCache = new ConcurrentDictionary<string, MxStatus>(
            StringComparer.OrdinalIgnoreCase);

        // -----------------------------------------------------
        // 6. PARALLEL DNS LOOKUPS
        // -----------------------------------------------------

        await Parallel.ForEachAsync(
            uniqueDomains,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxDnsConcurrency,
                CancellationToken = cancellationToken
            },
            async (domain, ct) =>
            {
                mxCache[domain] =
                    await CheckDomainAsync(domain, ct);
            });

        // -----------------------------------------------------
        // 7. VALIDATE ROWS
        // -----------------------------------------------------

        var seenEmails = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        var reasonCounts = new Dictionary<string, int>();

        int cleanCount = 0;
        int flaggedCount = 0;
        int reviewCount = 0;
        int unverifiedCount = 0;

        DateTime today = DateTime.UtcNow.Date;

        for (int idx = 0; idx < records.Count; idx++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var row = records[idx];

            var reasons = new List<string>();

            bool mxUnverified = false;

            string email = GetVal(row, emailCol).Trim();

            string domain = ExtractDomain(email);

            // Extra columns indicate a potentially shifted row.
            if (extraFieldsPerRow[idx].Length > 0)
            {
                reasons.Add(
                    "malformed: row has more columns than the header (data may be shifted)");
            }

            // -------------------------------------------------
            // EMAIL CHECK
            // -------------------------------------------------

            if (string.IsNullOrWhiteSpace(email))
            {
                reasons.Add("empty: missing email");
            }
            else if (email.Length > 254 ||
                     !EmailRegex.IsMatch(email))
            {
                reasons.Add("invalid: malformed email syntax");
            }
            else
            {
                if (!seenEmails.Add(email))
                {
                    reasons.Add(
                        "duplicate: email already seen");
                }

                var mxState = mxCache.TryGetValue(
                    domain,
                    out var state)
                        ? state
                        : MxStatus.Unknown;

                if (mxState == MxStatus.Invalid)
                {
                    reasons.Add(
                        "invalid: no active MX or fallback mail host detected");
                }
                else if (mxState == MxStatus.Unknown)
                {
                    mxUnverified = true;
                }
            }

            // -------------------------------------------------
            // STALE DATE CHECK
            // -------------------------------------------------

            string rawDate = GetVal(row, dateCol).Trim();

            if (!string.IsNullOrWhiteSpace(rawDate))
            {
                if (TryParseDate(rawDate, out DateTime parsedDate))
                {
                    if ((today - parsedDate.Date).TotalDays >
                        StaleAfterDays)
                    {
                        reasons.Add(
                            "stale: verified > 90 days ago");
                    }
                }
                else
                {
                    reasons.Add(
                        "invalid: unreadable verification date");
                }
            }

            // -------------------------------------------------
            // WEBSITE CHECK
            // -------------------------------------------------

            string rawUrl = GetVal(row, websiteCol).Trim();

            if (!string.IsNullOrWhiteSpace(rawUrl) &&
                !IsValidWebsite(rawUrl))
            {
                reasons.Add(
                    "malformed: broken company URL");
            }

            // -------------------------------------------------
            // FINAL STATUS
            // -------------------------------------------------

            string status;

            if (reasons.Count > 0)
            {
                status = "FLAGGED";
                flaggedCount++;
            }
            else if (mxUnverified)
            {
                status = "REVIEW";
                reviewCount++;
            }
            else
            {
                status = "CLEAN";
                cleanCount++;
            }

            // Count unverified rows independently.
            if (mxUnverified)
                unverifiedCount++;

            // Add reasons to summary.
            if (status == "FLAGGED")
            {
                foreach (string reason in reasons)
                {
                    reasonCounts[reason] =
                        reasonCounts.GetValueOrDefault(reason) + 1;
                }
            }
            else if (status == "REVIEW")
            {
                const string reviewReason =
                    "review: MX verification inconclusive";

                reasonCounts[reviewReason] =
                    reasonCounts.GetValueOrDefault(reviewReason) + 1;
            }

            row["hygiene_status"] = status;

            row["status_reason"] = status switch
            {
                "FLAGGED" => string.Join(" | ", reasons),
                "REVIEW" => "MX verification inconclusive",
                _ => "ok"
            };
        }

        // -----------------------------------------------------
        // 8. BUILD AUDITED CSV
        // -----------------------------------------------------

        headers.Add("hygiene_status");
        headers.Add("status_reason");

        var sb = new StringBuilder();

        sb.AppendLine(
            string.Join(
                ",",
                headers.Select(EscapeCsvField)));

        foreach (var row in records)
        {
            var values = headers.Select(h =>
                EscapeCsvField(
                    row.TryGetValue(h, out var value)
                        ? value
                        : string.Empty));

            sb.AppendLine(string.Join(",", values));
        }

        string base64Csv = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(sb.ToString()));

        // -----------------------------------------------------
        // 9. RETURN SUMMARY
        // -----------------------------------------------------

        return new CleanSummaryResponse
        {
            TotalRows = records.Count,
            CleanRows = cleanCount,
            FlaggedRows = flaggedCount,
            ReviewRows = reviewCount,
            UnverifiedRows = unverifiedCount,
            BreakdownByReason = reasonCounts,
            CleanedCsvBase64 = base64Csv
        };
    }

    // =========================================================
    // DNS VALIDATION
    // =========================================================

    private async Task<MxStatus> CheckDomainAsync(
        string domain,
        CancellationToken ct)
    {
        try
        {
            var mx = await _dnsClient.QueryAsync(
                domain,
                QueryType.MX,
                cancellationToken: ct);

            // NXDOMAIN means the domain does not exist.
            // Other DNS errors are inconclusive.
            if (mx.HasError)
            {
                return mx.Header.ResponseCode ==
                       DnsHeaderResponseCode.NotExistentDomain
                    ? MxStatus.Invalid
                    : MxStatus.Unknown;
            }

            var mxRecords = mx.Answers.MxRecords().ToList();

            if (mxRecords.Count > 0)
            {
                // RFC 7505 Null MX.
                bool allNull = mxRecords.All(m =>
                    string.IsNullOrEmpty(m.Exchange.Value) ||
                    m.Exchange.Value.TrimEnd('.').Length == 0);

                return allNull
                    ? MxStatus.Invalid
                    : MxStatus.Valid;
            }

            // No MX records: RFC 5321 A/AAAA fallback.

            var a = await _dnsClient.QueryAsync(
                domain,
                QueryType.A,
                cancellationToken: ct);

            if (a.HasError)
            {
                return a.Header.ResponseCode ==
                       DnsHeaderResponseCode.NotExistentDomain
                    ? MxStatus.Invalid
                    : MxStatus.Unknown;
            }

            if (a.Answers.ARecords().Any())
                return MxStatus.Valid;

            var aaaa = await _dnsClient.QueryAsync(
                domain,
                QueryType.AAAA,
                cancellationToken: ct);

            if (aaaa.HasError)
            {
                return aaaa.Header.ResponseCode ==
                       DnsHeaderResponseCode.NotExistentDomain
                    ? MxStatus.Invalid
                    : MxStatus.Unknown;
            }

            if (aaaa.Answers.AaaaRecords().Any())
                return MxStatus.Valid;

            // No MX, A or AAAA records detected.
            return MxStatus.Invalid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Network failure / timeout / unexpected DNS exception.
            return MxStatus.Unknown;
        }
    }

    // =========================================================
    // DATE PARSING
    // =========================================================

    private static bool TryParseDate(
        string raw,
        out DateTime date)
    {
        return DateTime.TryParseExact(
            raw,
            SupportedDateFormats,
            CultureInfo.InvariantCulture,
            UtcStyles,
            out date);
    }

    // =========================================================
    // WEBSITE VALIDATION
    // =========================================================

    private static bool IsValidWebsite(string raw)
    {
        string candidate = raw.Contains(
            "://",
            StringComparison.Ordinal)
                ? raw
                : "https://" + raw;

        if (!Uri.TryCreate(
            candidate,
            UriKind.Absolute,
            out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp &&
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        string host = uri.Host;

        return host.Contains('.') &&
               !host.StartsWith('.') &&
               !host.EndsWith('.') &&
               !host.Contains("..");
    }

    // =========================================================
    // CSV FORMULA INJECTION PROTECTION
    // =========================================================

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
            return string.Empty;

        string trimmed = field.TrimStart();

        char firstChar = trimmed.Length > 0
            ? trimmed[0]
            : '\0';

        bool risky =
            firstChar is '=' or '+' or '-' or '@' ||
            field[0] is '\t' or '\r';

        // Preserve normal numeric and phone values.
        bool safeNumeric =
            decimal.TryParse(
                field.Trim(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out _);

        bool safePhone =
            PhoneRegex.IsMatch(field.Trim());

        bool safeSignValue =
            (firstChar == '+' || firstChar == '-') &&
            (safeNumeric || safePhone);

        if (risky && !safeSignValue)
        {
            field = "'" + field;
        }

        // CSV escaping.
        if (field.Contains(',') ||
            field.Contains('"') ||
            field.Contains('\n') ||
            field.Contains('\r'))
        {
            return $"\"{field.Replace("\"", "\"\"")}\"";
        }

        return field;
    }

    // =========================================================
    // COLUMN DETECTION
    // =========================================================

    private static string FindColumn(
        IEnumerable<string> headers,
        params string[] candidates)
    {
        var list = headers.ToList();

        foreach (string candidate in candidates)
        {
            string normalizedCandidate =
                NormalizeHeader(candidate);

            var matches = list
                .Where(h =>
                    NormalizeHeader(h) == normalizedCandidate)
                .ToList();

            if (matches.Count > 1)
            {
                throw new InvalidDataException(
                    $"Multiple columns match '{candidate}'. Please rename your CSV headers so the correct column is clear.");
            }

            if (matches.Count == 1)
                return matches[0];
        }

        return string.Empty;
    }

    private static string NormalizeHeader(string header)
    {
        return new string(
            header
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
    }

    // =========================================================
    // HEADER HELPERS
    // =========================================================

    private static string GetUniqueHeader(
        string header,
        HashSet<string> seenHeaders)
    {
        string unique = header;

        int suffix = 2;

        while (!seenHeaders.Add(unique))
        {
            unique = $"{header}_{suffix++}";
        }

        return unique;
    }

    // =========================================================
    // GENERAL HELPERS
    // =========================================================

    private static string GetVal(
        Dictionary<string, string> row,
        string colName)
    {
        if (string.IsNullOrEmpty(colName) ||
            !row.TryGetValue(colName, out var value))
        {
            return string.Empty;
        }

        return value ?? string.Empty;
    }

    private static string ExtractDomain(string email)
    {
        int atIndex = email.IndexOf('@');

        return atIndex > 0 &&
               atIndex < email.Length - 1
            ? email[(atIndex + 1)..]
                .Trim()
                .ToLowerInvariant()
            : string.Empty;
    }
}