using BitNest;
using Serilog;

internal class Program
{
    public static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(new ConfigurationBuilder().AddJsonFile("appsettings.json").Build())
            .WriteTo.Console()
            .CreateLogger();

        try
        {
            Log.Information("Starting web host");
            var builder = WebApplication.CreateBuilder(args);
            BitNestApp.ConfigureServices(builder);

            var app = builder.Build();
            await BitNestApp.InitializeAsync(app);
            BitNestApp.ConfigurePipeline(app);

            await app.RunAsync();
        }
        // EF tooling intentionally aborts startup after obtaining the host services.
        catch (Exception ex) when (ex is not HostAbortedException)
        {
            Log.Fatal(ex, "Host terminated unexpectedly");
            throw;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}
