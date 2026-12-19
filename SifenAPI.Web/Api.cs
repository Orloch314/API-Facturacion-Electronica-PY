using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SifenAPI.Core;

namespace SifenAPI.Web;

internal static class Api
{
    internal sealed record Access(string Client, Taxpayer Taxpayer)
    {
        public string Ruc => Taxpayer.Ruc;
        public string Environment => Taxpayer.Ambiente;
        public object[] DocumentKey(string cdc) => [Client, Ruc, Environment, cdc];
    }
    internal sealed record XmlInput(byte[] Xml);
    internal sealed record BatchInput(IReadOnlyList<Factura> Documentos);
    internal sealed record CancellationInput(string Cdc, string Motivo);
    internal sealed record InvalidationInput(string Timbrado, string Establecimiento, string PuntoExpedicion,
        string Desde, string Hasta, TipoDocumento Tipo, string Motivo);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/documents/generate", Generate).WithSummary("Generar borrador de documento electrónico")
            .Produces<DocumentoGenerado>().ProducesProblem(422);
        api.MapPost("/documents/validate", Validate).WithSummary("Validar XML localmente")
            .Produces<SifenValidationResult>().ProducesProblem(422);
        api.MapPost("/documents/sign", Sign).WithSummary("Firmar localmente y generar el QR")
            .Produces<DocumentoGenerado>().ProducesProblem(422);
        api.MapPost("/documents/import", Import).WithSummary("Guardar XML firmado conservando sus bytes originales");
        api.MapPost("/documents/issue", (Factura f, HttpContext c, Settings s, TimeProvider t, CancellationToken ct) =>
            Queue(c, s, t, "Emision", f, [f], ct)).WithSummary("Encolar emisión individual");
        api.MapGet("/documents/{cdc}", GetDocument).WithSummary("Recuperar XML, estado y protocolo por CDC");
        api.MapGet("/taxpayers/{ruc}", GetTaxpayer).WithSummary("Consultar RUC en SIFEN");
        api.MapPost("/batches", (BatchInput b, HttpContext c, Settings s, TimeProvider t, CancellationToken ct) =>
            Queue(c, s, t, "Lote", b, b.Documentos, ct)).WithSummary("Encolar un lote homogéneo");
        api.MapGet("/batches/{id:long}", GetSubmission).WithSummary("Recuperar lote y resultados por CDC");
        api.MapPost("/events/cancellation", (CancellationInput e, HttpContext c, Settings s, TimeProvider t, CancellationToken ct) =>
            Queue(c, s, t, "Cancelacion", e, [], ct)).WithSummary("Encolar cancelación de un DTE autorizado");
        api.MapPost("/events/invalidation", (InvalidationInput e, HttpContext c, Settings s, TimeProvider t, CancellationToken ct) =>
            Queue(c, s, t, "Inutilizacion", e, [], ct)).WithSummary("Encolar inutilización de numeración");
        api.MapGet("/events/{id:long}", GetSubmission).WithSummary("Recuperar estado y protocolo de un evento");
        api.MapGet("/usage", Usage).WithSummary("Consultar contadores de uso del cliente");
    }

    private static Access Current(HttpContext context) => (Access)context.Items[typeof(Access)]!;
    private static Store? Database(HttpContext context) => context.RequestServices.GetService<Store>();

    internal static IResult Problem(int status, string title, SifenValidationResult? validation = null) =>
        Results.Problem(statusCode: status, title: title, extensions: validation is null ? null :
            new Dictionary<string, object?> { ["validacion"] = validation });

    private static IResult Unavailable() => Problem(503, "Persistencia o transmisión sin habilitar para esta operación.");
    private static IResult Duplicate() => Problem(409, "La clave, el CDC o la numeración ya se registraron.");
    private static IResult Missing() => Problem(404, "Registro no encontrado.");

    private static void RequireIssuer(Factura f, Taxpayer t)
    {
        if (f?.Emisor?.Ruc != t.Ruc || f.Emisor.Dv != t.Dv)
            throw new UnauthorizedAccessException();
        if (f.Perfil != t.Perfil)
            throw new FormatException("El perfil XML de la solicitud no coincide con el del contribuyente.");
    }

    private static async Task<IResult> Generate(Factura input, HttpContext context, TimeProvider time, CancellationToken ct)
    {
        var access = Current(context);
        try
        {
            RequireIssuer(input, access.Taxpayer);
            var generated = Invoice.Generate(input);
            await Count(context, access, "Generar", time.GetUtcNow(), ct);
            return Results.Ok(generated);
        }
        catch (Exception e) when (InputError(e)) { return BadInput(e); }
    }

    private static async Task<IResult> Sign(Factura input, HttpContext context, TimeProvider time, CancellationToken ct)
    {
        var access = Current(context);
        if (access.Taxpayer.Pfx is null || access.Taxpayer.Csc is null) return Unavailable();
        try
        {
            RequireIssuer(input, access.Taxpayer);
            var signed = access.Taxpayer.Sign(Invoice.Generate(input), time.GetUtcNow());
            await Count(context, access, "Firmar", time.GetUtcNow(), ct);
            return Results.Ok(signed);
        }
        catch (Exception e) when (InputError(e)) { return BadInput(e); }
        catch (Exception e) when (e is IOException or CryptographicException or InvalidOperationException)
        { return Problem(503, "El certificado o CSC configurados no están disponibles para firmar."); }
    }

    private static async Task<IResult> Validate(XmlInput input, HttpContext context, TimeProvider time, CancellationToken ct)
    {
        if (input.Xml is not { Length: > 0 and <= 10_000_000 }) return Problem(422, "Proporcione el XML en Base64, hasta 10 MB.");
        var access = Current(context);
        var result = SifenDocumentValidator.Validate(input.Xml);
        if (result.Document is { } d && !Owns(d, access)) return Problem(403, "El contribuyente seleccionado no figura en el documento.");
        await Count(context, access, "Validar", time.GetUtcNow(), ct);
        return result.CanImport || result.IsValidDraft ? Results.Ok(result) : Problem(422, "El XML no supera los controles locales.", result);
    }

    private static bool Owns(SifenParsedDocument d, Access a) => d.Issuer.Ruc == a.Ruc || d.Receiver.Ruc == a.Ruc;

    private static async Task<IResult> Import(XmlInput input, HttpContext context, TimeProvider time, CancellationToken ct)
    {
        if (Database(context) is not { } store) return Unavailable();
        if (input.Xml is not { Length: > 0 and <= 10_000_000 }) return Problem(422, "Proporcione el XML en Base64, hasta 10 MB.");
        var access = Current(context);
        var validation = SifenDocumentValidator.Validate(input.Xml);
        if (validation.Document is { } parsed && !Owns(parsed, access))
            return Problem(403, "El contribuyente seleccionado no figura en el documento.");
        if (!validation.CanImport) return Problem(422, "El XML firmado no supera los controles de importación.", validation);
        var cdc = validation.Document!.Cdc;
        var previous = await store.Documents.FindAsync(access.DocumentKey(cdc), ct);
        if (previous is not null) return Existing();
        var doc = new StoredDocument { Client = access.Client, Taxpayer = access.Ruc, Environment = access.Environment,
            Cdc = cdc, State = "Importado", OriginalXml = input.Xml };
        store.Documents.Add(doc);
        store.Record(access.Client, access.Ruc, "Importar", time.GetUtcNow());
        try { await store.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (Unique(e))
        {
            store.ChangeTracker.Clear();
            previous = await store.Documents.FindAsync(access.DocumentKey(cdc), ct);
            return Existing();
        }
        return Results.Created($"/v1/documents/{cdc}", DocumentView(doc));

        IResult Existing() => previous?.OriginalXml is { } bytes && bytes.AsSpan().SequenceEqual(input.Xml)
            ? Results.Ok(DocumentView(previous)) : Duplicate();
    }

    private static async Task<IResult> Queue(HttpContext context, Settings settings, TimeProvider time, string kind,
        object input, IReadOnlyList<Factura>? invoices, CancellationToken ct)
    {
        var access = Current(context);
        if (Database(context) is not { } store) return Unavailable();
        var keys = context.Request.Headers["Idempotency-Key"];
        var key = keys.ToString();
        if (keys.Count != 1 || key.Length is < 8 or > 128 ||
            !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return Problem(400, "Idempotency-Key debe tener de 8 a 128 caracteres alfanuméricos ASCII, puntos, guiones o subrayados.");
        var hash = Store.Digest(JsonSerializer.SerializeToUtf8Bytes(input));
        var previous = await FindRequest(store, access, key, ct);
        if (previous is not null) return await Replay(store, previous, hash, kind, ct);
        if (!settings.CanTransmit(access.Taxpayer) ||
            (kind is "Emision" or "Lote") && (access.Taxpayer.Csc is null || access.Taxpayer.CscId is null)) return Unavailable();

        var now = time.GetUtcNow();
        var row = new Submission
        {
            Client = access.Client, Taxpayer = access.Ruc, Environment = access.Taxpayer.Ambiente,
            Kind = kind, Key = key, Hash = hash, NextAt = now, TargetCdc = (input as CancellationInput)?.Cdc
        };
        try
        {
            if (invoices is null || invoices.Count > 50 || kind == "Lote" && invoices.Count == 0 ||
                invoices.Any(x => x is null) || invoices.Select(x => x.Tipo).Distinct().Count() > 1)
                throw new FormatException("El lote debe contener de 1 a 50 documentos del mismo tipo.");
            var signed = invoices.Select(f =>
            {
                RequireIssuer(f, access.Taxpayer);
                return access.Taxpayer.Sign(Invoice.Generate(f), now);
            }).ToArray();
            await using var transaction = await store.Database.BeginTransactionAsync(ct);
            store.Submissions.Add(row);
            await store.SaveChangesAsync(ct);
            if (kind == "Lote") _ = SifenGateway.Batch(row.Id, signed.Select(x => x.Xml));
            if (input is CancellationInput cancel)
            {
                if (!SifenDocumentValidator.IsValidCdc(cancel.Cdc)) throw new FormatException("CDC no válido.");
                var doc = await store.Documents.FindAsync(access.DocumentKey(cancel.Cdc), ct);
                if (doc?.State != "Autorizado" || doc.SubmissionId is null) return Missing();
                row.Payload = SignEvent(access.Taxpayer, row.Id, now, SifenGateway.Field("rGeVeCan", new[]
                {
                    SifenGateway.Field("Id", cancel.Cdc), SifenGateway.Field("mOtEve", Reason(cancel.Motivo))
                }));
            }
            if (input is InvalidationInput invalid)
            {
                var from = Number(invalid.Desde, 7);
                var to = Number(invalid.Hasta, 7);
                _ = Number(invalid.Timbrado, 8);
                _ = Number(invalid.Establecimiento, 3);
                _ = Number(invalid.PuntoExpedicion, 3);
                if (from == 0 || to < from || to - from >= 1000 || !Enum.IsDefined(invalid.Tipo))
                    throw new FormatException("Rango de inutilización inválido o superior a 1000 números.");
                foreach (var value in Enumerable.Range(from, to - from + 1))
                    Reserve(store, row, invalid.Tipo, invalid.Timbrado, invalid.Establecimiento, invalid.PuntoExpedicion,
                        value.ToString("0000000", CultureInfo.InvariantCulture));
                row.Payload = SignEvent(access.Taxpayer, row.Id, now, SifenGateway.Field("rGeVeInu", new[]
                {
                    SifenGateway.Field("dNumTim", invalid.Timbrado), SifenGateway.Field("dEst", invalid.Establecimiento),
                    SifenGateway.Field("dPunExp", invalid.PuntoExpedicion), SifenGateway.Field("dNumIn", invalid.Desde),
                    SifenGateway.Field("dNumFin", invalid.Hasta), SifenGateway.Field("iTiDE", (int)invalid.Tipo),
                    SifenGateway.Field("mOtEve", Reason(invalid.Motivo))
                }));
            }
            foreach (var pair in invoices.Zip(signed))
            {
                var (f, doc) = pair;
                Reserve(store, row, f.Tipo, f.Timbrado, f.Establecimiento, f.PuntoExpedicion, f.Numero);
                store.Documents.Add(new StoredDocument { Client = row.Client, Taxpayer = row.Taxpayer,
                    Environment = row.Environment, Cdc = doc.Cdc,
                    State = "FirmadoEnCola", Xml = doc.Xml, SubmissionId = row.Id });
            }
            store.Record(row.Client, row.Taxpayer, kind, now);
            await store.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Accepted(row, signed.Select(d => d.Cdc).ToArray());
        }
        catch (DbUpdateException e) when (Unique(e))
        {
            store.ChangeTracker.Clear();
            previous = await FindRequest(store, access, key, ct);
            return previous is null ? Duplicate() : await Replay(store, previous, hash, kind, ct);
        }
        catch (Exception e) when (InputError(e)) { return BadInput(e); }
        catch (Exception e) when (e is IOException or CryptographicException)
        { return Problem(503, "El certificado configurado no está disponible."); }
    }

    private static bool Unique(DbUpdateException e) => e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    private static bool InputError(Exception e) => e is FormatException or OverflowException or XmlException or UnauthorizedAccessException or ArgumentException;
    private static IResult BadInput(Exception e) => e switch
    {
        DocumentoInvalidoException invalid => Problem(422, invalid.Message, invalid.Validation),
        UnauthorizedAccessException => Problem(403, "El emisor debe coincidir con el contribuyente seleccionado."),
        FormatException => Problem(422, e.Message),
        _ => Problem(422, "Valores, precisión o caracteres no admitidos.")
    };

    private static string Reason(string? reason) => reason?.Trim() is { Length: >= 5 and <= 500 } value ? value :
        throw new FormatException("El motivo debe tener entre 5 y 500 caracteres.");
    private static int Number(string? value, int width) => value?.Length == width && value.All(char.IsAsciiDigit) ?
        int.Parse(value, CultureInfo.InvariantCulture) : throw new FormatException("El formato de numeración es incorrecto.");

    private static string SignEvent(Taxpayer taxpayer, long id, DateTimeOffset now, XElement data)
    {
        if (id > 9_999_999_999) throw new FormatException("Se agotaron los identificadores de evento.");
        using var certificate = taxpayer.Certificate();
        return XmlSigning.SignEvent(data, id, certificate, now).ToString(SaveOptions.DisableFormatting);
    }

    private static void Reserve(Store store, Submission row, TipoDocumento kind, string timbrado,
        string establishment, string point, string number)
    {
        var key = $"{(int)kind}/{timbrado}/{establishment}/{point}/{number}";
        if (store.Numbers.Local.Any(x => x.Environment == row.Environment && x.Taxpayer == row.Taxpayer && x.Number == key))
            throw new FormatException("La numeración se repite dentro de la solicitud.");
        store.Numbers.Add(new NumberReservation { Environment = row.Environment, Taxpayer = row.Taxpayer, Number = key });
    }

    private static Task<Submission?> FindRequest(Store store, Access access, string key, CancellationToken ct) =>
        store.Submissions.AsNoTracking().SingleOrDefaultAsync(x => x.Client == access.Client && x.Taxpayer == access.Ruc &&
            x.Environment == access.Environment && x.Key == key, ct);

    private static async Task<IResult> Replay(Store db, Submission existing, string hash, string kind, CancellationToken ct)
    {
        if (existing.Hash != hash || existing.Kind != kind) return Duplicate();
        var cdcs = await db.Documents.AsNoTracking().Where(x => x.SubmissionId == existing.Id && x.Client == existing.Client &&
            x.Taxpayer == existing.Taxpayer && x.Environment == existing.Environment).OrderBy(x => x.Cdc)
            .Select(x => x.Cdc).ToArrayAsync(ct);
        return Accepted(existing, cdcs);
    }

    private static IResult Accepted(Submission row, string[] cdcs) =>
        Results.Accepted($"/v1/{(row.Kind is "Cancelacion" or "Inutilizacion" ? "events" : "batches")}/{row.Id}",
            new { id = row.Id, estado = row.State, cdcs, protocolo = row.Protocol });

    private static object DocumentView(StoredDocument doc) => new
    {
        cdc = doc.Cdc, estado = doc.State, xml = doc.Xml, xmlOriginal = doc.OriginalXml,
        protocolo = doc.Protocol, codigoSifen = doc.ResponseCode, tramiteId = doc.SubmissionId,
        estadoEvento = doc.EventState
    };

    private static async Task<IResult> GetDocument(string cdc, bool? consultarSifen, HttpContext context,
        Settings settings, ISifenGateway gateway, TimeProvider time, CancellationToken ct)
    {
        if (Database(context) is not { } db) return Unavailable();
        var access = Current(context);
        var doc = await db.Documents.FindAsync(access.DocumentKey(cdc), ct);
        if (doc is null) return Missing();
        if (consultarSifen != true) return Results.Ok(DocumentView(doc));
        if (!settings.CanTransmit(access.Taxpayer)) return Unavailable();
        try
        {
            var response = await gateway.Send(access.Taxpayer, SifenGateway.DocumentStatus,
                SifenGateway.Request("rEnviConsDe", await db.NextControl(ct), SifenGateway.Field("dCDC", cdc)),
                "rResEnviConsDe", ct);
            await Count(context, access, "ConsultarCdc", time.GetUtcNow(), ct);
            return Results.Ok(new { local = DocumentView(doc), consultaSifen = new
            {
                codigo = SifenGateway.Value(response.Payload, "dCodRes"),
                mensaje = SifenGateway.Value(response.Payload, "dMsgRes"),
                respuestaXml = response.Original
            } });
        }
        catch (Exception e) when (QueryFailure(e, ct))
        { return Problem(502, "SIFEN no devolvió una respuesta de consulta utilizable."); }
    }

    private static async Task<IResult> GetSubmission(long id, HttpContext context, CancellationToken ct)
    {
        if (Database(context) is not { } db) return Unavailable();
        var access = Current(context);
        var row = await db.Submissions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.Client == access.Client && x.Taxpayer == access.Ruc &&
                x.Environment == access.Environment, ct);
        var events = context.Request.Path.StartsWithSegments("/v1/events");
        if (row is null || events != (row.Kind is "Cancelacion" or "Inutilizacion")) return Missing();
        var docs = await db.Documents.AsNoTracking().Where(x => x.SubmissionId == id &&
            x.Client == access.Client && x.Taxpayer == access.Ruc && x.Environment == access.Environment)
            .Select(x => new { cdc = x.Cdc, estado = x.State, protocolo = x.Protocol, codigoSifen = x.ResponseCode }).ToArrayAsync(ct);
        return Results.Ok(new { id, tipo = row.Kind, estado = row.State, protocolo = row.Protocol,
            codigoSifen = row.ResponseCode, documentos = docs, cdc = row.TargetCdc });
    }

    private static async Task<IResult> GetTaxpayer(string ruc, HttpContext context, Settings settings, ISifenGateway gateway,
        TimeProvider time, CancellationToken ct)
    {
        var access = Current(context);
        if (ruc.Length < 5 || !RucIdentifier.HasRucFormat(ruc)) return Problem(422, "Informe el RUC sin DV, de 5 a 8 caracteres.");
        if (Database(context) is not { } db || !settings.CanTransmit(access.Taxpayer)) return Unavailable();
        try
        {
            var response = await gateway.Send(access.Taxpayer, SifenGateway.TaxpayerStatus,
                SifenGateway.Request("rEnviConsRUC", await db.NextControl(ct), SifenGateway.Field("dRUCCons", ruc)),
                "rResEnviConsRUC", ct);
            var content = response.Payload.Element(SifenGateway.N + "xContRUC");
            await Count(context, access, "ConsultarRuc", time.GetUtcNow(), ct);
            return Results.Ok(new { ruc, codigoSifen = SifenGateway.Value(response.Payload, "dCodRes"),
                mensaje = SifenGateway.Value(response.Payload, "dMsgRes"), datos = content?.ToString(SaveOptions.DisableFormatting) });
        }
        catch (Exception e) when (QueryFailure(e, ct))
        { return Problem(502, "SIFEN no devolvió una respuesta de consulta utilizable."); }
    }

    private static bool QueryFailure(Exception e, CancellationToken ct) =>
        e is HttpRequestException or IOException or XmlException or CryptographicException or InvalidOperationException ||
        e is OperationCanceledException && !ct.IsCancellationRequested;

    private static async Task Count(HttpContext c, Access a, string action, DateTimeOffset now, CancellationToken ct)
    {
        if (Database(c) is not { } db) return;
        db.Record(a.Client, a.Ruc, action, now);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<IResult> Usage(HttpContext context, CancellationToken ct)
    {
        if (Database(context) is not { } db) return Unavailable();
        var access = Current(context);
        return Results.Ok(await db.Audit.AsNoTracking().Where(x => x.Client == access.Client)
            .GroupBy(x => x.Action).Select(g => new { operacion = g.Key, cantidad = g.LongCount() }).ToArrayAsync(ct));
    }
}
