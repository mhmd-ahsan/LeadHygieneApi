using LeadHygieneApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualBasic.FileIO;

namespace LeadHygieneApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CleanController : ControllerBase
{
    private const long MaxFileBytes = 10 * 1024 * 1024; // 10 MB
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
}