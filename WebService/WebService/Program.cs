using Microsoft.EntityFrameworkCore;
using WebService.Data;
using WebService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var serviceDbPath = @"C:\Users\BOYRAZ\Desktop\WebService\WebService\service.db";
var dataDbPath = @"C:\Users\BOYRAZ\Desktop\WebService\WebService\data.db";

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={serviceDbPath}"));

// DATA.DB baðlantýsý
builder.Services.AddDbContext<DataDbContext>(options =>
    options.UseSqlite($"Data Source={dataDbPath}"));

// Dinamik data yazma servisi
builder.Services.AddScoped<DynamicDataService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseAuthorization();
app.MapControllers();

app.Run();