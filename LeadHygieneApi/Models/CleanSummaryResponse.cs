namespace LeadHygieneApi.Models;

public class CleanSummaryResponse
{
    public int TotalRows { get; set; }

    public int CleanRows { get; set; }

    public int FlaggedRows { get; set; }

    public int ReviewRows { get; set; }

    public int UnverifiedRows { get; set; }

    public Dictionary<string, int> BreakdownByReason { get; set; } = new();

    public string CleanedCsvBase64 { get; set; } = string.Empty;
}