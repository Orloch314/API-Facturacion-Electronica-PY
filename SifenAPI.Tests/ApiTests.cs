using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Integraciones.Sifen;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using SifenAPI.Web;

namespace SifenAPI.Tests;

public sealed class ApiTests
{
    [PostgresFact]
    public async Task AuthenticatedPilotFlowAndUncertainSendRecovery()
    {
        var dbName = "sifen_test_" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SIFEN_TEST_POSTGRES"));
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"""CREATE DATABASE "{dbName}" """, admin))
            await create.ExecuteNonQueryAsync();
        connection.Database = dbName;
        var pfx = Path.Combine(Path.GetTempPath(), dbName + ".pfx");
        var config = new Dictionary<string, string?>();
        void Set(string name, string value)
        {
            config[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        try
        {
            using var certificate = InvoiceTests.Certificate();
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            await File.WriteAllBytesAsync(pfx, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, password));
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var secondKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Set("ConnectionStrings__Sifen", connection.ConnectionString);
            Set("Sifen__CrearBase", "true");
            Set("Sifen__Transmitir", "true");
            Set("Sifen__Clientes__0__Id", "tributa-demo");
            Set("Sifen__Clientes__0__ApiKeySha256", Store.Digest(Encoding.UTF8.GetBytes(key)));
            Set("Sifen__Clientes__0__Contribuyentes__0__Ruc", "80000000");
            Set("Sifen__Clientes__0__Contribuyentes__0__Dv", "5");
            Set("Sifen__Clientes__0__Contribuyentes__0__Pfx", pfx);
            Set("Sifen__Clientes__0__Contribuyentes__0__PfxPassword", password);
            Set("Sifen__Clientes__0__Contribuyentes__0__CscId", "1");
            Set("Sifen__Clientes__0__Contribuyentes__0__Csc", new string('S', 32));
            Set("Sifen__Clientes__0__Contribuyentes__0__Transmitir", "true");
            Set("Sifen__Clientes__0__Contribuyentes__1__Ruc", "80000001");
            Set("Sifen__Clientes__0__Contribuyentes__1__Dv", "3");
            Set("Sifen__Clientes__1__Id", "otro-cliente");
            Set("Sifen__Clientes__1__ApiKeySha256", Store.Digest(Encoding.UTF8.GetBytes(secondKey)));
            Set("Sifen__Clientes__1__Contribuyentes__0__Ruc", "80000000");
            Set("Sifen__Clientes__1__Contribuyentes__0__Dv", "5");
            var clock = new ManualTime();
            var simulated = new SimulatedSifen();
            using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
                builder.ConfigureTestServices(services =>
                {
                    var worker = services.Single(x => x.ServiceType == typeof(IHostedService) &&
                        x.ImplementationType == typeof(DispatchWorker));
                    services.Remove(worker);
                    services.AddSingleton<DispatchWorker>();
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                    services.Replace(ServiceDescriptor.Singleton<ISifenGateway>(simulated));
                });
            });
            using var http = host.CreateClient();
            var tribut = new SifenClient(http, key, "80000000");
            var receiver = new SifenClient(http, key, "80000001");
            var other = new SifenClient(http, secondKey, "80000000");
            var worker = host.Services.GetRequiredService<DispatchWorker>();
            var input = InvoiceTests.Example;

            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            Assert.Contains("Idempotency-Key", await http.GetStringAsync("/swagger/v1/swagger.json"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/v1/documents/generate", input)).StatusCode);
            var draft = await tribut.GenerarAsync(input);
            Assert.True(draft.Success, draft.Content.ToString());
            var cdc = draft.Content.GetProperty("cdc").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await tribut.ValidarAsync(Encoding.UTF8.GetBytes(
                draft.Content.GetProperty("xml").GetString()!))).Status);

            var requests = await Task.WhenAll(tribut.EmitirAsync(input, "tributa-0001"), tribut.EmitirAsync(input, "tributa-0001"));
            Assert.All(requests, result => Assert.True(result.Success, result.Content.ToString()));
            Assert.Equal(requests[0].Content.GetProperty("id").GetInt64(), requests[1].Content.GetProperty("id").GetInt64());
            Assert.Equal(HttpStatusCode.Conflict, (await tribut.EmitirAsync(input with { Numero = "0000002" }, "tributa-0001")).Status);
            Assert.Equal(HttpStatusCode.Conflict, (await tribut.EmitirAsync(input, "tributa-otro")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await other.ConsultarAsync(cdc)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await receiver.ConsultarAsync(cdc)).Status);

            await worker.RunOne(default);
            Assert.Equal(1, simulated.Submissions);
            var uncertain = await tribut.ConsultarAsync(cdc);
            Assert.Equal("Incierto", uncertain.Content.GetProperty("estado").GetString());
            Assert.False(await worker.RunOne(default));
            clock.Now += TimeSpan.FromMinutes(10);
            await worker.RunOne(default);
            var resolved = await tribut.ConsultarAsync(cdc);
            Assert.Equal("Autorizado", resolved.Content.GetProperty("estado").GetString());
            Assert.Equal("1234567890", resolved.Content.GetProperty("protocolo").GetString());
            Assert.Equal(1, simulated.Submissions);
            Assert.Equal(1, simulated.Consultations);

            var xml = Encoding.UTF8.GetBytes(resolved.Content.GetProperty("xml").GetString()!);
            var imported = await receiver.ImportarAsync(xml);
            Assert.True(imported.Success, imported.Content.ToString());
            Assert.Equal(xml, imported.Content.GetProperty("xmlOriginal").GetBytesFromBase64());
            Assert.Equal(HttpStatusCode.OK, (await receiver.ImportarAsync(xml)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await other.ConsultarAsync(cdc)).Status);

            var batch = await Post("v1/batches", new { documentos = new[]
            {
                input with { Numero = "0000002" }, input with { Numero = "0000003" }
            } }, "tributa-lote");
            Assert.Equal(202, (int)batch.StatusCode);
            var batchUri = batch.Headers.Location!;
            Assert.True(await worker.RunOne(default));
            Assert.False(await worker.RunOne(default));
            clock.Now += TimeSpan.FromMinutes(10);
            Assert.True(await worker.RunOne(default));
            var batchResult = await ScopedGet(batchUri);
            Assert.Contains("Procesado", batchResult);
            Assert.Contains("Autorizado", batchResult);
            Assert.Contains("Rechazado", batchResult);

            var cancel = await Post("v1/events/cancellation", new { cdc, motivo = "Corrección sintética" }, "tributa-cancelar");
            Assert.True(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
            await worker.RunOne(default);
            Assert.Equal("Cancelado", (await tribut.ConsultarAsync(cdc)).Content.GetProperty("estadoEvento").GetString());
            var invalid = await Post("v1/events/invalidation", new
            {
                timbrado = input.Timbrado, establecimiento = input.Establecimiento, puntoExpedicion = input.PuntoExpedicion,
                desde = "0000010", hasta = "0000012", tipo = "Factura", motivo = "Numeración de prueba"
            }, "tributa-inutilizar");
            Assert.True(invalid.IsSuccessStatusCode, await invalid.Content.ReadAsStringAsync());
            await worker.RunOne(default);
            var result = await ScopedGet(invalid.Headers.Location!);
            Assert.Contains("Autorizado", result);
            Assert.Equal(HttpStatusCode.Conflict, (await tribut.EmitirAsync(input with { Numero = "0000011" }, "tributa-numero-inutil")).Status);

            async Task<HttpResponseMessage> Post<T>(string path, T body, string idempotency)
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = JsonContent.Create(body, options: new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                    {
                        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                    })
                };
                message.Headers.Add("X-API-Key", key);
                message.Headers.Add("X-Contribuyente", "80000000");
                message.Headers.Add("Idempotency-Key", idempotency);
                return await http.SendAsync(message);
            }

            async Task<string> ScopedGet(Uri uri)
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.Add("X-API-Key", key);
                message.Headers.Add("X-Contribuyente", "80000000");
                using var response = await http.SendAsync(message);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
        }
        finally
        {
            foreach (var (name, value) in config) Environment.SetEnvironmentVariable(name, value);
            if (File.Exists(pfx)) File.Delete(pfx);
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{dbName}" WITH (FORCE)""", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SimulatedSifen : ISifenGateway
    {
        private XElement? received;
        private string[] batchCdcs = [];
        public int Submissions { get; private set; }
        public int Consultations { get; private set; }

        public Task<SoapResult> Send(Taxpayer taxpayer, string path, XElement request, string response, CancellationToken ct)
        {
            if (path == SifenGateway.Receive)
            {
                Submissions++;
                received = request.Element(SifenGateway.N + "xDE")!.Elements().Single();
                throw new HttpRequestException("Respuesta perdida después de recibir el DE.");
            }
            XElement payload;
            if (path == SifenGateway.Batches)
            {
                using var buffer = new MemoryStream(Convert.FromBase64String(SifenGateway.Value(request, "xDE")!));
                using var zip = new System.IO.Compression.ZipArchive(buffer);
                using var entry = Assert.Single(zip.Entries).Open();
                var lot = XElement.Load(entry);
                Assert.Equal("rLoteDE", lot.Name.LocalName);
                batchCdcs = lot.Elements().Select(x => (string)x.Element(SifenGateway.N + "DE")!.Attribute("Id")!).ToArray();
                Assert.Equal(2, batchCdcs.Length);
                payload = SifenGateway.Field(response, new[] { SifenGateway.Field("dCodRes", "0300"),
                    SifenGateway.Field("dProtConsLote", "11158097383597290") });
            }
            else if (path == SifenGateway.BatchStatus)
            {
                Assert.Equal("11158097383597290", SifenGateway.Value(request, "dProtConsLote"));
                payload = SifenGateway.Field(response, new[] { SifenGateway.Field("dCodResLot", "0362"),
                    Outcome("gResProcLote", batchCdcs[0], true, "0260"),
                    Outcome("gResProcLote", batchCdcs[1], false, "1305") });
            }
            else if (path == SifenGateway.Events)
            {
                var eventId = (string)request.Descendants(SifenGateway.N + "rEve").Single().Attribute("Id")!;
                payload = SifenGateway.Field(response, Outcome("gResProcEVe", eventId, true, "0600"));
            }
            else
            {
                Assert.Equal(SifenGateway.DocumentStatus, path);
                Consultations++;
                payload = SifenGateway.Field(response, new[] { SifenGateway.Field("dCodRes", "0422"),
                    SifenGateway.Field("xContenDE", new[] { received!, SifenGateway.Field("dProtAut", "1234567890") }) });
            }
            return Task.FromResult(SifenGateway.Decode(
                new XElement(SifenGateway.Soap + "Envelope", new XElement(SifenGateway.Soap + "Body", payload)).ToString(), response));
        }

        private static XElement Outcome(string name, string id, bool accepted, string code) =>
            SifenGateway.Field(name, new[] { SifenGateway.Field("id", id),
                SifenGateway.Field("dEstRes", accepted ? "Aprobado" : "Rechazado"),
                accepted ? SifenGateway.Field("dProtAut", "1234567890") : null,
                SifenGateway.Field("gResProc", SifenGateway.Field("dCodRes", code)) });
    }
}

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SIFEN_TEST_POSTGRES")))
            Skip = "Configure SIFEN_TEST_POSTGRES para ejecutar PostgreSQL.";
    }
}
