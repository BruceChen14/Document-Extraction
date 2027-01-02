using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence;

public class DocEngineDbContext : DbContext
{
    public DocEngineDbContext(DbContextOptions<DocEngineDbContext> options) : base(options)
    {
    }

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<CanonicalSample> CanonicalSamples => Set<CanonicalSample>();
    public DbSet<DocumentEvent> DocumentEvents => Set<DocumentEvent>();
    public DbSet<ReviewAudit> ReviewAudits => Set<ReviewAudit>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<TaskExecution> TaskExecutions => Set<TaskExecution>();
    public DbSet<ProjectionLink> ProjectionLinks => Set<ProjectionLink>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Document
        modelBuilder.Entity<Document>(entity =>
        {
            entity.ToTable("documents");

            entity.HasKey(e => e.DocId);
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64);
            entity.Property(e => e.ParentDocId).HasColumnName("parent_doc_id").HasMaxLength(64);
            entity.Property(e => e.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(256).IsRequired();

            entity.Property(e => e.SourceType)
                .HasColumnName("source_type")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();

            entity.Property(e => e.TargetSchema).HasColumnName("target_schema").HasMaxLength(64).IsRequired();
            entity.Property(e => e.SchemaVersion).HasColumnName("schema_version").HasMaxLength(32).IsRequired();

            entity.Property(e => e.OriginalFilename).HasColumnName("original_filename").HasMaxLength(256);
            entity.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64);
            entity.Property(e => e.RawFilePath).HasColumnName("raw_file_path").HasMaxLength(512).IsRequired();
            entity.Property(e => e.DocReprPath).HasColumnName("doc_repr_path").HasMaxLength(512);
            entity.Property(e => e.DerivedTextPath).HasColumnName("derived_text_path").HasMaxLength(512);

            entity.Property(e => e.DraftJson).HasColumnName("draft_json");
            entity.Property(e => e.FinalJson).HasColumnName("final_json");
            entity.Property(e => e.ValidationErrors).HasColumnName("validation_errors");
            entity.Property(e => e.ProcessingError).HasColumnName("processing_error");
            entity.Property(e => e.ErrorStage).HasColumnName("error_stage").HasMaxLength(64);

            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();

            entity.Property(e => e.ModelName).HasColumnName("model_name").HasMaxLength(64);
            entity.Property(e => e.PromptVersion).HasColumnName("prompt_version").HasMaxLength(64);

            // V2 Domain-native Core & Learning Data Flywheel columns
            entity.Property(e => e.ModelProfileId).HasColumnName("model_profile_id").HasMaxLength(64);
            entity.Property(e => e.InferenceMode).HasColumnName("inference_mode").HasMaxLength(32);
            entity.Property(e => e.VerifiedExtractionJson).HasColumnName("verified_extraction_json");
            entity.Property(e => e.TemplateGroup).HasColumnName("template_group").HasMaxLength(128);
            entity.Property(e => e.ClassificationJson).HasColumnName("classification_json");

            entity.Property(e => e.ReceivedAt).HasColumnName("received_at").IsRequired();
            entity.Property(e => e.ParsedAt).HasColumnName("parsed_at");
            entity.Property(e => e.ExtractedAt).HasColumnName("extracted_at");
            entity.Property(e => e.AutoApprovedAt).HasColumnName("auto_approved_at");
            entity.Property(e => e.HumanApprovedAt).HasColumnName("human_approved_at");
            entity.Property(e => e.DispatchedAt).HasColumnName("dispatched_at");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();

            // Indexes
            entity.HasIndex(e => e.IdempotencyKey).IsUnique();
            entity.HasIndex(e => new { e.Status, e.ReceivedAt }).HasDatabaseName("idx_documents_status");
            entity.HasIndex(e => e.ParentDocId).HasDatabaseName("idx_documents_parent");
            entity.HasIndex(e => new { e.TargetSchema, e.SchemaVersion }).HasDatabaseName("idx_documents_schema");
            entity.HasIndex(e => e.Sha256).HasDatabaseName("idx_documents_sha256");

            // Self-referencing Parent-Child relationship
            entity.HasOne(e => e.ParentDocument)
                .WithMany(e => e.Attachments)
                .HasForeignKey(e => e.ParentDocId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // CanonicalSample
        modelBuilder.Entity<CanonicalSample>(entity =>
        {
            entity.ToTable("canonical_samples");

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.TargetSchema).HasColumnName("target_schema").HasMaxLength(64).IsRequired();
            entity.Property(e => e.SchemaVersion).HasColumnName("schema_version").HasMaxLength(32).IsRequired();
            entity.Property(e => e.SourceType).HasColumnName("source_type").HasMaxLength(32);
            entity.Property(e => e.SampleName).HasColumnName("sample_name").HasMaxLength(128).IsRequired();
            entity.Property(e => e.DerivedText).HasColumnName("derived_text").IsRequired();
            entity.Property(e => e.ExpectedJson).HasColumnName("expected_json").IsRequired();
            entity.Property(e => e.IsActive).HasColumnName("is_active").IsRequired().HasDefaultValue(true);
            entity.Property(e => e.DisplayOrder).HasColumnName("display_order").IsRequired().HasDefaultValue(0);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(e => new { e.TargetSchema, e.SchemaVersion, e.SourceType, e.IsActive, e.DisplayOrder })
                .HasDatabaseName("idx_canonical_samples_lookup");
        });

        // DocumentEvent
        modelBuilder.Entity<DocumentEvent>(entity =>
        {
            entity.ToTable("document_events");

            entity.HasKey(e => e.EventId);
            entity.Property(e => e.EventId).HasColumnName("event_id").ValueGeneratedOnAdd();
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.EventType).HasColumnName("event_type").HasMaxLength(64).IsRequired();
            entity.Property(e => e.FromStatus).HasColumnName("from_status").HasMaxLength(32);
            entity.Property(e => e.ToStatus).HasColumnName("to_status").HasMaxLength(32);
            entity.Property(e => e.DetailsJson).HasColumnName("details_json");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(e => new { e.DocId, e.CreatedAt }).HasDatabaseName("idx_document_events_doc");

            entity.HasOne(e => e.Document)
                .WithMany(d => d.Events)
                .HasForeignKey(e => e.DocId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ReviewAudit
        modelBuilder.Entity<ReviewAudit>(entity =>
        {
            entity.ToTable("review_audit");

            entity.HasKey(e => e.AuditId);
            entity.Property(e => e.AuditId).HasColumnName("audit_id").ValueGeneratedOnAdd();
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.Reviewer).HasColumnName("reviewer").HasMaxLength(64);
            entity.Property(e => e.Action).HasColumnName("action").HasMaxLength(64).IsRequired();
            entity.Property(e => e.FieldPath).HasColumnName("field_path").HasMaxLength(256);
            entity.Property(e => e.OldValueJson).HasColumnName("old_value_json");
            entity.Property(e => e.NewValueJson).HasColumnName("new_value_json");
            entity.Property(e => e.EvidenceJson).HasColumnName("evidence_json");
            entity.Property(e => e.Note).HasColumnName("note");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(e => new { e.DocId, e.CreatedAt }).HasDatabaseName("idx_review_audit_doc");

            entity.HasOne(e => e.Document)
                .WithMany(d => d.ReviewAudits)
                .HasForeignKey(e => e.DocId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // OutboxMessage
        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.DispatchKey).HasColumnName("dispatch_key").HasMaxLength(256).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnName("payload_json").IsRequired();
            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(e => e.RetryCount).HasColumnName("retry_count").IsRequired().HasDefaultValue(0);
            entity.Property(e => e.NextRetryAt).HasColumnName("next_retry_at").IsRequired();
            entity.Property(e => e.LastError).HasColumnName("last_error");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(e => e.SentAt).HasColumnName("sent_at");

            entity.HasIndex(e => e.DispatchKey).IsUnique();
            entity.HasIndex(e => new { e.Status, e.NextRetryAt }).HasDatabaseName("idx_outbox_due");

            entity.HasOne(e => e.Document)
                .WithMany(d => d.OutboxMessages)
                .HasForeignKey(e => e.DocId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // TaskExecution (V2 Domain-native Core observability)
        modelBuilder.Entity<TaskExecution>(entity =>
        {
            entity.ToTable("task_executions");

            entity.HasKey(e => e.ExecutionId);
            entity.Property(e => e.ExecutionId).HasColumnName("execution_id").HasMaxLength(64);
            entity.Property(e => e.TaskId).HasColumnName("task_id").HasMaxLength(128).IsRequired();
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64);
            entity.Property(e => e.TargetSchema).HasColumnName("target_schema").HasMaxLength(64);
            entity.Property(e => e.ModelProfileId).HasColumnName("model_profile_id").HasMaxLength(64);
            entity.Property(e => e.ModelName).HasColumnName("model_name").HasMaxLength(128);
            entity.Property(e => e.InferenceMode).HasColumnName("inference_mode").HasMaxLength(32);
            entity.Property(e => e.IsDryRun).HasColumnName("is_dry_run").IsRequired().HasDefaultValue(false);
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(e => e.DurationMs).HasColumnName("duration_ms").IsRequired();
            entity.Property(e => e.PromptTokens).HasColumnName("prompt_tokens");
            entity.Property(e => e.CompletionTokens).HasColumnName("completion_tokens");
            entity.Property(e => e.ErrorCode).HasColumnName("error_code").HasMaxLength(64);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasIndex(e => new { e.DocId, e.CreatedAt }).HasDatabaseName("idx_task_executions_doc");
            entity.HasIndex(e => new { e.TaskId, e.CreatedAt }).HasDatabaseName("idx_task_executions_task");
        });

        // ProjectionLink (V2 idempotent control-plane mapping for legacy/external business tables)
        modelBuilder.Entity<ProjectionLink>(entity =>
        {
            entity.ToTable("projection_links");

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(e => e.DocId).HasColumnName("doc_id").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TargetSchema).HasColumnName("target_schema").HasMaxLength(64).IsRequired();
            entity.Property(e => e.TargetTable).HasColumnName("target_table").HasMaxLength(128).IsRequired();
            entity.Property(e => e.TargetPkJson).HasColumnName("target_pk_json").IsRequired();
            entity.Property(e => e.ProjectedAt).HasColumnName("projected_at").IsRequired();
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasIndex(e => new { e.DocId, e.TargetSchema, e.TargetTable })
                .IsUnique()
                .HasDatabaseName("ux_projection_links_doc_table");
        });
    }
}
