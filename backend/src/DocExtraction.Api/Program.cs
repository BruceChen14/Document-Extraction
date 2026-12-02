using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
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
builder.Services.AddScoped<DocumentIngestionService>();
builder.Services.AddScoped<IDocumentParserClient, PythonDocumentParserClient>();
builder.Services.AddScoped<DocumentParsingService>();

// CORS for Angular review UI
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins("http://localhost:4200")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

var app = builder.Build();

// Auto-initialize SQLite database on startup
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
    await DbInitializer.InitializeAsync(dbContext);
}

// Configure HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowFrontend");
app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program { }
