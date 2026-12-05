using BitNest.Sharing;

var builder = WebApplication.CreateBuilder(args);
SharingApp.ConfigureServices(builder);
var app = builder.Build();
await SharingApp.InitializeAsync(app);
SharingApp.ConfigurePipeline(app);
await app.RunAsync();
