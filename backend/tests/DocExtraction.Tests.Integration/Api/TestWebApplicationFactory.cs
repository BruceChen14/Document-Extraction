using DocExtraction.Application.Interfaces;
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

    public TestWebApplicationFactory()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocExtraction_IntTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var dbPath = Path.Combine(_tempRoot, "test_doc_engine.db");
        var connStr = $"Data Source={dbPath}";

        builder.UseSetting("ConnectionStrings:DefaultConnection", connStr);
        builder.UseSetting("Storage:RootPath", _tempRoot);

        builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(DbContextOptions<DocEngineDbContext>));
            services.AddDbContext<DocEngineDbContext>(options => options.UseSqlite(connStr));

            services.RemoveAll(typeof(IFileStorageService));
            services.AddSingleton<IFileStorageService>(new LocalFileStorageService(_tempRoot));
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
