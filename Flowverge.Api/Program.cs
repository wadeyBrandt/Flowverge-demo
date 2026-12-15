using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Flowverge.Api.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

var connStr = Environment.GetEnvironmentVariable("DATABASE_URL")
    ?? builder.Configuration.GetConnectionString("DefaultConnection");

if (!string.IsNullOrWhiteSpace(connStr))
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

using (var scope = app.Services.CreateScope())
{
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
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();

app.Run();
