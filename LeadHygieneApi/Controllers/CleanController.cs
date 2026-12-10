using System.Text;
using LeadHygieneApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualBasic.FileIO;

namespace LeadHygieneApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CleanController : ControllerBase
{
    private const long MaxFileBytes = 10 * 1024 * 1024; // 10 MB
    private const int MaxFreeRows = 2500;
    private readonly CsvHygieneService _hygieneService;

    public CleanController(CsvHygieneService hygieneService)
    {
        _hygieneService = hygieneService;
    }

    [HttpPost]
    [RequestSizeLimit(MaxFileBytes)]
    public async Task<IActionResult> CleanCsv(IFormFile file, CancellationToken cancellationToken)
    {
        if (file == null || file.Length == 0)
            return BadRequest("Please upload a valid CSV file.");

        if (file.Length > MaxFileBytes)
            return BadRequest("File is too large (max 10 MB).");

        if (!file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Only .csv files are supported.");

        try
        {
            using var stream = file.OpenReadStream();

            int dataRows = CountCsvDataRows(stream);
            if (dataRows > MaxFreeRows)
            {
                return BadRequest($"Free beta allows up to {MaxFreeRows} rows per file (your file has {dataRows} rows). Split your CSV or reach out for bulk access.");
            }

            stream.Position = 0; // reset stream before full audit
            var result = await _hygieneService.CleanCsvAsync(stream, cancellationToken);
            return Ok(result);
        }
        catch (MalformedLineException ex)
        {
            return BadRequest($"Malformed CSV near line {ex.LineNumber}.");
        }
        catch (InvalidDataException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(499); // client closed request
        }
    }

    private static int CountCsvDataRows(Stream stream)
    {
        using var parser = new TextFieldParser(stream, Encoding.UTF8, detectEncoding: true, leaveOpen: true)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true
        };
        parser.SetDelimiters(",");

        int count = 0;
        bool isHeader = true;

        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields == null || fields.All(string.IsNullOrWhiteSpace))
                continue;

            if (isHeader)
            {
                isHeader = false;
                continue;
            }

            count++;
            if (count > MaxFreeRows)
                break; // stop early as soon as limit is exceeded
        }

        return count;
    }
}