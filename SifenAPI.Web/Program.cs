using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using SifenAPI.Web;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 14_000_000);
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));

var settings = builder.Configuration.GetSection("Sifen").Get<Settings>() ?? new Settings();
settings.Validate();
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISifenGateway, SifenGateway>();
var connection = builder.Configuration.GetConnectionString("Sifen");
if (!string.IsNullOrWhiteSpace(connection))
{
    builder.Services.AddDbContext<Store>(o => o.UseNpgsql(connection));
    if (settings.Transmitir) builder.Services.AddHostedService<DispatchWorker>();
}

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Sifen API", Version = "v1",
        Description = "API de documentos electrónicos SIFEN v150. Envíe X-API-Key y, si corresponde, X-Contribuyente."
    });
    o.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey, Name = "X-API-Key", In = ParameterLocation.Header,
        Description = "Clave asignada al cliente de la API."
    });
    o.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("ApiKey", document)] = []
    });
    o.OperationFilter<SifenHeaders>();
});

var app = builder.Build();
if (settings.CrearBase && connection is not null)
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<Store>().Database.EnsureCreatedAsync();
}

app.UseExceptionHandler(error => error.Run(async context =>
{
    var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    var status = exception is BadHttpRequestException http ? http.StatusCode : 500;
    await Results.Problem(statusCode: status, title: status == 500
        ? "No se pudo completar la operación." : "Solicitud inválida o de tamaño no admitido.").ExecuteAsync(context);
}));
if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Sifen:Swagger"))
{
    app.UseSwagger();
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/swagger/v1/swagger.json", "Sifen API v1"));
}

app.MapGet("/health", async (HttpContext context, CancellationToken ct) =>
{
    var db = context.RequestServices.GetService<Store>();
    return db is null || await db.Database.CanConnectAsync(ct)
        ? Results.Ok(new { estado = "Disponible", persistencia = db is null ? "Deshabilitada" : "Disponible" })
        : Results.Problem(statusCode: 503, title: "Base de datos no disponible.");
}).WithSummary("Consultar disponibilidad");

app.Use(async (context, next) =>
{
    var request = context.Request;
    if (!request.Path.StartsWithSegments("/v1"))
    {
        await next(context);
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    if (!request.Headers.TryGetValue("X-API-Key", out var values) || values.Count != 1 ||
        values[0] is not { Length: >= 32 and <= 256 } key)
    {
        await Api.Problem(401, "Clave de API requerida.").ExecuteAsync(context);
        return;
    }
    var digest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
    var client = settings.Clientes.SingleOrDefault(c =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(c.ApiKeySha256), digest));
    if (client is null)
    {
        await Api.Problem(401, "Clave de API no válida.").ExecuteAsync(context);
        return;
    }
    var header = request.Headers["X-Contribuyente"];
    if (header.Count > 1)
    {
        await Api.Problem(400, "Informe un único X-Contribuyente.").ExecuteAsync(context);
        return;
    }
    var taxpayer = header.Count == 0 && client.Contribuyentes.Length == 1 ? client.Contribuyentes[0]
        : client.Contribuyentes.SingleOrDefault(x => x.Ruc == header.ToString());
    if (taxpayer is null)
    {
        await Api.Problem(403, "Seleccione un contribuyente autorizado mediante X-Contribuyente.").ExecuteAsync(context);
        return;
    }
    context.Items[typeof(Api.Access)] = new Api.Access(client.Id, taxpayer);
    await next(context);
});
Api.Map(app.MapGroup("/v1"));
app.Run();

public partial class Program;
