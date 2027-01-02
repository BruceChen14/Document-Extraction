using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public class TaskExecutionRepository : ITaskExecutionRepository
{
    private readonly DocEngineDbContext _context;

    public TaskExecutionRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(TaskExecution execution, CancellationToken cancellationToken = default)
    {
        await _context.TaskExecutions.AddAsync(execution, cancellationToken);
    }

    public async Task<List<TaskExecution>> QueryAsync(
        string? docId = null,
        string? taskId = null,
        bool? isDryRun = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var query = _context.TaskExecutions.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(docId))
        {
            query = query.Where(e => e.DocId == docId);
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            query = query.Where(e => e.TaskId == taskId);
        }

        if (isDryRun.HasValue)
        {
            query = query.Where(e => e.IsDryRun == isDryRun.Value);
        }

        return await query
            .OrderByDescending(e => e.CreatedAt)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
    }

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return await _context.SaveChangesAsync(cancellationToken);
    }
}
