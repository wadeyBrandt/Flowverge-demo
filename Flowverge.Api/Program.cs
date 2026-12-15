using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddDbContext<FlowvergeDbContext>(opt =>
    opt.UseInMemoryDatabase("FlowvergePrototypeDb"));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<FlowvergeDbContext>();
    db.Database.EnsureCreated();
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();

app.Run();
