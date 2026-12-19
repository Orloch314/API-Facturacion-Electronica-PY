using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace SifenAPI.Core;

public sealed record Emisor(string Ruc, string Dv, int TipoContribuyente, string Nombre, string Direccion,
    int NumeroCasa, int Departamento, string NombreDepartamento, int Ciudad, string NombreCiudad,
    string Telefono, string Email, string Actividad, string NombreActividad, int? Distrito = null, string? NombreDistrito = null);

public sealed record Receptor(string Nombre, string? Ruc = null, string? Dv = null, int TipoContribuyente = 2,
    int TipoOperacion = 1, string? NumeroIdentidad = null, int TipoIdentidad = 1);

public sealed record ItemFactura(string Codigo, string Descripcion, int Unidad, string NombreUnidad,
    decimal Cantidad, decimal PrecioUnitario, int AfectacionIva = 1, decimal TasaIva = 10,
    decimal ProporcionIva = 100, decimal DescuentoUnitario = 0, decimal AnticipoUnitario = 0,
    decimal AnticipoGlobalUnitario = 0, decimal? Cambio = null);

public sealed record Factura(Emisor Emisor, Receptor Receptor, string Timbrado, string Establecimiento,
    string PuntoExpedicion, string Numero, DateOnly InicioTimbrado, DateTime FechaEmision,
    IReadOnlyList<ItemFactura> Items, string Moneda = "PYG", decimal? CambioGlobal = null, int TipoTransaccion = 1,
    decimal DescuentoGlobalPct = 0, decimal Redondeo = 0, string? PlazoCredito = null,
    TipoDocumento Tipo = TipoDocumento.Factura, int? MotivoNota = null, string? CdcAsociado = null,
    string? CodigoSeguridad = null, PerfilXml Perfil = PerfilXml.Nt010);

public sealed record DocumentoGenerado(string Cdc, string Xml, string Estado, SifenValidationResult Validacion);

public sealed class DocumentoInvalidoException(SifenValidationResult validation)
    : FormatException("El documento generado no superó los controles locales.")
{
    public SifenValidationResult Validation { get; } = validation;
}

public static class Invoice
{
    internal static readonly XNamespace Ns = SifenDocumentValidator.Namespace;
    private static readonly XNamespace Xsi = XmlSchemaInstance;
    private const string XmlSchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";
    internal const string LocalTimeFormat = "yyyy-MM-dd'T'HH:mm:ss";

    public static DocumentoGenerado Generate(Factura input)
    {
        var text = Build(input);
        var result = SifenDocumentValidator.Validate(System.Text.Encoding.UTF8.GetBytes(text), input.Perfil);
        if (!result.IsValidDraft) throw new DocumentoInvalidoException(result);
        return new(result.Document!.Cdc, text, "Generado", result);
    }

    internal static XElement E(string name, params object?[] content) => new(Ns + name, content);
    private static XElement M(string name, decimal value) => E(name, FiscalMath.F(value));
    private static XElement? Optional(string name, decimal value) => value == 0 ? null : M(name, value);

