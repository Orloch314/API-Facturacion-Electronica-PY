using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Integraciones.Sifen;

public sealed record SifenReply(HttpStatusCode Status, JsonElement Content)
{
    public bool Success => (int)Status is >= 200 and < 300;
}

public sealed class SifenClient(HttpClient http, string apiKey, string ruc)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public Task<SifenReply> GenerarAsync<T>(T factura, CancellationToken ct = default) =>
        Post("documents/generate", factura, null, ct);

    public Task<SifenReply> ValidarAsync(byte[] xml, CancellationToken ct = default) =>
        Post("documents/validate", new { xml }, null, ct);

    public Task<SifenReply> ImportarAsync(byte[] xml, CancellationToken ct = default) =>
        Post("documents/import", new { xml }, null, ct);

    public Task<SifenReply> EmitirAsync<T>(T factura, string claveIdempotencia, CancellationToken ct = default) =>
        Post("documents/issue", factura, claveIdempotencia, ct);

    public Task<SifenReply> ConsultarAsync(string cdc, bool consultarSifen = false, CancellationToken ct = default) =>
        Send(HttpMethod.Get, $"documents/{Uri.EscapeDataString(cdc)}{(consultarSifen ? "?consultarSifen=true" : "")}", null, null, ct);

    public Task<SifenReply> ConsultarTramiteAsync(long id, CancellationToken ct = default) =>
        Send(HttpMethod.Get, $"batches/{id}", null, null, ct);

    private Task<SifenReply> Post<T>(string path, T input, string? key, CancellationToken ct) =>
        Send(HttpMethod.Post, path, JsonContent.Create(input, options: JsonOptions), key, ct);

    private async Task<SifenReply> Send(HttpMethod method, string path, HttpContent? body,
        string? key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "v1/" + path) { Content = body };
        request.Headers.Add("X-API-Key", apiKey);
        request.Headers.Add("X-Contribuyente", ruc);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        using var response = await http.SendAsync(request, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var content = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return new(response.StatusCode, content.RootElement.Clone());
    }
}
