var builder = WebApplication.CreateBuilder(args);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

app.UseCors();
app.MapGet("/", () => Results.Ok(new
{
    service = "ShopFlow gateway",
    routes = new[] { "/catalog/api/products", "/ordering/api/orders" }
}));
app.MapReverseProxy();

app.Run();
