using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebService.Data;

namespace WebService.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DefinitionsController : ControllerBase
{
    private readonly AppDbContext _db;

    public DefinitionsController(AppDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> GetDefinitions()
    {
        var definitions = await _db.Definitions
    .Where(x => x.IsActive == 1)
    .OrderBy(x => x.Id)
    .ToListAsync();

        return Ok(definitions);
    }

    [HttpGet("due")]
    public async Task<IActionResult> GetDueDefinitions()
    {
        var now = DateTime.Now;
        var currentTime = now.TimeOfDay;
        var today = now.Date;

        var definitions = await _db.Definitions
            .Where(d => d.IsActive == 1)
            .OrderBy(d => d.Id)
            .ToListAsync();

        var schedules = await _db.ScheduleManagers
            .Where(s => s.IsProcessing == 0)
            .ToListAsync();

        var dueDefinitionIds = schedules
            .Where(s =>
                DateTime.TryParse(s.ScheduledTime, out var scheduledTime)
                && scheduledTime.Date == today
                && scheduledTime <= now
                && (
                    string.IsNullOrEmpty(s.EndTime)
                    || currentTime <= TimeSpan.Parse(s.EndTime)
                )
            )
            .Select(s => s.DefinitionId)
            .ToHashSet();

        var dueDefinitions = definitions
            .Where(d => dueDefinitionIds.Contains(d.Id))
            .ToList();

        return Ok(dueDefinitions);
    }

    [HttpPut("{id}/complete")]
    public async Task<IActionResult> CompleteDefinition(int id)
    {
        var schedule = await _db.ScheduleManagers
            .FirstOrDefaultAsync(x => x.DefinitionId == id);

        if (schedule == null)
        {
            return NotFound("Schedule kaydı bulunamadı.");
        }

        var now = DateTime.Now;
        DateTime nextRunTime = now;

        if (schedule.PeriodType == "SN")
        {
            nextRunTime = now.AddSeconds(schedule.ScheduledPeriod);
        }
        else if (schedule.PeriodType == "DK")
        {
            nextRunTime = now.AddMinutes(schedule.ScheduledPeriod);
        }
        else if (schedule.PeriodType == "SA")
        {
            nextRunTime = now.AddHours(schedule.ScheduledPeriod);
        }

        schedule.ProcessedAt = now.ToString("yyyy-MM-dd HH:mm:ss");
        schedule.ScheduledTime = nextRunTime.ToString("yyyy-MM-dd HH:mm:ss");
        schedule.IsProcessing = 0;

        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = "Schedule tamamlandı ve güncellendi.",
            definitionId = id,
            processedAt = schedule.ProcessedAt,
            nextRunTime = schedule.ScheduledTime,
            isProcessing = schedule.IsProcessing
        });
    }


    [HttpPut("{id}/start")]
    public async Task<IActionResult> StartDefinition(int id)
    {
        var schedule = await _db.ScheduleManagers
            .FirstOrDefaultAsync(x => x.DefinitionId == id);

        if (schedule == null)
        {
            return NotFound("Schedule kaydı bulunamadı.");
        }

        schedule.IsProcessing = 1;

        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = "Servis çalışıyor olarak işaretlendi.",
            definitionId = id
        });
    }


    [HttpPut("{id}/reset")]
    public async Task<IActionResult> ResetDefinition(int id)
    {
        var schedule = await _db.ScheduleManagers
            .FirstOrDefaultAsync(x => x.DefinitionId == id);

        if (schedule == null)
        {
            return NotFound("Schedule kaydı bulunamadı.");
        }

        schedule.IsProcessing = 0;

        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = "Servis resetlendi.",
            definitionId = id,
            isProcessing = schedule.IsProcessing
        });
    }
}