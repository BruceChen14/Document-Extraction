using DocExtraction.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class HealthController : ControllerBase
{
    private readonly DocEngineDbContext _dbContext;

    public HealthController(DocEngineDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    [HttpGet]
    public async Task<IActionResult> GetHealth()
    {
        var dbOk = false;
        string? dbError = null;

        try
        {
            dbOk = await _dbContext.Database.CanConnectAsync();
        }
        catch (Exception ex)
        {
            dbError = ex.Message;
        }

        var status = dbOk ? "Healthy" : "Degraded";
        var result = new
        {
            status,
            database = dbOk ? "Connected" : $"Error: {dbError}",
            timestamp = DateTime.UtcNow
        };

        return dbOk ? Ok(result) : StatusCode(503, result);
    }
}
