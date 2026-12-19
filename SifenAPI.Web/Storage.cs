using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using SifenAPI.Core;

namespace SifenAPI.Web;

internal sealed class Settings
{
    public bool Transmitir { get; init; }
    public bool PermitirProduccion { get; init; }
    public bool CrearBase { get; init; }
    public Cliente[] Clientes { get; init; } = [];

    public Taxpayer? Find(string client, string ruc) => Clientes.SingleOrDefault(x => x.Id == client)?
        .Contribuyentes.SingleOrDefault(x => x.Ruc == ruc);

    public bool CanTransmit(Taxpayer taxpayer) => Transmitir && taxpayer.Transmitir &&
        (!taxpayer.Production || PermitirProduccion) && !string.IsNullOrWhiteSpace(taxpayer.Pfx);

    public void Validate()
    {
        if (Clientes.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 100 ||
                c.ApiKeySha256.Length != 64 || !c.ApiKeySha256.All(Uri.IsHexDigit) ||
                c.Contribuyentes.Any(t => t.Dv.Length != 1 || !RucIdentifier.IsValid(t.Ruc, t.Dv[0]) ||
                    t.Ambiente is not ("Pruebas" or "Produccion") || !Enum.IsDefined(t.Perfil)) ||
                c.Contribuyentes.Select(t => t.Ruc).Distinct().Count() != c.Contribuyentes.Length) ||
            Clientes.Select(c => c.Id).Distinct().Count() != Clientes.Length ||
            Clientes.Select(c => c.ApiKeySha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Clientes.Length)
            throw new InvalidOperationException("Configuración inválida de clientes, API Keys o contribuyentes.");
    }
}

internal sealed class Cliente
{
    public string Id { get; init; } = "";
    public string ApiKeySha256 { get; init; } = "";
    public Taxpayer[] Contribuyentes { get; init; } = [];
}

internal sealed class Taxpayer
{
    public string Ruc { get; init; } = "";
    public string Dv { get; init; } = "";
    public string Ambiente { get; init; } = "Pruebas";
    public PerfilXml Perfil { get; init; }
    public bool Transmitir { get; init; }
    public string? Pfx { get; init; }
    public string? PfxPassword { get; init; }
    public string? CscId { get; init; }
    public string? Csc { get; init; }
    public bool Production => Ambiente == "Produccion";

    public X509Certificate2 Certificate()
    {
        if (string.IsNullOrWhiteSpace(Pfx)) throw new InvalidOperationException("Certificado del contribuyente sin configurar.");
        return XmlSigning.LoadPfx(Pfx, PfxPassword);
    }

    public DocumentoGenerado Sign(DocumentoGenerado draft, DateTimeOffset now)
    {
        if (CscId is null || Csc is null) throw new InvalidOperationException("CSC del contribuyente sin configurar.");
        using var certificate = Certificate();
        return XmlSigning.Sign(draft, certificate, CscId, Csc, Production, now);
    }
}

internal sealed class StoredDocument
{
    public required string Client { get; init; }
    public required string Taxpayer { get; init; }
    public required string Environment { get; init; }
    public required string Cdc { get; init; }
    public required string State { get; set; }
    public string? Xml { get; init; }
    public byte[]? OriginalXml { get; init; }
    public string? Protocol { get; set; }
    public string? ResponseCode { get; set; }
    public long? SubmissionId { get; init; }
    public string? EventState { get; set; }
}

internal sealed class Submission
{
    public long Id { get; private set; }
    public required string Client { get; init; }
    public required string Taxpayer { get; init; }
    public required string Environment { get; init; }
    public required string Kind { get; init; }
    public required string Key { get; init; }
    public required string Hash { get; init; }
    public required DateTimeOffset NextAt { get; set; }
    public string State { get; set; } = "EnCola";
    public string? TargetCdc { get; init; }
    public string? Payload { get; set; }
    public string? Protocol { get; set; }
    public string? ResponseCode { get; set; }
    public string? SubmissionResponse { get; set; }
    public string? ConsultationResponse { get; set; }
    public int Queries { get; set; }
}

internal sealed class NumberReservation
{
    public required string Environment { get; init; }
    public required string Taxpayer { get; init; }
    public required string Number { get; init; }
}

internal sealed class Audit
{
    public long Id { get; private set; }
    public required DateTimeOffset At { get; init; }
    public required string Client { get; init; }
    public required string Taxpayer { get; init; }
    public required string Action { get; init; }
}

internal sealed class Store(DbContextOptions<Store> options) : DbContext(options)
{
    public DbSet<StoredDocument> Documents => Set<StoredDocument>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<NumberReservation> Numbers => Set<NumberReservation>();
    public DbSet<Audit> Audit => Set<Audit>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<StoredDocument>().HasKey(x => new { x.Client, x.Taxpayer, x.Environment, x.Cdc });
        model.Entity<StoredDocument>().HasIndex(x => x.SubmissionId);
        model.Entity<Submission>().HasIndex(x => new { x.Client, x.Taxpayer, x.Environment, x.Key }).IsUnique();
        model.Entity<Submission>().HasIndex(x => new { x.State, x.NextAt });
        model.Entity<Submission>().HasIndex(x => new { x.Environment, x.TargetCdc, x.Kind }).IsUnique();
        model.Entity<NumberReservation>().HasKey(x => new { x.Environment, x.Taxpayer, x.Number });
        model.Entity<Audit>().HasIndex(x => new { x.Client, x.Action });
        model.HasSequence<long>("ControlesSifen", schema: "public").StartsAt(1).HasMax(999_999_999_999_999);
        model.Entity<Submission>().Property(x => x.Id).HasDefaultValueSql("nextval('public.\"ControlesSifen\"')");
    }

    public Task<long> NextControl(CancellationToken ct) => Database
        .SqlQueryRaw<long>("SELECT nextval('public.\"ControlesSifen\"') AS \"Value\"").SingleAsync(ct);

    public void Record(string client, string taxpayer, string action, DateTimeOffset now) =>
        Audit.Add(new Audit { Client = client, Taxpayer = taxpayer, Action = action, At = now });

    public static string Digest(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
}
