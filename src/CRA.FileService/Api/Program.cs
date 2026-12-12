using CRA.FileService.Application;
using CRA.Shared.Kernel;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSharedKernel(typeof(CRA.FileService.Application.AssemblyReference).Assembly);

builder.Services.AddAuthentication();
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();
