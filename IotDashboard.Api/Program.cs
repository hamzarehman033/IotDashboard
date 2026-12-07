using IotDashboard.Api.Util;
using IotDashboard.Api.Hubs;
using IotDashboard.Api.Services;
using IotDashboard.Application.Dtos.Configs;
using IotDashboard.Application.Handlers.Interface;
using IotDashboard.Application.Util;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using QuestPDF.Infrastructure;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
QuestPDF.Settings.License = LicenseType.Community;
// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "IotDashboard API", Version = "v1" });
    c.OperationFilter<FiltersSwaggerConfigs>();
    // Add JWT Authentication
    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "JWT Authentication",
        Description = "Enter JWT Bearer token",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer", // Must be lower case
        BearerFormat = "JWT",
        Reference = new OpenApiReference
        {
            Id = JwtBearerDefaults.AuthenticationScheme,
            Type = ReferenceType.SecurityScheme
        }
    };

    c.AddSecurityDefinition(JwtBearerDefaults.AuthenticationScheme, securityScheme);
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        { securityScheme, new string[] { } }
    });
});

builder.Services.SetupApplication(builder.Configuration.GetConnectionString("default"), builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddSignalR();
builder.Services.AddSingleton<IMqttPayloadDecoder, MqttPayloadDecoder>();
builder.Services.AddSingleton<ITelemetryPersistenceService, TelemetryPersistenceService>();
builder.Services.AddSingleton<IAiVisionPersistenceService, AiVisionPersistenceService>();
builder.Services.AddSingleton<IRadarPersistenceService, RadarPersistenceService>();
builder.Services.AddSingleton<IReportExcelExportService, ReportExcelExportService>();
builder.Services.AddSingleton<IReportPdfExportService, ReportPdfExportService>();
builder.Services.AddSingleton<IReportCsvExportService, ReportCsvExportService>();
builder.Services.AddTransient<IReportDownloadService, ReportDownloadService>();
builder.Services.AddTransient<IStatisticService, StatisticService>();
builder.Services.AddScoped<IDeviceDataService, DeviceDataService>();
builder.Services.AddSingleton<IActivityDeviceNotifier, ActivityDeviceNotifier>();
builder.Services.Configure<TelemetryRetentionOptions>(
    builder.Configuration.GetSection(TelemetryRetentionOptions.SectionName));
builder.Services.Configure<CameraRecordingOptions>(
    builder.Configuration.GetSection(CameraRecordingOptions.SectionName));
builder.Services.AddScoped<ICameraRecordingService, CameraRecordingService>();
builder.Services.AddHttpClient<IChatService, ChatService>((sp, client) =>
{
    var foundry = sp.GetRequiredService<IOptions<FoundryConfigs>>().Value;
    client.Timeout = TimeSpan.FromSeconds(foundry.TimeoutSeconds > 0 ? foundry.TimeoutSeconds : 180);
});
builder.Services.AddHostedService<MqttConnectionHostedService>();
builder.Services.AddHostedService<TelemetryRetentionHostedService>();
var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors(x => x.SetIsOriginAllowed(_ => true).AllowAnyMethod().AllowAnyHeader().AllowCredentials());
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();



await app.ApplyPendingMigrations();
app.UseMiddleware<LocalizationMiddleware>();

app.MapGet("/", () => Results.Ok(new
{
    status = "Success",
    message = "Server is running.",
    utc = DateTime.UtcNow
})).AllowAnonymous();
app.MapControllers();
app.MapHub<DeviceDataHub>("/hubs/device-data");
app.MapHub<CameraStreamHub>("/hubs/camera-stream");
app.MapHub<ActivityHub>("/hubs/activity");

// Initialize device data service for MQTT to SignalR integration
using (var scope = app.Services.CreateScope())
{
    var deviceDataService = scope.ServiceProvider.GetRequiredService<IDeviceDataService>();
    await deviceDataService.InitializeAsync();
}

app.Run();
