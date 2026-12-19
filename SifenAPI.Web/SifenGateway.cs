using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SifenAPI.Core;

namespace SifenAPI.Web;

internal interface ISifenGateway
{
    Task<SoapResult> Send(Taxpayer taxpayer, string path, XElement request, string response, CancellationToken ct);
}

internal sealed record SoapResult(XElement Payload, string Original);

internal sealed class SifenGateway : ISifenGateway
{
    internal static readonly XNamespace N = SifenDocumentValidator.Namespace;
    internal static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    internal const string Receive = "sync/recibe.wsdl";
    internal const string Batches = "async/recibe-lote.wsdl";
    internal const string BatchStatus = "consultas/consulta-lote.wsdl";
    internal const string DocumentStatus = "consultas/consulta.wsdl";
    internal const string TaxpayerStatus = "consultas/consulta-ruc.wsdl";
    internal const string Events = "eventos/evento.wsdl";

    public async Task<SoapResult> Send(Taxpayer taxpayer, string path, XElement request, string response, CancellationToken ct)
    {
        using var certificate = taxpayer.Certificate();
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ClientCertificateOptions = ClientCertificateOption.Manual,
            CheckCertificateRevocationList = true
        };
        handler.ClientCertificates.Add(certificate);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var host = taxpayer.Production ? "sifen.set.gov.py" : "sifen-test.set.gov.py";
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "env", Soap),
            new XElement(Soap + "Header"), new XElement(Soap + "Body", request));
        using var message = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/de/ws/{path}");
        message.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/soap+xml");
        using var result = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        result.EnsureSuccessStatusCode();
        await using var stream = await result.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0)
        {
            if (text.Length + count > 10_000_000) throw new InvalidDataException("Respuesta SIFEN demasiado grande.");
            text.Append(buffer, 0, count);
        }
        var original = text.ToString();
        return Decode(original, response);
    }

    internal static SoapResult Decode(string original, string response)
    {
        using var input = new StringReader(original);
        using var xml = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 10_000_000
        });
        var root = XElement.Load(xml, LoadOptions.PreserveWhitespace);
        var payload = root.Name == Soap + "Envelope" ? root.Element(Soap + "Body")?.Elements().SingleOrDefault() : null;
        if (payload?.Name != N + response)
            throw new InvalidDataException("Respuesta SOAP inesperada de SIFEN.");
        return new(payload, original);
    }

    internal static XElement Request(string name, long control, params XElement[] fields) =>
        new(N + name, new XElement(N + "dId", control.ToString(CultureInfo.InvariantCulture)), fields);

    internal static XElement Field(string name, object value) => new(N + name, value);
    internal static string? Value(XElement? parent, string name) => parent?.Element(N + name)?.Value.Trim();
    internal static bool Protocol(string? value) => value is { Length: >= 1 and <= 25 } && value.All(char.IsAsciiDigit);

    internal static XElement Batch(long control, IEnumerable<string> documents)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("rLoteDE.xml").Open())
        using (var output = new StreamWriter(entry, new UTF8Encoding(false)))
        {
            output.Write("<rLoteDE>");
            foreach (var document in documents) output.Write(document);
            output.Write("</rLoteDE>");
        }
        var encoded = Convert.ToBase64String(bytes.ToArray());
        if (encoded.Length > 999_000) throw new FormatException("El lote supera el tamaño de envío admitido.");
        return Request("rEnvioLote", control, Field("xDE", encoded));
    }

    internal static (string State, string? Protocol, string? Code) Outcome(XElement? result, string? identity,
        string approvalCode)
    {
        var code = Value(result?.Element(N + "gResProc") ?? result, "dCodRes");
        var protocol = Value(result, "dProtAut");
        var state = Value(result, "dEstRes");
        if (Value(result, "id") != identity) return ("Incierto", null, code);
        if (code == approvalCode && state is ("Aprobado" or "Aprobado con observación" or "Aprobado con observaciones") && Protocol(protocol))
            return ("Autorizado", protocol, code);
        return (state == "Rechazado" && code is not null && code != approvalCode ? "Rechazado" : "Incierto", null, code);
    }
}
