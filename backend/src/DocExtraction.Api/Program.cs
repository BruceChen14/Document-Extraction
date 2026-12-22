using DocExtraction.Api.BackgroundServices;
using DocExtraction.Api.Middleware;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using DocExtraction.Application.Validation;
using DocExtraction.Infrastructure.Config;
using DocExtraction.Infrastructure.Llm;
using DocExtraction.Infrastructure.Output;
using DocExtraction.Infrastructure.Parser;
using DocExtraction.Infrastructure.Persistence;
using DocExtraction.Infrastructure.Persistence.Repositories;
using DocExtraction.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Configure SQLite DbContext
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
                       ?? "Data Source=./data/doc_engine.db";

builder.Services.AddDbContext<DocEngineDbContext>(options =>
{
    options.UseSqlite(connectionString);
});

// Configure File Storage Service
var storageRoot = builder.Configuration.GetValue<string>("Storage:RootPath") ?? "./data";
builder.Services.AddSingleton<IFileStorageService>(new LocalFileStorageService(storageRoot));

// Configure Repositories and Application Services
builder.Services.AddScoped<IDocumentRepository, DocumentRepository>();
builder.Services.AddScoped<ICanonicalSampleRepository, CanonicalSampleRepository>();
builder.Services.AddScoped<DocumentIngestionService>();
builder.Services.AddScoped<IDocumentParserClient, PythonDocumentParserClient>();
builder.Services.AddScoped<DocumentParsingService>();

// Configure Phase V2-2 Isolated Schema Registry
builder.Services.AddSingleton<ISchemaRegistry, FileSchemaRegistry>();

// Configure Phase 3 Extraction Services
var extractionOptions = new ExtractionOptions();
builder.Configuration.GetSection("Extraction").Bind(extractionOptions);
builder.Services.AddSingleton(extractionOptions);
builder.Services.AddSingleton<IExtractionConfigProvider, FileExtractionConfigProvider>();
builder.Services.AddSingleton<IDerivedTextBuilder, DerivedTextBuilder>();
builder.Services.AddSingleton<PromptAssemblyService>();

var llmTimeoutSec = builder.Configuration.GetValue<int?>("LLM:TimeoutSeconds") ?? 120;
builder.Services.AddHttpClient<IExtractionProvider, OllamaExtractionProvider>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(llmTimeoutSec + 15);
});
builder.Services.AddScoped<DocumentExtractionService>();

// Configure Phase 4 / V2-2 Spec-Driven Deterministic Validation Gate & Plugins
builder.Services.AddSingleton<IMasterDataService, FileMasterDataService>();
builder.Services.AddSingleton<IDocumentTypeValidator, SiV1Validator>();
builder.Services.AddSingleton<IDeterministicValidator, DeterministicValidator>();
builder.Services.AddScoped<DocumentValidationService>();

// Configure Phase 5 Human Review Service
builder.Services.AddScoped<DocumentReviewService>();

// Configure Phase 6 / V2-2 Outbox Router + Generic DB Table Writer
var outputOptions = new OutputOptions();
builder.Configuration.GetSection("Output").Bind(outputOptions);
if (string.IsNullOrWhiteSpace(outputOptions.ExportPath))
{
    outputOptions.ExportPath = builder.Configuration.GetValue<string>("Storage:ExportPath") ?? "./data/exports";
}
builder.Services.AddSingleton(outputOptions);
builder.Services.AddScoped<IOutboxRepository, OutboxRepository>();
builder.Services.AddScoped<IProjectionLinkRepository, ProjectionLinkRepository>();
builder.Services.AddScoped<ITableProjectionHandler, GenericTableProjectionHandler>();
builder.Services.AddScoped<DatabaseTableOutputAdapter>();

if (string.Equals(outputOptions.Mode, "HTTP", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(outputOptions.Mode, "HTTP_AND_DATABASE", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<HttpOutputAdapter>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(Math.Max(5, outputOptions.HttpTimeoutSeconds));
    });
    builder.Services.AddScoped<IOutputRouter>(sp => new CompositeOutputRouter(
        sp.GetRequiredService<OutputOptions>(),
        sp.GetRequiredService<DatabaseTableOutputAdapter>(),
        sp.GetRequiredService<HttpOutputAdapter>()));
}
else
{
    builder.Services.AddSingleton<FileOutputAdapter>();
    builder.Services.AddScoped<IOutputRouter>(sp => new CompositeOutputRouter(
        sp.GetRequiredService<OutputOptions>(),
        sp.GetRequiredService<DatabaseTableOutputAdapter>(),
        sp.GetRequiredService<FileOutputAdapter>()));
}

builder.Services.AddScoped<IDocumentOutputAdapter>(sp => sp.GetRequiredService<IOutputRouter>());
builder.Services.AddScoped<OutboxDispatcherService>();
builder.Services.AddHostedService<OutboxDispatcherBackgroundService>();

// Configure Phase 7 Metrics & Auto-Approval Sampling Audit
builder.Services.AddScoped<IMetricsRepository, MetricsRepository>();
builder.Services.AddScoped<MetricsService>();
builder.Services.AddScoped<DatasetExportService>();

// Configure Phase V2-1 / V2-3 Domain-native Core (Task Registry, Model Registry, Task Runtime)
builder.Services.AddSingleton<ITaskRegistry, FileTaskRegistry>();
builder.Services.AddSingleton<IModelRegistry, FileModelRegistry>();
builder.Services.AddScoped<ITaskExecutionRepository, TaskExecutionRepository>();
builder.Services.AddScoped<IDomainTaskHandler, ShippingDocumentExtractTaskHandler>();
builder.Services.AddScoped<IDomainTaskHandler, ShippingDocumentClassifyTaskHandler>();
builder.Services.AddScoped<ITaskRuntime, TaskRuntime>();

// CORS for Angular review UI
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins("http://localhost:4200", "http://127.0.0.1:4200")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

var app = builder.Build();

// Auto-initialize SQLite database and seed Canonical Samples on startup
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
    var schemaRegistry = scope.ServiceProvider.GetRequiredService<ISchemaRegistry>();
    await DbInitializer.InitializeAsync(dbContext, schemaRegistry: schemaRegistry);

    var sampleRepo = scope.ServiceProvider.GetRequiredService<ICanonicalSampleRepository>();
    var configProvider = scope.ServiceProvider.GetRequiredService<IExtractionConfigProvider>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    await CanonicalSampleSeeder.SeedAsync(sampleRepo, configProvider, logger, schemaRegistry: schemaRegistry);
}

// Configure HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseCors("AllowFrontend");
app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program { }
