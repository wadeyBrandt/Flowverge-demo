using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Flowverge.Api.Data;

var builder = WebApplication.CreateBuilder(args);

// Render tells the app which port to use via the PORT variable
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddControllers();

var connStr = Environment.GetEnvironmentVariable("DATABASE_URL")
    ?? builder.Configuration.GetConnectionString("DefaultConnection");

var usingPostgres = !string.IsNullOrWhiteSpace(connStr);

if (usingPostgres)
{
    builder.Services.AddDbContext<FlowvergeDbContext>(opt =>
        opt.UseNpgsql(connStr));
}
else
{
    builder.Services.AddDbContext<FlowvergeDbContext>(opt =>
        opt.UseInMemoryDatabase("FlowvergePrototypeDb"));
}

var app = builder.Build();

void InitialiseDatabase()
{
    try
    {
        app.Logger.LogInformation("Database initialisation starting...");
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FlowvergeDbContext>();
        db.Database.EnsureCreated();

        try
        {
            var creator = db.GetService<IRelationalDatabaseCreator>();
            creator.CreateTables();
        }
        catch
        {
            // Tables already exist
        }

        app.Logger.LogInformation("Database initialisation complete.");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Database initialisation FAILED. Check DATABASE_URL and that the database is running.");
    }
}

if (usingPostgres)
{
    // Run in the background so the web server opens its port immediately
    _ = Task.Run(InitialiseDatabase);
}
else
{
    // In-memory database is instant, so keep it synchronous
    InitialiseDatabase();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();

app.Run();