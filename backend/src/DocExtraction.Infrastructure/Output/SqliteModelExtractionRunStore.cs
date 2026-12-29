using DocExtraction.Application.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Persists per-document multi-model extraction runs (e.g. Round 3 PK runs and Live Dry-Runs)
/// so the UI can compare Phi-4-mini v3 vs Qwen2.5-3B v3 vs llama3.1 side-by-side without
/// overwriting the document's verified Ground Truth.
/// </summary>
public sealed class SqliteModelExtractionRunStore : IModelExtractionRunStore
{
    private readonly string _connectionString;
    private volatile bool _ensured;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public SqliteModelExtractionRunStore(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? "Data Source=./data/doc_engine.db";
    }

    public async Task<List<ModelExtractionRunRecord>> GetByDocIdAsync(
        string docId,
        CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);
        var list = new List<ModelExtractionRunRecord>();

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, doc_id, target_schema, model_profile_id, model_name, inference_mode,
                   draft_json, validation_issues_json, duration_ms, prompt_tokens, completion_tokens,
                   leaf_norm_f1, blocking_error_count, warning_count, success, error_code, source_tag, created_at
            FROM model_extraction_runs
            WHERE doc_id = @docId
            ORDER BY
              CASE
                WHEN model_profile_id LIKE '%phi4mini-v3%' THEN 1
                WHEN model_profile_id LIKE '%qwen3b-v3%' THEN 2
                WHEN model_profile_id LIKE '%llama31%' THEN 3
                ELSE 4
              END,
              created_at DESC;
            """;
        cmd.Parameters.AddWithValue("@docId", docId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(ReadFullRecord(reader));
        }

        return list;
    }

    public async Task<List<ModelExtractionRunRecord>> GetSummariesByDocIdsAsync(
        IEnumerable<string> docIds,
        CancellationToken cancellationToken = default)
    {
        var ids = docIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new List<ModelExtractionRunRecord>();

        await EnsureTableAsync(cancellationToken);
        var list = new List<ModelExtractionRunRecord>();

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        // SQLite parameter limit safety: chunk by 200
        for (int offset = 0; offset < ids.Count; offset += 200)
        {
            var chunk = ids.Skip(offset).Take(200).ToList();
            var paramNames = chunk.Select((_, idx) => $"@p{idx}").ToList();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, doc_id, target_schema, model_profile_id, model_name, inference_mode,
                       NULL AS draft_json, NULL AS validation_issues_json,
                       duration_ms, prompt_tokens, completion_tokens,
                       leaf_norm_f1, blocking_error_count, warning_count, success, error_code, source_tag, created_at
                FROM model_extraction_runs
                WHERE doc_id IN ({string.Join(", ", paramNames)})
                ORDER BY
                  CASE
                    WHEN model_profile_id LIKE '%phi4mini-v3%' THEN 1
                    WHEN model_profile_id LIKE '%qwen3b-v3%' THEN 2
                    WHEN model_profile_id LIKE '%llama31%' THEN 3
                    ELSE 4
                  END,
                  created_at DESC;
                """;
            for (int i = 0; i < chunk.Count; i++)
            {
                cmd.Parameters.AddWithValue($"@p{i}", chunk[i]);
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                list.Add(ReadFullRecord(reader));
            }
        }

        return list;
    }

    public async Task UpsertAsync(
        ModelExtractionRunRecord record,
        CancellationToken cancellationToken = default)
    {
        await EnsureTableAsync(cancellationToken);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO model_extraction_runs (
                doc_id, target_schema, model_profile_id, model_name, inference_mode,
                draft_json, validation_issues_json, duration_ms, prompt_tokens, completion_tokens,
                leaf_norm_f1, blocking_error_count, warning_count, success, error_code, source_tag, created_at
            ) VALUES (
                @docId, @targetSchema, @modelProfileId, @modelName, @inferenceMode,
                @draftJson, @validationIssuesJson, @durationMs, @promptTokens, @completionTokens,
                @leafNormF1, @blockingErrorCount, @warningCount, @success, @errorCode, @sourceTag, @createdAt
            )
            ON CONFLICT(doc_id, model_profile_id) DO UPDATE SET
                target_schema = excluded.target_schema,
                model_name = excluded.model_name,
                inference_mode = excluded.inference_mode,
                draft_json = excluded.draft_json,
                validation_issues_json = excluded.validation_issues_json,
                duration_ms = excluded.duration_ms,
                prompt_tokens = excluded.prompt_tokens,
                completion_tokens = excluded.completion_tokens,
                leaf_norm_f1 = COALESCE(excluded.leaf_norm_f1, model_extraction_runs.leaf_norm_f1),
                blocking_error_count = excluded.blocking_error_count,
                warning_count = excluded.warning_count,
                success = excluded.success,
                error_code = excluded.error_code,
                source_tag = excluded.source_tag,
                created_at = excluded.created_at;
            """;

        cmd.Parameters.AddWithValue("@docId", record.DocId);
        cmd.Parameters.AddWithValue("@targetSchema", record.TargetSchema);
        cmd.Parameters.AddWithValue("@modelProfileId", record.ModelProfileId);
        cmd.Parameters.AddWithValue("@modelName", (object?)record.ModelName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@inferenceMode", (object?)record.InferenceMode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@draftJson", (object?)record.DraftJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@validationIssuesJson", (object?)record.ValidationIssuesJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@durationMs", record.DurationMs);
        cmd.Parameters.AddWithValue("@promptTokens", (object?)record.PromptTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@completionTokens", (object?)record.CompletionTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@leafNormF1", (object?)record.LeafNormF1 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@blockingErrorCount", record.BlockingErrorCount);
        cmd.Parameters.AddWithValue("@warningCount", record.WarningCount);
        cmd.Parameters.AddWithValue("@success", record.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("@errorCode", (object?)record.ErrorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sourceTag", (object?)record.SourceTag ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@createdAt", record.CreatedAt.ToString("O"));

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnsureTableAsync(CancellationToken cancellationToken)
    {
        if (_ensured) return;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_ensured) return;
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS model_extraction_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    doc_id TEXT NOT NULL,
                    target_schema TEXT NOT NULL,
                    model_profile_id TEXT NOT NULL,
                    model_name TEXT NULL,
                    inference_mode TEXT NULL,
                    draft_json TEXT NULL,
                    validation_issues_json TEXT NULL,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    prompt_tokens INTEGER NULL,
                    completion_tokens INTEGER NULL,
                    leaf_norm_f1 REAL NULL,
                    blocking_error_count INTEGER NOT NULL DEFAULT 0,
                    warning_count INTEGER NOT NULL DEFAULT 0,
                    success INTEGER NOT NULL DEFAULT 1,
                    error_code TEXT NULL,
                    source_tag TEXT NULL,
                    created_at TEXT NOT NULL,
                    UNIQUE(doc_id, model_profile_id)
                );
                CREATE INDEX IF NOT EXISTS ix_model_extraction_runs_doc_id ON model_extraction_runs(doc_id);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            _ensured = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static ModelExtractionRunRecord ReadFullRecord(SqliteDataReader r)
    {
        return new ModelExtractionRunRecord
        {
            Id = r.GetInt64(0),
            DocId = r.GetString(1),
            TargetSchema = r.GetString(2),
            ModelProfileId = r.GetString(3),
            ModelName = r.IsDBNull(4) ? null : r.GetString(4),
            InferenceMode = r.IsDBNull(5) ? null : r.GetString(5),
            DraftJson = r.IsDBNull(6) ? null : r.GetString(6),
            ValidationIssuesJson = r.IsDBNull(7) ? null : r.GetString(7),
            DurationMs = r.IsDBNull(8) ? 0 : r.GetInt64(8),
            PromptTokens = r.IsDBNull(9) ? null : r.GetInt32(9),
            CompletionTokens = r.IsDBNull(10) ? null : r.GetInt32(10),
            LeafNormF1 = r.IsDBNull(11) ? null : r.GetDouble(11),
            BlockingErrorCount = r.IsDBNull(12) ? 0 : r.GetInt32(12),
            WarningCount = r.IsDBNull(13) ? 0 : r.GetInt32(13),
            Success = !r.IsDBNull(14) && r.GetInt32(14) != 0,
            ErrorCode = r.IsDBNull(15) ? null : r.GetString(15),
            SourceTag = r.IsDBNull(16) ? null : r.GetString(16),
            CreatedAt = !r.IsDBNull(17) && DateTime.TryParse(r.GetString(17), out var dt)
                ? dt.ToUniversalTime()
                : DateTime.UtcNow
        };
    }
}
