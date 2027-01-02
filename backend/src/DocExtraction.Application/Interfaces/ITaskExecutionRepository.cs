using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Interfaces;

public interface ITaskExecutionRepository
{
    Task AddAsync(TaskExecution execution, CancellationToken cancellationToken = default);
    Task<List<TaskExecution>> QueryAsync(
        string? docId = null,
        string? taskId = null,
        bool? isDryRun = null,
        int limit = 50,
        CancellationToken cancellationToken = default);
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
