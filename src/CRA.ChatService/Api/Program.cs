using CRA.ChatService.Application;
using CRA.Shared.Kernel;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSharedKernel(typeof(CRA.ChatService.Application.AssemblyReference).Assembly);

builder.Services.AddAuthentication();
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSignalR();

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
