using System.Runtime.InteropServices;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.EntityFrameworkCore;

using Serilog;

using Mirror.Cloud.Controllers;
using Mirror.Cloud.Objects;

namespace Mirror.Cloud;

public partial class CloudWebAPI : ObservableObject
{
    private WebApplication? app;
    
    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool hasErrored;
    
    public event Action<string, string, string>? OnError;
    
#pragma warning disable CS0067 // Event is never used
    public event Action<string>? OnInitialized;
#pragma warning restore CS0067 // Event is never used
    
    public async Task Run()
    {
        ResetStatus();
        
        await StopAsync();
        
        var builder = WebApplication.CreateBuilder([]);
        var services = builder.Services;

        services.AddControllers(options => options.Filters.Add(new BinaryJsonResultFilter()))
            .AddApplicationPart(typeof(CloudApiController).Assembly);
        builder.Logging.AddConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        builder.Logging.AddFilter((_, _) => false);
        
        services.AddDbContext<DbContext>(opt => opt.UseInMemoryDatabase("Mirror.Cloud.Controllers"));
        services.AddEndpointsApiExplorer();

        services.AddHsts(options =>
        {
            options.Preload = true;
            options.IncludeSubDomains = true;
            options.MaxAge = TimeSpan.FromDays(365);
        });

        services.AddCors(options =>
        {
            options.AddDefaultPolicy(policyBuilder =>
            {
                policyBuilder.AllowAnyOrigin()
                        .AllowAnyMethod()
                        .AllowAnyHeader();
            });
        });

        app = builder.Build();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error");
            app.UseHsts();
        }

        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapControllers();
        
        app.Use(async (context, next) =>
        {
            await next();

            /* An editor connected through the bridge asks again every few seconds and posts its log as
             * it goes, which would bury everything else said here */
            if (IsBridgeChatter(context.Request.Path)) return;

            var path = context.Request.Path + context.Request.QueryString;
            var statusCode = context.Response.StatusCode;

            Log.Information("[Mirror.Cloud]: {Path} | {StatusCode}", path, statusCode);
        });

        var URL = $"http://localhost:1500";
        
        Log.Information($"Framework: {RuntimeInformation.FrameworkDescription}");
        Log.Information($"Mirror.Cloud is running in the background: {URL}");
        
        try
        {
            IsRunning = true;
            
            await app.RunAsync(URL);
        }
        catch (IOException ex) when (ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
        {
            Log.Error($"Failed to start Mirror.Cloud: Address already in use ({URL})");
            
            IsRunning = false;
            HasErrored = true;
            
            OnError?.Invoke("Failed to start API", $"Failed to start the Cloud Web API", $"Address already in use ({URL})");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Unexpected error while starting Mirror.Cloud");
        }
    }
    
    public async Task StopAsync()
    {
        if (app is not null)
        {
            Log.Information("Stopping Mirror.Cloud...");
            await app.StopAsync();

            ResetStatus();
            
            Log.Information("Mirror.Cloud stopped");
        }
    }

    private static bool IsBridgeChatter(PathString path)
    {
        var value = path.Value ?? string.Empty;

        return value.EndsWith("/bridge/next", StringComparison.OrdinalIgnoreCase) ||
               (value.Contains("/bridge/jobs/", StringComparison.OrdinalIgnoreCase) && value.EndsWith("/log", StringComparison.OrdinalIgnoreCase)) ||
               value.Contains("/bridge/queries/", StringComparison.OrdinalIgnoreCase);
    }

    private void ResetStatus()
    {
        IsRunning = false;
        HasErrored = false;
    }
}
