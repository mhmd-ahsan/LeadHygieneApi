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

    private readonly LookupClient _dnsClient;

    private static readonly Regex EmailRegex = new(
        @"^[^@\s]+@(?!\.)([A-Za-z0-9\-]+\.)+[A-Za-z0-9\-]{2,}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private enum MxStatus { Valid, Invalid, Unknown }

    public CsvHygieneService()
    {
        _dnsClient = new LookupClient(new LookupClientOptions
        {
            Timeout = TimeSpan.FromSeconds(3),
            Retries = 1,
            UseCache = true
        });
    }

    public async Task<CleanSummaryResponse> CleanCsvAsync(Stream csvStream, CancellationToken cancellationToken = default)
    {
        var headers = new List<string>();
        var records = new List<Dictionary<string, string>>();

        using (var parser = new TextFieldParser(csvStream, Encoding.UTF8, detectEncoding: true))
        {
            parser.TextFieldType = FieldType.Delimited;
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;

            if (!parser.EndOfData)
            {
                var headerFields = parser.ReadFields();
                if (headerFields != null)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < headerFields.Length; i++)
                    {
                        var h = headerFields[i].Trim();
                        if (string.IsNullOrEmpty(h)) h = $"column_{i + 1}";
                        var unique = h;
                        int n = 2;
                        while (!seen.Add(unique)) unique = $"{h}_{n++}";
                        headers.Add(unique);
                    }
                }
            }

            while (!parser.EndOfData)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fields = parser.ReadFields();
                if (fields == null) continue;

                if (records.Count >= MaxRows)
                    throw new InvalidDataException($"CSV exceeds the maximum of {MaxRows} rows.");

                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < headers.Count; i++)
                    row[headers[i]] = i < fields.Length ? fields[i] : string.Empty;

                records.Add(row);
            }
        }

        if (records.Count == 0)
            return new CleanSummaryResponse();

        // 1. Auto-detect key columns
        var emailCol = FindColumn(headers, "email", "e-mail", "work_email");
        var dateCol = FindColumn(headers, "verified_date", "last_verified", "updated_at", "date");
        var websiteCol = FindColumn(headers, "website", "company_url", "domain", "url");

        // 2. Parallel DNS lookup for unique domains
        var uniqueDomains = records
            .Select(r => ExtractDomain(GetVal(r, emailCol).Trim()))
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxUniqueDomains)
            .ToList();

        var mxCache = new ConcurrentDictionary<string, MxStatus>(StringComparer.OrdinalIgnoreCase);

        await Parallel.ForEachAsync(
            uniqueDomains,
            new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken },
            async (domain, ct) =>
            {
                mxCache[domain] = await CheckDomainAsync(domain, ct);
            });

        // 3. Validate rows
        var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reasonCounts = new Dictionary<string, int>();
        int cleanCount = 0, flaggedCount = 0;
        var now = DateTime.UtcNow;

        foreach (var row in records)
        {
            var reasons = new List<string>();
            string email = GetVal(row, emailCol).Trim();
            string domain = ExtractDomain(email);

            if (string.IsNullOrWhiteSpace(email))
            {
                reasons.Add("empty: missing email");
            }
            else if (!EmailRegex.IsMatch(email))
            {
                reasons.Add("invalid: malformed email syntax");
            }
            else
            {
                if (!seenEmails.Add(email))
                    reasons.Add("duplicate: email already seen");

                if (mxCache.TryGetValue(domain, out var status) && status == MxStatus.Invalid)
                    reasons.Add("invalid: no active MX record");
            }

            // Stale check (> 90 days), culture-independent
            string rawDate = GetVal(row, dateCol).Trim();
            if (!string.IsNullOrWhiteSpace(rawDate) &&
                DateTime.TryParse(rawDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedDate))
            {
                if ((now - parsedDate).TotalDays > 90)
                    reasons.Add("stale: verified > 90 days ago");
            }

            // Website URL check
            string rawUrl = GetVal(row, websiteCol).Trim();
            if (!string.IsNullOrWhiteSpace(rawUrl) && !IsValidWebsite(rawUrl))
                reasons.Add("malformed: broken company URL");

            bool isClean = reasons.Count == 0;
            row["hygiene_status"] = isClean ? "CLEAN" : "FLAGGED";
            row["status_reason"] = isClean ? "ok" : string.Join(" | ", reasons);

            if (isClean)
            {
                cleanCount++;
            }
            else
            {
                flaggedCount++;
                foreach (var r in reasons)
                    reasonCounts[r] = reasonCounts.GetValueOrDefault(r, 0) + 1;
            }
        }

        // 4. Build cleaned CSV
        if (!headers.Contains("hygiene_status", StringComparer.OrdinalIgnoreCase))
            headers.Add("hygiene_status");
        if (!headers.Contains("status_reason", StringComparer.OrdinalIgnoreCase))
            headers.Add("status_reason");

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(EscapeCsvField)));

        foreach (var row in records)
        {
            var line = headers.Select(h => EscapeCsvField(row.TryGetValue(h, out var val) ? val : string.Empty));
            sb.AppendLine(string.Join(",", line));
        }

        string base64Csv = Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));

        return new CleanSummaryResponse
        {
            TotalRows = records.Count,
            CleanRows = cleanCount,
            FlaggedRows = flaggedCount,
            BreakdownByReason = reasonCounts,
            CleanedCsvBase64 = base64Csv
        };
    }

    private async Task<MxStatus> CheckDomainAsync(string domain, CancellationToken ct)
    {
        try
        {
            var mx = await _dnsClient.QueryAsync(domain, QueryType.MX, cancellationToken: ct);

            if (mx.HasError && mx.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain)
                return MxStatus.Invalid;

            var mxRecords = mx.Answers.MxRecords().ToList();
            if (mxRecords.Count > 0)
            {
                // Null MX (RFC 7505): "." means domain does not accept mail
                bool allNull = mxRecords.All(m => m.Exchange.Value == "." || string.IsNullOrEmpty(m.Exchange.Value.TrimEnd('.')));
                return allNull ? MxStatus.Invalid : MxStatus.Valid;
            }

            // RFC 5321 fallback: no MX -> try A/AAAA
            var a = await _dnsClient.QueryAsync(domain, QueryType.A, cancellationToken: ct);
            if (a.Answers.ARecords().Any()) return MxStatus.Valid;

            var aaaa = await _dnsClient.QueryAsync(domain, QueryType.AAAA, cancellationToken: ct);
            if (aaaa.Answers.AaaaRecords().Any()) return MxStatus.Valid;

            return MxStatus.Invalid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DnsResponseException)
        {
            // Timeout / transient DNS failure: don't punish the lead
            return MxStatus.Unknown;
        }
        catch
        {
            return MxStatus.Unknown;
        }
    }

    private static bool IsValidWebsite(string raw)
    {
        var candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host;
        return host.Contains('.') && !host.StartsWith('.') && !host.EndsWith('.') && !host.Contains("..");
    }

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
            return string.Empty;

        // Mitigate CSV/formula injection when opened in Excel
        if (field[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            field = "'" + field;

        if (field.Contains(',') || field.Contains('"') || field.Contains('\n') || field.Contains('\r'))
            return $"\"{field.Replace("\"", "\"\"")}\"";

        return field;
    }

    private static string FindColumn(IEnumerable<string> headers, params string[] candidates)
    {
        var list = headers.ToList();

        // 1. Exact match (in candidate priority order)
        foreach (var c in candidates)
        {
            var exact = list.FirstOrDefault(h => h.Trim().Equals(c, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }

        // 2. Fallback: partial match
        foreach (var c in candidates)
        {
            var partial = list.FirstOrDefault(h => h.Trim().Contains(c, StringComparison.OrdinalIgnoreCase));
            if (partial != null) return partial;
        }

        return string.Empty;
    }

    private static string GetVal(Dictionary<string, string> row, string colName)
    {
        if (string.IsNullOrEmpty(colName) || !row.TryGetValue(colName, out var val))
            return string.Empty;
        return val ?? string.Empty;
    }

    private static string ExtractDomain(string email)
    {
        int atIndex = email.IndexOf('@');
        return atIndex > 0 && atIndex < email.Length - 1
            ? email[(atIndex + 1)..].Trim().ToLowerInvariant()
            : string.Empty;
    }
}