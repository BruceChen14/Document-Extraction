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
builder.Services.AddSingleton<IDocumentTypeValidator, DgRequestV1Validator>();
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

// Configure Table-Driven Model Extraction Results Viewer Service
builder.Services.AddSingleton<ITableMetadataReader, SqliteTableMetadataReader>();
builder.Services.AddSingleton<IModelExtractionRunStore, SqliteModelExtractionRunStore>();
builder.Services.AddScoped<ExtractionResultViewService>();

// Configure Phase V2-1 / V2-3 Domain-native Core (Task Registry, Model Registry, Task Runtime)
builder.Services.AddSingleton<ITaskRegistry, FileTaskRegistry>();
builder.Services.AddSingleton<IModelRegistry, FileModelRegistry>();
builder.Services.AddScoped<ITaskExecutionRepository, TaskExecutionRepository>();
builder.Services.AddScoped<IDomainTaskHandler, ShippingDocumentExtractTaskHandler>();
builder.Services.AddScoped<IDomainTaskHandler, ShippingDocumentClassifyTaskHandler>();
builder.Services.AddScoped<ITaskRuntime, TaskRuntime>();

// CORS for local Angular UI + GitHub Pages hosted frontend connecting to local PC backend
var configuredCorsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? Array.Empty<string>();
var allowAnyOrigin = builder.Configuration.GetValue<bool>("Cors:AllowAnyOrigin");
var defaultCorsOrigins = new[]
{
    "http://localhost:4200",
    "http://127.0.0.1:4200",
    "https://brucechen14.github.io"
};
var allowedOrigins = defaultCorsOrigins
    .Concat(configuredCorsOrigins)
    .Where(o => !string.IsNullOrWhiteSpace(o))
    .Select(o => o.Trim().TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        if (allowAnyOrigin)
        {
            policy.AllowAnyOrigin()
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
        else
        {
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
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
// Allow Chrome/Edge Private Network Access preflight (e.g. GitHub Pages HTTPS -> local PC http://127.0.0.1:5106)
app.Use(async (context, next) =>
{
    if (context.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
    {
        context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }
    await next();
});
app.UseCors("AllowFrontend");
app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program { }