    private static string Build(Factura f)
    {
        if (f.Emisor is not { } em || f.Receptor is not { } rec ||
            f.Items is not { Count: >= 1 and <= 999 } || f.Items.Any(x => x is null))
            throw new FormatException("Informe emisor, receptor y entre uno y 999 ítems.");
        if (!Enum.IsDefined(f.Perfil) || !Enum.IsDefined(f.Tipo) || f.FechaEmision.Kind != DateTimeKind.Unspecified ||
            f.FechaEmision.TimeOfDay.Ticks % TimeSpan.TicksPerSecond != 0 || f.InicioTimbrado == default ||
            f.FechaEmision == default || DateOnly.FromDateTime(f.FechaEmision) < f.InicioTimbrado)
            throw new FormatException("Indique fecha y hora local de Paraguay, sin zona ni fracciones, y un timbrado vigente a esa fecha.");
        if (!Digits(f.Timbrado, 8) || !Digits(f.Establecimiento, 3) || !Digits(f.PuntoExpedicion, 3) ||
            !Digits(f.Numero, 7) || f.Numero == "0000000" ||
            f.CodigoSeguridad is not null && (!Digits(f.CodigoSeguridad, 9) || f.CodigoSeguridad == "000000000"))
            throw new FormatException("Longitud o formato de timbrado, numeración o código de seguridad incorrectos.");
        if (em.Dv is not { Length: 1 } || !RucIdentifier.IsValid(em.Ruc, em.Dv[0]) || em.TipoContribuyente is not (1 or 2) ||
            rec.Ruc is not null && (rec.Dv is not { Length: 1 } || !RucIdentifier.IsValid(rec.Ruc, rec.Dv[0]) ||
                rec.TipoContribuyente is not (1 or 2) || rec.TipoOperacion != 1 || rec.NumeroIdentidad is not null) ||
            rec.Ruc is null && (rec.TipoOperacion != 2 || rec.Dv is not null ||
                string.IsNullOrWhiteSpace(rec.NumeroIdentidad) || rec.TipoIdentidad is not (1 or 2)))
            throw new FormatException("RUC/DV, identidad nominativa o tipo de operación incompatible con el perfil B2B o B2C nacional.");
        var currency = f.Moneda switch
        {
            "PYG" => "Guarani",
            "USD" => "US Dollar",
            "EUR" => "Euro",
            _ => throw new FormatException("Monedas habilitadas en generación: PYG, USD y EUR.")
        };
        var foreign = f.Moneda != "PYG";
        var itemExchange = foreign && f.CambioGlobal is null;
        if (f.CambioGlobal is <= 0 || !foreign && f.CambioGlobal is not null ||
            f.Items.Any(x => itemExchange ? x.Cambio is null or <= 0 : x.Cambio is not null))
            throw new FormatException("El cambio debe informarse globalmente o en todos los ítems según la moneda.");
        var transaction = f.TipoTransaccion switch
        {
            1 => "Venta de mercadería",
            2 => "Prestación de servicios",
            3 => "Mixto (Venta de mercadería y servicios)",
            _ => throw new FormatException("Transacción fuera del perfil de venta de mercadería, servicios o mixta.")
        };
        var note = f.Tipo != TipoDocumento.Factura;
        if (note ? !SifenDocumentValidator.IsValidCdc(f.CdcAsociado) || f.MotivoNota is not (>= 1 and <= 8) ||
            f.PlazoCredito is not null : f.CdcAsociado is not null || f.MotivoNota is not null)
            throw new FormatException("La nota requiere motivo y CDC asociado. La condición de pago corresponde a una factura.");
        var date = f.FechaEmision.ToString(LocalTimeFormat, CultureInfo.InvariantCulture);
        var sec = f.CodigoSeguridad ?? RandomNumberGenerator.GetInt32(1, 1_000_000_000).ToString("000000000", CultureInfo.InvariantCulture);
        var prefix = FormattableString.Invariant($"{(int)f.Tipo:00}{em.Ruc.PadLeft(8, '0')}{em.Dv}{f.Establecimiento}{f.PuntoExpedicion}{f.Numero}{em.TipoContribuyente}{f.FechaEmision:yyyyMMdd}1{sec}");
        var cdc = prefix + RucIdentifier.ComputeVerificationDigit(prefix);

        var lines = f.Items.Select(x => (Item: x, Value: FiscalMath.Calculate(x.Cantidad, x.PrecioUnitario,
            x.DescuentoUnitario, f.DescuentoGlobalPct, x.AnticipoUnitario, x.AnticipoGlobalUnitario,
            x.AfectacionIva, x.TasaIva, x.ProporcionIva, x.Cambio))).ToArray();
        decimal Sum(Func<ItemFactura, FiscalMath.Line, decimal> select) => lines.Sum(x => select(x.Item, x.Value));
        decimal ByRate(decimal rate, Func<ItemFactura, FiscalMath.Line, decimal> select) =>
            lines.Where(x => x.Item.TasaIva == rate).Sum(x => select(x.Item, x.Value));
        decimal Gross(ItemFactura i, FiscalMath.Line v) => i.AfectacionIva == 4 ? v.Base + v.Iva : v.Neto;
        var exempt = Sum((i, v) => i.AfectacionIva == 3 ? v.Neto : v.BaseExenta);
        var exonerated = Sum((i, v) => i.AfectacionIva == 2 ? v.Neto : 0);
        var gross5 = ByRate(5, Gross);
        var gross10 = ByRate(10, Gross);
        var vat5 = ByRate(5, (_, v) => v.Iva);
        var vat10 = ByRate(10, (_, v) => v.Iva);
        var base5 = ByRate(5, (_, v) => v.Base);
        var base10 = ByRate(10, (_, v) => v.Base);
        var discount = FiscalMath.R(Sum((i, _) => i.Cantidad * i.DescuentoUnitario));
        var globalDiscount = FiscalMath.R(Sum((i, v) => i.Cantidad * v.DescuentoGlobal));
        var advance = FiscalMath.R(Sum((i, _) => i.Cantidad * i.AnticipoUnitario));
        var globalAdvance = FiscalMath.R(Sum((i, _) => i.Cantidad * i.AnticipoGlobalUnitario));
        var operation = exempt + exonerated + gross5 + gross10;
        var rounding = FiscalMath.RoundingTax(f.Redondeo, f.Moneda, operation, vat5, vat10, itemExchange);
        var total = operation - f.Redondeo;
        var totalGs = itemExchange ? Sum((_, v) => v.Guaranies!.Value) :
            foreign ? FiscalMath.R(total * f.CambioGlobal!.Value) : 0;
        string[] types = ["Factura electrónica", "Nota de crédito electrónica", "Nota de débito electrónica"];
        string[] reasons = ["Devolución y Ajuste de precios", "Devolución", "Descuento", "Bonificación",
            "Crédito incobrable", "Recupero de costo", "Recupero de gasto", "Ajuste de precio"];
        var root = E("rDE", new XAttribute(XNamespace.Xmlns + "xsi", Xsi),
            new XAttribute(Xsi + "schemaLocation", $"{Ns} siRecepDE_v150.xsd"), E("dVerFor", 150),
            E("DE", new XAttribute("Id", cdc), E("dDVId", cdc[^1].ToString()), E("dFecFirma", date),
                f.Perfil == PerfilXml.PaqueteXsd ? E("dSisFact", 1) : null,
                E("gOpeDE", E("iTipEmi", 1), E("dDesTipEmi", "Normal"), E("dCodSeg", sec)),
                E("gTimb", E("iTiDE", (int)f.Tipo), E("dDesTiDE", types[f.Tipo switch
                    { TipoDocumento.Factura => 0, TipoDocumento.NotaCredito => 1, _ => 2 }]),
                    E("dNumTim", f.Timbrado), E("dEst", f.Establecimiento), E("dPunExp", f.PuntoExpedicion),
                    E("dNumDoc", f.Numero), E("dFeIniT", f.InicioTimbrado.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                E("gDatGralOpe", E("dFeEmiDE", date),
                    E("gOpeCom", note ? null : E("iTipTra", f.TipoTransaccion), note ? null : E("dDesTipTra", transaction),
                        E("iTImp", 1), E("dDesTImp", "IVA"), E("cMoneOpe", f.Moneda), E("dDesMoneOpe", currency),
                        foreign ? E("dCondTiCam", itemExchange ? 2 : 1) : null,
                        f.CambioGlobal is { } global ? M("dTiCam", global) : null),
                    E("gEmis", E("dRucEm", em.Ruc), E("dDVEmi", em.Dv), E("iTipCont", em.TipoContribuyente),
                        E("dNomEmi", em.Nombre), E("dDirEmi", em.Direccion), E("dNumCas", em.NumeroCasa),
                        E("cDepEmi", em.Departamento), E("dDesDepEmi", em.NombreDepartamento),
                        em.Distrito is null ? null : E("cDisEmi", em.Distrito),
                        em.Distrito is null ? null : E("dDesDisEmi", em.NombreDistrito),
                        E("cCiuEmi", em.Ciudad), E("dDesCiuEmi", em.NombreCiudad), E("dTelEmi", em.Telefono),
                        E("dEmailE", em.Email), E("gActEco", E("cActEco", em.Actividad), E("dDesActEco", em.NombreActividad))),
                    E("gDatRec", E("iNatRec", rec.Ruc is null ? 2 : 1), E("iTiOpe", rec.TipoOperacion),
                        E("cPaisRec", "PRY"), E("dDesPaisRe", "Paraguay"),
                        rec.Ruc is null
                            ? new[] { E("iTipIDRec", rec.TipoIdentidad), E("dDTipIDRec", rec.TipoIdentidad == 1 ? "Cédula paraguaya" : "Pasaporte"), E("dNumIDRec", rec.NumeroIdentidad) }
                            : new[] { E("iTiContRec", rec.TipoContribuyente), E("dRucRec", rec.Ruc), E("dDVRec", rec.Dv) },
                        E("dNomRec", rec.Nombre))),
                E("gDtipDE", note
                    ? E("gCamNCDE", E("iMotEmi", f.MotivoNota), E("dDesMotEmi", reasons[f.MotivoNota!.Value - 1]))
                    : new[] { E("gCamFE", E("iIndPres", 1), E("dDesIndPres", "Operación presencial")),
                        Payment(f, currency, total, itemExchange ? totalGs : null) }, lines.Select(x => ItemXml(x.Item, x.Value))),
                E("gTotSub", M("dSubExe", exempt), M("dSubExo", exonerated), M("dSub5", gross5), M("dSub10", gross10),
                    M("dTotOpe", operation), M("dTotDesc", discount), M("dTotDescGlotem", globalDiscount),
                    M("dTotAntItem", advance), M("dTotAnt", globalAdvance), M("dPorcDescTotal", f.DescuentoGlobalPct),
                    M("dDescTotal", discount + globalDiscount), M("dAnticipo", advance + globalAdvance), M("dRedon", f.Redondeo),
                    M("dTotGralOpe", total), M("dIVA5", vat5), M("dIVA10", vat10),
                    Optional("dLiqTotIVA5", rounding.Vat5), Optional("dLiqTotIVA10", rounding.Vat10),
                    M("dTotIVA", vat5 + vat10 - rounding.Vat5 - rounding.Vat10),
                    M("dBaseGrav5", base5), M("dBaseGrav10", base10), M("dTBasGraIVA", base5 + base10),
                    foreign ? M("dTotalGs", totalGs) : null),
                note ? E("gCamDEAsoc", E("iTipDocAso", 1), E("dDesTipDocAso", "Electrónico"), E("dCdCDERef", f.CdcAsociado)) : null));
        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static bool Digits(string? value, int length) => value?.Length == length && value.All(char.IsAsciiDigit);

    private static XElement Payment(Factura f, string currency, decimal total, decimal? perItemGs) => f.PlazoCredito is { } term
        ? E("gCamCond", E("iCondOpe", 2), E("dDCondOpe", "Crédito"),
            E("gPagCred", E("iCondCred", 1), E("dDCondCred", "Plazo"), E("dPlazoCre", term)))
        : E("gCamCond", E("iCondOpe", 1), E("dDCondOpe", "Contado"),
            E("gPaConEIni", E("iTiPago", 1), E("dDesTiPag", "Efectivo"),
                M("dMonTiPag", decimal.Round(perItemGs ?? total, 4, MidpointRounding.AwayFromZero)),
                E("cMoneTiPag", perItemGs is null ? f.Moneda : "PYG"), E("dDMoneTiPag", perItemGs is null ? currency : "Guarani"),
                f.CambioGlobal is { } fx ? M("dTiCamTiPag", fx) : null));

    private static XElement ItemXml(ItemFactura i, FiscalMath.Line v)
    {
        string[] taxes = ["Gravado IVA", "Exonerado (Art. 100 - Ley 6380/2019)",
            "Exento", "Gravado parcial (Grav- Exento)"];
        return E("gCamItem", E("dCodInt", i.Codigo), E("dDesProSer", i.Descripcion),
            E("cUniMed", i.Unidad), E("dDesUniMed", i.NombreUnidad), M("dCantProSer", i.Cantidad),
            E("gValorItem", M("dPUniProSer", i.PrecioUnitario), i.Cambio is { } fx ? M("dTiCamIt", fx) : null,
                M("dTotBruOpeItem", v.Bruto), E("gValorRestaItem", Optional("dDescItem", i.DescuentoUnitario),
                    i.DescuentoUnitario > 0 ? M("dPorcDesIt", FiscalMath.R(100 * i.DescuentoUnitario / i.PrecioUnitario)) : null,
                    Optional("dDescGloItem", v.DescuentoGlobal), Optional("dAntPreUniIt", i.AnticipoUnitario),
                    Optional("dAntGloPreUniIt", i.AnticipoGlobalUnitario), M("dTotOpeItem", v.Neto),
                    v.Guaranies is { } gs ? M("dTotOpeGs", gs) : null)),
            E("gCamIVA", E("iAfecIVA", i.AfectacionIva), E("dDesAfecIVA", taxes[i.AfectacionIva - 1]),
                M("dPropIVA", i.ProporcionIva), M("dTasaIVA", i.TasaIva), M("dBasGravIVA", v.Base),
                M("dLiqIVAItem", v.Iva), M("dBasExe", v.BaseExenta)));
    }
}
