using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SifenAPI.Core;

namespace SifenAPI.Tests;

public sealed class InvoiceTests
{
    internal static Factura Example => JsonSerializer.Deserialize<Factura>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "factura.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    internal static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Certificado efímero de prueba", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void TributaCdcAndNt010DraftProfiles()
    {
        var draft = Invoice.Generate(Example);
        Assert.Equal("01800000005001001000000122026121310000000016", draft.Cdc);
        Assert.Equal(SifenCheckState.Valid, draft.Validacion.ProfileSchema!.State);
        Assert.Equal(SifenCheckState.Invalid, draft.Validacion.Schema.State);
        Assert.Equal(SifenCheckState.Missing, draft.Validacion.Signature.State);
        Assert.Equal(110m, draft.Validacion.Document!.Totals.Total);
        Assert.DoesNotContain("dSisFact", draft.Xml);
        Assert.False(draft.Validacion.CanImport);
        Assert.Equal(SifenCheckState.Invalid, SifenDocumentValidator.Validate(
            Encoding.UTF8.GetBytes(draft.Xml), PerfilXml.PaqueteXsd).ProfileSchema!.State);
    }

    [Theory]
    [InlineData(PerfilXml.Nt010, SifenCheckState.Invalid)]
    [InlineData(PerfilXml.PaqueteXsd, SifenCheckState.Valid)]
    public void SignedInvoiceHasVerifiableSignatureAndQr(PerfilXml profile, SifenCheckState official)
    {
        using var cert = Certificate();
        var draft = Invoice.Generate(Example with { Perfil = profile });
        var signed = XmlSigning.Sign(draft, cert, "1", new string('S', 32), false, DateTimeOffset.UtcNow);
        Assert.True(signed.Validacion.CanImport, string.Join(Environment.NewLine, signed.Validacion.Issues));
        Assert.Equal(official, signed.Validacion.Schema.State);
        Assert.Equal(SifenCheckState.NotConfirmed, signed.Validacion.ExternalStatus.State);
        Assert.Contains("https://ekuatia.set.gov.py/consultas-test/qr?", signed.Xml);
        Assert.Contains("IdCSC=0001", signed.Xml);
        var changed = signed.Xml.Replace("Artículo sintético", "Artículo cambiado");
        Assert.Equal(SifenCheckState.Invalid, SifenDocumentValidator.Validate(Encoding.UTF8.GetBytes(changed)).Signature.State);
    }

    [Fact]
    public void GeneratesPartialExemptAndExoneratedTotalsSeparately()
    {
        var example = Example;
        var item = example.Items[0];
        var mixed = Invoice.Generate(example with
        {
            Items = [
                item with { PrecioUnitario = 105, AfectacionIva = 4, ProporcionIva = 50 },
                item with { Codigo = "B", PrecioUnitario = 21, TasaIva = 5 },
                item with { Codigo = "C", PrecioUnitario = 45, AfectacionIva = 3, TasaIva = 0, ProporcionIva = 0 },
                item with { Codigo = "D", PrecioUnitario = 55, AfectacionIva = 2, TasaIva = 0, ProporcionIva = 0 }]
        });
        var t = mixed.Validacion.Document!.Totals;
        Assert.Equal(226m, t.Total);
        Assert.Equal(95m, t.Exempt);
        Assert.Equal(55m, t.Exonerated);
        Assert.Equal(55m, t.Gross10);
        Assert.Equal(21m, t.Gross5);
        Assert.Equal(6m, t.VatTotal);
    }

    [Fact]
    public void AppliesAdvancesDiscountsAndCurrencyConversions()
    {
        var example = Example;
        var reductions = Invoice.Generate(example with
        {
            Items = [example.Items[0] with { PrecioUnitario = 150, DescuentoUnitario = 10, AnticipoUnitario = 10, AnticipoGlobalUnitario = 5 }],
            DescuentoGlobalPct = 10
        });
        Assert.Equal(110m, reductions.Validacion.Document!.Totals.Total);
        Assert.Equal(15m, reductions.Validacion.Document.Totals.GlobalDiscount);
        Assert.Equal(15m, reductions.Validacion.Document.Totals.Advances);
        Assert.Equal(6.66666667m, Assert.Single(reductions.Validacion.Document.Items).DiscountPercent);

        var global = Invoice.Generate(example with { Moneda = "USD", CambioGlobal = 7000 });
        Assert.Equal(770000m, global.Validacion.Document!.Totals.TotalGuaranies);
        var byItem = Invoice.Generate(example with
        {
            Moneda = "USD",
            Items = [example.Items[0] with { PrecioUnitario = 1.1m, Cambio = 7000 },
                example.Items[0] with { Codigo = "B", PrecioUnitario = 2.2m, Cambio = 7100 }]
        });
        Assert.Equal(23320m, byItem.Validacion.Document!.Totals.TotalGuaranies);
        Assert.Contains("<cMoneTiPag>PYG</cMoneTiPag>", byItem.Xml);
        Assert.Contains("<dMonTiPag>23320</dMonTiPag>", byItem.Xml);
    }

    [Fact]
    public void RoundingAndInvalidFiscalInput()
    {
        var example = Example;
        var rounded = Invoice.Generate(example with { Items = [example.Items[0] with { PrecioUnitario = 121 }], Redondeo = 21 });
        Assert.Equal(100m, rounded.Validacion.Document!.Totals.Total);
        Assert.Equal(9.09090909m, rounded.Validacion.Document.Totals.VatTotal);
        Assert.Throws<FormatException>(() => Invoice.Generate(example with { Redondeo = 12 }));
        Assert.Throws<FormatException>(() => Invoice.Generate(example with { Emisor = example.Emisor with { Dv = "0" } }));
        Assert.Equal(SifenCheckState.Invalid, SifenDocumentValidator.Validate(
            Encoding.UTF8.GetBytes("<!DOCTYPE rDE [<!ENTITY x SYSTEM 'file:///not-read'>]><rDE>&x;</rDE>")).Parsing.State);
    }

    [Theory]
    [InlineData(TipoDocumento.NotaCredito)]
    [InlineData(TipoDocumento.NotaDebito)]
    public void NotesPreserveTheirReference(TipoDocumento kind)
    {
        var example = Example;
        var referenced = Invoice.Generate(example).Cdc;
        var note = Invoice.Generate(example with { Tipo = kind, CdcAsociado = referenced, MotivoNota = 1 });
        Assert.Equal(kind, note.Validacion.Document!.Kind);
        Assert.Equal(referenced, Assert.Single(note.Validacion.Document.AssociatedDocuments).Cdc);
    }
}
