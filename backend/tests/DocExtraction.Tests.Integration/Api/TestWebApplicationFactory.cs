using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Infrastructure.Output;
using DocExtraction.Infrastructure.Persistence;
using DocExtraction.Infrastructure.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocExtraction.Tests.Integration.Api;

public class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _tempRoot;
    private readonly bool _enableBackgroundDispatcher;
    private readonly int _pollIntervalSeconds;
    private readonly int _retryLimit;
    private readonly IDocumentOutputAdapter? _overrideOutputAdapter;
    private readonly bool _enableDatabaseProjection;
    private readonly string? _configRootOverride;

    public string ExportPath { get; }
    public string DbPath => Path.Combine(_tempRoot, "test_doc_engine.db");

    public TestWebApplicationFactory()
        : this(enableBackgroundDispatcher: false, pollIntervalSeconds: 1, retryLimit: 5, overrideOutputAdapter: null, enableDatabaseProjection: false, configRootOverride: null)
    {
    }

    private TestWebApplicationFactory(
        bool enableBackgroundDispatcher,
        int pollIntervalSeconds,
        int retryLimit,
        IDocumentOutputAdapter? overrideOutputAdapter,
        bool enableDatabaseProjection,
        string? configRootOverride)
    {
        _enableBackgroundDispatcher = enableBackgroundDispatcher;
        _pollIntervalSeconds = pollIntervalSeconds;
        _retryLimit = retryLimit;
        _overrideOutputAdapter = overrideOutputAdapter;
        _enableDatabaseProjection = enableDatabaseProjection;
        _configRootOverride = configRootOverride;

        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocExtraction_IntTests_{Guid.NewGuid():N}");
        ExportPath = Path.Combine(_tempRoot, "exports");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(ExportPath);
    }

    public static TestWebApplicationFactory Create(
        bool enableBackgroundDispatcher = false,
        int pollIntervalSeconds = 1,
        int retryLimit = 5,
        IDocumentOutputAdapter? overrideOutputAdapter = null,
        bool enableDatabaseProjection = false,
        string? configRootOverride = null)
        => new(enableBackgroundDispatcher, pollIntervalSeconds, retryLimit, overrideOutputAdapter, enableDatabaseProjection, configRootOverride);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var dbPath = DbPath;
        var connStr = $"Data Source={dbPath}";

        builder.UseSetting("ConnectionStrings:DefaultConnection", connStr);
        builder.UseSetting("ConnectionStrings:BusinessDbConnection", "");
        builder.UseSetting("Storage:RootPath", _tempRoot);
        builder.UseSetting("Storage:ExportPath", ExportPath);
        builder.UseSetting("Output:Mode", "FILE");
        builder.UseSetting("Output:EnableDatabaseProjection", _enableDatabaseProjection.ToString());
        builder.UseSetting("Output:ExportPath", ExportPath);
        builder.UseSetting("Output:RetryLimit", _retryLimit.ToString());
        builder.UseSetting("Output:PollIntervalSeconds", _pollIntervalSeconds.ToString());
        builder.UseSetting("Output:EnableBackgroundDispatcher", _enableBackgroundDispatcher.ToString());
        if (!string.IsNullOrWhiteSpace(_configRootOverride))
        {
            builder.UseSetting("Config:RootPath", _configRootOverride);
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(DbContextOptions<DocEngineDbContext>));
            services.AddDbContext<DocEngineDbContext>(options => options.UseSqlite(connStr));

            services.RemoveAll(typeof(IFileStorageService));
            services.AddSingleton<IFileStorageService>(new LocalFileStorageService(_tempRoot));

            var outputOptions = new OutputOptions
            {
                Mode = "FILE",
                EnableDatabaseProjection = _enableDatabaseProjection,
                ExportPath = ExportPath,
                RetryLimit = _retryLimit,
                PollIntervalSeconds = _pollIntervalSeconds,
                BackoffSeconds = new[] { 1, 2, 5 },
                EnableBackgroundDispatcher = _enableBackgroundDispatcher
            };
            services.RemoveAll(typeof(OutputOptions));
            services.AddSingleton(outputOptions);

            if (_overrideOutputAdapter != null)
            {
                services.RemoveAll(typeof(IDocumentOutputAdapter));
                services.AddSingleton(_overrideOutputAdapter);
            }
            else if (!_enableDatabaseProjection)
            {
                services.RemoveAll(typeof(IDocumentOutputAdapter));
                services.AddSingleton<IDocumentOutputAdapter>(new FileOutputAdapter(outputOptions));
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_tempRoot))
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup errors on Windows file locks
            }
        }
    }
}
