using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;

namespace SifenAPI.Web;

internal sealed class DispatchWorker(IServiceScopeFactory scopes, Settings settings, TimeProvider time,
    ILogger<DispatchWorker> logger) : BackgroundService
{
    private static readonly TimeSpan ConsultationInterval = TimeSpan.FromMinutes(10);
    private const int MaxQueries = 12;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await RunOne(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                logger.LogError("El procesador de SIFEN no pudo finalizar su ciclo ({Tipo}).", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), time, stoppingToken);
        }
    }

    internal async Task<bool> RunOne(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Store>();
        var gateway = scope.ServiceProvider.GetRequiredService<ISifenGateway>();
        var now = time.GetUtcNow();
        var candidate = await db.Submissions.AsNoTracking()
            .Where(x => x.NextAt <= now && (x.State == "EnCola" || x.State == "Enviando" ||
                x.State == "Recibido" || x.State == "Incierto" && x.Queries < MaxQueries &&
                (x.Kind == "Emision" || x.Kind == "Lote")))
            .OrderBy(x => x.NextAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
        if (candidate is null) return false;

        var taxpayer = settings.Find(candidate.Client, candidate.Taxpayer);
        var claim = db.Submissions.Where(x => x.Id == candidate.Id && x.State == candidate.State && x.NextAt == candidate.NextAt);
        if (taxpayer is null || taxpayer.Ambiente != candidate.Environment || !settings.CanTransmit(taxpayer))
        {
            await claim.ExecuteUpdateAsync(x => x.SetProperty(row => row.NextAt, now + ConsultationInterval), ct);
            return true;
        }
        var send = candidate.State == "EnCola";
        var recover = candidate.State == "Enviando";
        var state = send ? "Enviando" : recover ? "Incierto" : candidate.State;
        var lease = send || recover ? now + ConsultationInterval : now.AddHours(1);
        if (await claim.ExecuteUpdateAsync(x => x.SetProperty(row => row.State, state)
            .SetProperty(row => row.NextAt, lease), ct) == 0) return true;

        var job = await db.Submissions.SingleAsync(x => x.Id == candidate.Id, ct);
        var documents = await db.Documents.Where(x => x.SubmissionId == job.Id && x.Client == job.Client &&
            x.Taxpayer == job.Taxpayer && x.Environment == job.Environment).OrderBy(x => x.Cdc).ToArrayAsync(ct);
        try
        {
            if (send) await Send(db, gateway, taxpayer, job, documents, ct);
            else if (!recover) await Consult(db, gateway, taxpayer, job, documents, ct);
            else MarkUnknown(job, documents);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or CryptographicException or InvalidOperationException
            or XmlException or FormatException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("SIFEN no devolvió un resultado utilizable en el trámite {Id} ({Tipo}).", job.Id, e.GetType().Name);
            if (send || job.State != "Recibido") MarkUnknown(job, documents);
        }
        if (job.Queries >= MaxQueries && job.State == "Recibido") MarkUnknown(job, documents);
        job.NextAt = time.GetUtcNow() + ConsultationInterval;
        db.Record(job.Client, job.Taxpayer, send ? "IntentoEnvioSifen" : recover ? "RecuperarEnvio" : "ConsultarEstadoSifen", time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static async Task Send(Store db, ISifenGateway gateway, Taxpayer taxpayer, Submission job,
        StoredDocument[] documents, CancellationToken ct)
    {
        if (job.Kind == "Emision")
        {
            var document = documents.Single();
            var response = await gateway.Send(taxpayer, SifenGateway.Receive,
                SifenGateway.Request("rEnviDe", job.Id, SifenGateway.Field("xDE",
                    XElement.Parse(document.Xml!, LoadOptions.PreserveWhitespace))), "rRetEnviDe", ct);
            job.SubmissionResponse = response.Original;
            var result = SifenGateway.Outcome(response.Payload.Element(SifenGateway.N + "rProtDe"), document.Cdc, "0260");
            (job.State, job.Protocol, job.ResponseCode) = result;
            Apply(document, result);
        }
        else if (job.Kind == "Lote")
        {
            var response = await gateway.Send(taxpayer, SifenGateway.Batches, SifenGateway.Batch(job.Id,
                documents.Select(d => d.Xml!)), "rResEnviLoteDe", ct);
            job.SubmissionResponse = response.Original;
            job.ResponseCode = SifenGateway.Value(response.Payload, "dCodRes");
            var protocol = SifenGateway.Value(response.Payload, "dProtConsLote");
            if (job.ResponseCode == "0300" && SifenGateway.Protocol(protocol))
            {
                job.Protocol = protocol;
                job.State = "Recibido";
                foreach (var doc in documents) doc.State = "Recibido";
            }
            else if (job.ResponseCode is "0301" or "0270")
            {
                job.State = "Rechazado";
                foreach (var doc in documents) Apply(doc, (job.State, null, job.ResponseCode));
            }
            else MarkUnknown(job, documents);
        }
        else
        {
            var group = SifenGateway.Field("gGroupGesEve", XElement.Parse(job.Payload!, LoadOptions.PreserveWhitespace));
            var response = await gateway.Send(taxpayer, SifenGateway.Events,
                SifenGateway.Request("rEnviEventoDe", job.Id, SifenGateway.Field("dEvReg", group)),
                "rRetEnviEventoDe", ct);
            job.SubmissionResponse = response.Original;
            (job.State, job.Protocol, job.ResponseCode) = SifenGateway.Outcome(
                response.Payload.Element(SifenGateway.N + "gResProcEVe"), job.Id.ToString(CultureInfo.InvariantCulture), "0600");
            if (job is { Kind: "Cancelacion", State: "Autorizado", TargetCdc: { } cdc } &&
                await db.Documents.FindAsync([job.Client, job.Taxpayer, job.Environment, cdc], ct) is { } doc)
                doc.EventState = "Cancelado";
        }
    }

    private static async Task Consult(Store db, ISifenGateway gateway, Taxpayer taxpayer, Submission job,
        StoredDocument[] docs, CancellationToken ct)
    {
        job.Queries++;
        if (job.State == "Recibido" && job.Protocol is { } protocol)
        {
            var response = await gateway.Send(taxpayer, SifenGateway.BatchStatus,
                SifenGateway.Request("rEnviConsLoteDe", await db.NextControl(ct), SifenGateway.Field("dProtConsLote", protocol)),
                "rResEnviConsLoteDe", ct);
            job.ConsultationResponse = response.Original;
            job.ResponseCode = SifenGateway.Value(response.Payload, "dCodResLot");
            if (job.ResponseCode == "0361") return;
            if (job.ResponseCode == "0362")
            {
                var entries = response.Payload.Elements(SifenGateway.N + "gResProcLote").ToLookup(e => SifenGateway.Value(e, "id"));
                foreach (var document in docs)
                {
                    var matching = entries[document.Cdc].ToArray();
                    if (matching.Length == 1) Apply(document, SifenGateway.Outcome(matching[0], document.Cdc, "0260"));
                }
                Complete(job, docs);
                return;
            }
            MarkUnknown(job, docs);
            return;
        }
        foreach (var doc in docs.Where(Unresolved))
        {
            var response = await gateway.Send(taxpayer, SifenGateway.DocumentStatus,
                SifenGateway.Request("rEnviConsDe", await db.NextControl(ct), SifenGateway.Field("dCDC", doc.Cdc)),
                "rResEnviConsDe", ct);
            job.ConsultationResponse = response.Original;
            var code = SifenGateway.Value(response.Payload, "dCodRes");
            var content = response.Payload.Element(SifenGateway.N + "xContenDE");
            var container = content?.Element(SifenGateway.N + "rContDe") ?? content;
            var remoteCdc = (string?)container?.Element(SifenGateway.N + "rDE")?.Element(SifenGateway.N + "DE")?.Attribute("Id");
            var authorization = SifenGateway.Value(container, "dProtAut");
            if (code == "0422" && remoteCdc == doc.Cdc && SifenGateway.Protocol(authorization))
                Apply(doc, ("Autorizado", authorization, code));
            else doc.ResponseCode = code;
        }
        Complete(job, docs);
    }

    private static bool Unresolved(StoredDocument doc) => doc.State is not ("Autorizado" or "Rechazado");

    private static void MarkUnknown(Submission job, IEnumerable<StoredDocument> docs)
    {
        job.State = "Incierto";
        foreach (var doc in docs.Where(Unresolved)) doc.State = "Incierto";
    }

    private static void Complete(Submission job, StoredDocument[] docs)
    {
        if (docs.Any(Unresolved))
        {
            MarkUnknown(job, docs);
            return;
        }
        if (job.Kind == "Emision")
        {
            var document = docs.Single();
            (job.State, job.Protocol, job.ResponseCode) = (document.State, document.Protocol, document.ResponseCode);
        }
        else job.State = "Procesado";
    }

    private static void Apply(StoredDocument document, (string State, string? Protocol, string? Code) result) =>
        (document.State, document.Protocol, document.ResponseCode) = result;
}
