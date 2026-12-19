using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using System.Xml.Schema;
using System.Xml.Linq;


namespace SifenAPI.Core;

public static class SifenDocumentValidator
{
    public const string Namespace = "http://ekuatia.set.gov.py/sifen/xsd";
    public const string TechnicalSnapshot = "SIFEN150-NT001-027-LOCAL-2026-12-13";
    private const string Ds = SignedXml.XmlDsigNamespaceUrl;
    private static readonly Lazy<XmlSchemaSet> Official = new(() => CreateSchemas(PerfilXml.PaqueteXsd, false));
    private static readonly Lazy<XmlSchemaSet> Nt010 = new(() => CreateSchemas(PerfilXml.Nt010, false));
    private static readonly Lazy<XmlSchemaSet> Draft = new(() => CreateSchemas(PerfilXml.Nt010, true));
    private static readonly Lazy<XmlSchemaSet> LegacyDraft = new(() => CreateSchemas(PerfilXml.PaqueteXsd, true));
    private static readonly Lazy<XmlSchemaSet> EventSchema = new(() => CreateSchemas(PerfilXml.PaqueteXsd, false, "siRecepEvento_v150.xsd"));
    private static SifenValidationCheck Check(SifenCheckState state, string text) => new(state, text);

    public static SifenValidationResult Validate(byte[] content, PerfilXml? profile = null)
    {
        var pending = Check(SifenCheckState.NotChecked, "No comprobado.");
        var result = new SifenValidationResult(null, pending, pending, pending, pending, pending,
            Check(SifenCheckState.NotConfirmed, "Cadena de confianza no confirmada; no se consultan autoridades externas."),
            Check(SifenCheckState.NotChecked, "Revocación no consultada."),
            Check(SifenCheckState.NotConfirmed, "Estado DNIT no confirmado; la validación local no acredita aprobación SIFEN."), [], TechnicalSnapshot);
        var issues = new List<SifenValidationIssue>();
        XmlDocument xml = new() { PreserveWhitespace = true, XmlResolver = null };
        try
        {
            if (content.Length is 0 or > 10_000_000) throw new XmlException("Archivo vacío o mayor de 10 MB.");
            using var stream = new MemoryStream(content, false);
            using (var reader = XmlReader.Create(stream, ReaderSettings()))
            {
                while (reader.Read()) if (reader.Depth > 64) throw new XmlException("Profundidad XML mayor de 64.");
            }
            stream.Position = 0;
            using var safeReader = XmlReader.Create(stream, ReaderSettings());
            xml.Load(safeReader);
            result = result with { Parsing = Check(SifenCheckState.Valid, "XML legible; DTD y recursos externos deshabilitados.") };
        }
        catch (XmlException exception)
        {
            issues.Add(new("XML", "XML_INVALID", "XML no válido: " + exception.Message, null, exception.LineNumber, exception.LinePosition));
            return result with { Parsing = Check(SifenCheckState.Invalid, "XML no válido."), Issues = issues };
        }

        var root = xml.DocumentElement!;
        var des = xml.GetElementsByTagName("DE", Namespace).OfType<XmlElement>().ToArray();
        var signatures = xml.GetElementsByTagName("Signature", Ds).OfType<XmlElement>().ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var duplicateIds = false;
        foreach (var element in xml.SelectNodes("//*")!.OfType<XmlElement>())
        {
            foreach (var attribute in element.Attributes.OfType<XmlAttribute>().Where(x => x.LocalName.Equals("id", StringComparison.OrdinalIgnoreCase)))
                if (!ids.Add(attribute.Value)) duplicateIds = true;
        }
        if (root.LocalName != "rDE" || root.NamespaceURI != Namespace || des.Length != 1 ||
            des[0].ParentNode != root || duplicateIds || signatures.Length > 1 ||
            (signatures.Length == 1 && signatures[0].ParentNode != root))
        {
            issues.Add(new("Estructura", "STRUCTURE_UNSUPPORTED", "Se requiere un único rDE con un DE directo, identificadores únicos y una firma directa. No se admiten sobres o estructuras ambiguas."));
            return result with { Structure = Check(SifenCheckState.Invalid, "Estructura no admitida."), Issues = issues };
        }
        var de = des[0];
        if (Children(root, "dVerFor").Count() != 1 || Children(root, "dVerFor").Single().InnerText != "150")
            return result with { Structure = Check(SifenCheckState.Unsupported, "Versión no admitida; solo SIFEN 150."), Issues = [new("Estructura", "VERSION_UNSUPPORTED", "Solo se admite la versión 150.")] };
        result = result with { Structure = Check(SifenCheckState.Valid, "rDE SIFEN 150 con DE único.") };
        var actualProfile = profile ?? (ChildHasSystem(de) ? PerfilXml.PaqueteXsd : PerfilXml.Nt010);
        var draft = signatures.Length == 0;
        var schemaIssues = ValidateSchema(content, Official.Value, "XSD_OFICIAL", "XSD_OFICIAL_INVALID");
        var profileIssues = !draft && actualProfile == PerfilXml.PaqueteXsd ? schemaIssues :
            ValidateSchema(content, actualProfile == PerfilXml.Nt010
                ? (draft ? Draft.Value : Nt010.Value)
                : LegacyDraft.Value, "XSD_PERFIL", "XSD_PERFIL_INVALID");
        result = result with
        {
            Schema = Check(schemaIssues.Count == 0 ? SifenCheckState.Valid : SifenCheckState.Invalid,
                schemaIssues.Count == 0 ? "Conforme al paquete XSD oficial publicado." : "No cumple el paquete XSD oficial publicado."),
            ProfileSchema = Check(profileIssues.Count == 0 ? SifenCheckState.Valid : SifenCheckState.Invalid,
                profileIssues.Count == 0 ? $"Cumple el perfil local {actualProfile}{(draft ? " de borrador" : "")}." : $"No cumple el perfil local {actualProfile}.")
        };
        issues.AddRange(schemaIssues);
        if (!ReferenceEquals(profileIssues, schemaIssues)) issues.AddRange(profileIssues);
        try
        {
            var parsed = Parse(de);
            if (parsed.Kind != TipoDocumento.Factura &&
                (parsed.AssociatedDocuments.Count == 0 || Text(Child(Child(de, "gDtipDE"), "gCamNCDE"), "iMotEmi") is null))
                throw new FormatException("La nota requiere motivo de emisión y documentos asociados.");
            result = result with { Document = parsed };
            var cdcErrors = CheckCdc(de, parsed);
            foreach (var party in new[] { parsed.Issuer, parsed.Receiver })
                if (party.Ruc is not null && (party.Dv is not { Length: 1 } ||
                    !RucIdentifier.IsValid(party.Ruc, party.Dv[0])))
                    cdcErrors.Add("El RUC/DV de una de las partes no coincide con el control local.");
            result = result with
            {
                Cdc = Check(cdcErrors.Count == 0 ? SifenCheckState.Valid : SifenCheckState.Invalid,
                cdcErrors.Count == 0 ? "CDC formal y componentes coherentes; aprobación DNIT no comprobada." : "CDC o correspondencia con la empresa no válidos.")
            };
            issues.AddRange(cdcErrors.Select(x => new SifenValidationIssue("CDC", "CDC_INVALID", x)));
            if (result.ProfileSchema.State == SifenCheckState.Valid)
            {
                var error = FiscalMath.Validate(parsed);
                result = result with { Tax = Check(error is null ? SifenCheckState.Valid : SifenCheckState.Invalid,
                    error ?? "Coherencia fiscal local comprobada para los importes admitidos.") };
                if (error is not null) issues.Add(new("Fiscal", "IMPORTES_INVALIDOS", error));
            }
        }
        catch (FormatException e)
        {
            issues.Add(new("Contenido", "CONTENT_UNSUPPORTED", e.Message));
            result = result with { Structure = Check(SifenCheckState.Unsupported, e.Message) };
        }
        result = result with { Signature = VerifySignature(xml, de, signatures.SingleOrDefault(), issues) };
        return result with { Issues = issues };
    }

    private static bool ChildHasSystem(XmlElement element) => Children(element, "dSisFact").Any();

    internal static void ValidateEvent(XElement group)
    {
        var issues = ValidateSchema(System.Text.Encoding.UTF8.GetBytes(group.ToString(SaveOptions.DisableFormatting)),
            EventSchema.Value, "Evento", "EVENTO_XSD_INVALID");
        if (issues.Count != 0) throw new FormatException("El evento no cumple el XSD oficial. " + issues[0].Message);
    }

    private static List<SifenValidationIssue> ValidateSchema(byte[] content, XmlSchemaSet schemas, string stage, string code)
    {
        var issues = new List<SifenValidationIssue>();
        using var stream = new MemoryStream(content, false);
        var settings = ReaderSettings();
        settings.Schemas = schemas;
        settings.ValidationType = ValidationType.Schema;
        settings.ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, e) =>
        {
            if (issues.Count < 30) issues.Add(new(stage, code, e.Message, null,
                e.Exception?.LineNumber, e.Exception?.LinePosition));
        };
        using var reader = XmlReader.Create(stream, settings);
        while (reader.Read()) { }
        return issues;
    }

    private static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 10_000_000,
        MaxCharactersFromEntities = 0
    };

    private static SifenParsedDocument Parse(XmlElement de)
    {
        var timb = Child(de, "gTimb");
        var general = Child(de, "gDatGralOpe");
        var operation = Child(general, "gOpeCom");
        var obligationCodes = Children(operation, "gOblAfe").Select(x => Text(x, "cOblAfe")).ToArray();
        if (obligationCodes.Distinct(StringComparer.Ordinal).Count() != obligationCodes.Length)
            throw new FormatException("Código de obligación afectada repetido (NT022). No se imputa automáticamente.");
        var detail = Child(de, "gDtipDE");
        var totals = Child(de, "gTotSub");
        var kind = Text(timb, "iTiDE") switch
        {
            "1" => TipoDocumento.Factura,
            "5" => TipoDocumento.NotaCredito,
            "6" => TipoDocumento.NotaDebito,
            _ => throw new FormatException("Tipo no admitido; se admiten factura, nota de crédito y nota de débito electrónicas.")
        };
        var fields = new List<SifenTechnicalField>();
        Walk(de, "/rDE/DE", fields);
        var items = Children(detail, "gCamItem").Select((item, index) =>
        {
            var value = Child(item, "gValorItem");
            var rest = Child(value, "gValorRestaItem");
            var vat = Child(item, "gCamIVA");
            return new SifenItem(index + 1, Text(item, "dCodInt"), Text(item, "dDesProSer"),
                Text(item, "cUniMed"), Number(item, "dCantProSer"), Number(value, "dPUniProSer"),
                Number(value, "dTotBruOpeItem"), Number(rest, "dDescItem"), Number(rest, "dDescGloItem"),
                Number(rest, "dAntPreUniIt"), Number(rest, "dTotOpeItem"), Number(vat, "dTasaIVA"),
                Number(vat, "dPropIVA"), Number(vat, "dBasGravIVA"), Number(vat, "dLiqIVAItem"),
                Number(vat, "dBasExe"), Number(value, "dTiCamIt"), Text(vat, "iAfecIVA"), Number(rest, "dTotOpeGs"),
                Number(rest, "dAntGloPreUniIt"), Number(rest, "dPorcDesIt"));
        }).ToArray();
        var associated = Children(de, "gCamDEAsoc").Select(a => new SifenAssociatedDocument(
            Text(a, "iTipDocAso"), Text(a, "dCdCDERef"), Text(a, "dNTimDI"),
            JoinNumber(a, "dEstDocAso", "dPExpDocAso", "dNumDocAso"), Text(a, "dFecEmiDI"),
            Text(a, "iTipCons"), Text(a, "dNumCons"), Text(a, "dNumControl"))).ToArray();
        return new("150", kind, de.GetAttribute("Id"), Party(Child(general, "gEmis"), true),
            Party(Child(general, "gDatRec"), false), Text(timb, "dNumTim"), Text(timb, "dEst"),
            Text(timb, "dPunExp"), Text(timb, "dNumDoc"), Text(timb, "dSerieNum"),
            Text(general, "dFeEmiDE"), Text(operation, "cMoneOpe"), Text(operation, "dCondTiCam"),
            Number(operation, "dTiCam"), Text(Child(detail, "gCamCond"), "iCondOpe"),
            Text(operation, "iTipTra"), Text(operation, "iTImp"),
            new(Number(totals, "dSubExe"), Number(totals, "dSubExo"), Number(totals, "dSub5"),
                Number(totals, "dSub10"), Number(totals, "dTotOpe"), Number(totals, "dTotDesc"),
                Number(totals, "dTotDescGlotem"), Number(totals, "dAnticipo"), Number(totals, "dRedon"),
                Number(totals, "dTotGralOpe"), Number(totals, "dIVA5"), Number(totals, "dIVA10"),
                Number(totals, "dTotIVA"), Number(totals, "dBaseGrav5"), Number(totals, "dBaseGrav10"),
                Number(totals, "dTBasGraIVA"), Number(totals, "dTotalGs"), Number(totals, "dLiqTotIVA5"),
                Number(totals, "dLiqTotIVA10"), Number(totals, "dComi"), Number(totals, "dIVAComi")), items, associated, fields);
    }

    private static SifenParty Party(XmlElement? node, bool issuer) => issuer
        ? new(Text(node, "dRucEm"), Text(node, "dDVEmi"), Text(node, "dNomEmi"), Text(node, "iTipCont"), null, null)
        : new(Text(node, "dRucRec"), Text(node, "dDVRec"), Text(node, "dNomRec"), Text(node, "iNatRec"), Text(node, "iTipIDRec"), Text(node, "dNumIDRec"));

    private static List<string> CheckCdc(XmlElement de, SifenParsedDocument parsed)
    {
        var errors = new List<string>();
        var cdc = parsed.Cdc;
        if (!IsValidCdc(cdc)) { errors.Add("CDC debe contener 44 caracteres y dígito verificador módulo 11 correcto."); return errors; }
        var operation = Child(de, "gOpeDE");
        var date = DateTime.TryParseExact(parsed.IssuedAt, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issued)
            ? issued.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "";
        var prefix = ((int)parsed.Kind).ToString("00", CultureInfo.InvariantCulture) + parsed.Issuer.Ruc?.PadLeft(8, '0') +
            parsed.Issuer.Dv + parsed.Establishment + parsed.PointOfIssue + parsed.DocumentNumber +
            parsed.Issuer.Nature + date + Text(operation, "iTipEmi") + Text(operation, "dCodSeg");
        if (prefix.Length != 43 || !cdc.StartsWith(prefix, StringComparison.Ordinal)) errors.Add("Los componentes del CDC no coinciden con tipo, emisor, número, fecha, emisión o código de seguridad del DE.");
        if (Text(de, "dDVId") != cdc[43..]) errors.Add("dDVId no coincide con el dígito verificador del CDC.");
        foreach (var associated in parsed.AssociatedDocuments)
            if (associated.Cdc is not null && !IsValidCdc(associated.Cdc)) errors.Add("CDC de documento asociado no válido.");
        return errors;
    }

    public static bool IsValidCdc(string? cdc) => cdc is { Length: 44 } && ValidCdcPrefix(cdc[..43]) &&
        cdc[43] == RucIdentifier.ComputeVerificationDigit(cdc[..43]);

    private static bool ValidCdcPrefix(string prefix) => prefix.Length == 43 && prefix[..9].All(char.IsAsciiDigit) &&
        (char.IsAsciiDigit(prefix[9]) || prefix[9] is >= 'A' and <= 'D') && prefix[10..].All(char.IsAsciiDigit);

    public static int CdcDigit(string first43)
    {
        if (!ValidCdcPrefix(first43)) throw new FormatException("La base del CDC requiere 43 caracteres con el formato del XSD.");
        return RucIdentifier.ComputeVerificationDigit(first43) - '0';
    }

    private static SifenValidationCheck VerifySignature(XmlDocument xml, XmlElement de, XmlElement? signature, List<SifenValidationIssue> issues)
    {
        if (signature is null) return Check(SifenCheckState.Missing, "Firma electrónica ausente.");
        try
        {
            var signed = new DeSignedXml(xml, de) { Resolver = null! };
            signed.LoadXml(signature);
            var info = signed.SignedInfo ?? throw new CryptographicException("Falta SignedInfo.");
            string[] canonicalization = [SignedXml.XmlDsigC14NTransformUrl, SignedXml.XmlDsigC14NWithCommentsTransformUrl,
                SignedXml.XmlDsigExcC14NTransformUrl, SignedXml.XmlDsigExcC14NWithCommentsTransformUrl];
            string[] signatures = [SignedXml.XmlDsigRSASHA256Url, "http://www.w3.org/2001/04/xmldsig-more#rsa-sha384", "http://www.w3.org/2001/04/xmldsig-more#rsa-sha512"];
            string[] digests = [SignedXml.XmlDsigSHA256Url, "http://www.w3.org/2001/04/xmldsig-more#sha384", "http://www.w3.org/2001/04/xmlenc#sha512"];
            if (!signatures.Contains(info.SignatureMethod, StringComparer.Ordinal) || !canonicalization.Contains(info.CanonicalizationMethod, StringComparer.Ordinal) || info.References.Count != 1)
                throw new CryptographicException("Algoritmos o cantidad de referencias no admitidos.");
            var reference = (Reference)info.References[0]!;
            if (reference.Uri != "#" + de.GetAttribute("Id") || !digests.Contains(reference.DigestMethod, StringComparer.Ordinal) || reference.TransformChain.Count is < 1 or > 2 ||
                reference.TransformChain[0].Algorithm != SignedXml.XmlDsigEnvelopedSignatureTransformUrl ||
                reference.TransformChain.Count == 2 && !canonicalization.Contains(reference.TransformChain[1].Algorithm, StringComparer.Ordinal))
                throw new CryptographicException("La firma debe proteger únicamente el DE leído con SHA-256 y transformaciones permitidas.");
            var ns = new XmlNamespaceManager(xml.NameTable);
            ns.AddNamespace("ds", Ds);
            var certs = signature.SelectNodes("ds:KeyInfo/ds:X509Data/ds:X509Certificate", ns)!;
            if (certs.Count != 1 || signature.SelectNodes("ds:KeyInfo/*", ns)!.Count != 1 || signature.SelectNodes("ds:Object", ns)!.Count != 0)
                throw new CryptographicException("Se requiere un certificado X509 único, sin objetos o claves alternativas.");
            using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certs[0]!.InnerText));
            using var rsa = cert.GetRSAPublicKey();
            if (rsa is null || rsa.KeySize < 2048) throw new CryptographicException("El certificado debe contener una clave RSA de al menos 2048 bits.");
            if (!signed.CheckSignature(cert, true)) throw new CryptographicException("El resumen o la firma RSA no coinciden con el DE.");
            return Check(SifenCheckState.Valid, $"Firma RSA-{info.SignatureMethod!.Split('-')[^1].ToUpperInvariant()} y resumen del DE correctos. Certificado, cadena, vigencia y revocación no confirmados. Intervalo declarado del certificado: {cert.NotBefore.ToUniversalTime():O} a {cert.NotAfter.ToUniversalTime():O}; la fecha dFecFirma no es un sello de tiempo confiable.");
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException or XmlException)
        {
            issues.Add(new("Firma", "SIGNATURE_INVALID", "Firma no válida: " + e.Message));
            return Check(SifenCheckState.Invalid, "Firma presente pero no válida o no admitida.");
        }
    }

    internal sealed class DeSignedXml(XmlDocument document, XmlElement de) : SignedXml(document)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) => idValue == de.GetAttribute("Id") ? de : null;
    }

    private static XmlSchemaSet CreateSchemas(PerfilXml profile, bool draft, string entry = "siRecepDE_v150.xsd")
    {
        var resolver = new SchemaResolver(profile, draft);
        var schemas = new XmlSchemaSet { XmlResolver = resolver };
        using var stream = resolver.Open(entry);
        using var reader = XmlReader.Create(stream, ReaderSettings(), "https://ekuatia.set.gov.py/sifen/xsd/" + entry);
        schemas.Add(Namespace, reader);
        schemas.Compile();
        return schemas;
    }

    private sealed class SchemaResolver(PerfilXml profile, bool draft) : XmlResolver
    {
        private static readonly Assembly Assembly = typeof(SifenDocumentValidator).Assembly;
        private const string Prefix = "SifenAPI.Core.Schemas.Official.";
        private static readonly HashSet<string> Names =
        [
            "siRecepDE_v150.xsd", "DE_v150.xsd", "DE_Types_v150.xsd", "xmldsig-core-schema.xsd",
            "Paises_v100.xsd", "Departamentos_v141.xsd", "Monedas_v150.xsd", "Unidades_Medida_v141.xsd",
            "siRecepEvento_v150.xsd", "Evento_v150.xsd", "Evento_Types_v150.xsd"
        ];
        public override ICredentials? Credentials { set { } }
        public Stream Open(string name) => Names.Contains(name)
            ? Assembly.GetManifestResourceStream(Prefix + name) ?? throw new XmlSchemaException("Falta el esquema local " + name)
            : throw new XmlSchemaException("Esquema fuera del catálogo local.");
        public override object GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
        {
            if (absoluteUri.Scheme != "https" || absoluteUri.Host != "ekuatia.set.gov.py" || absoluteUri.Query.Length != 0 || absoluteUri.Fragment.Length != 0 ||
                absoluteUri.AbsolutePath != "/sifen/xsd/" + Path.GetFileName(absoluteUri.AbsolutePath)) throw new XmlSchemaException("Recurso XSD no autorizado.");
            var name = Path.GetFileName(absoluteUri.AbsolutePath);
            if (name != "DE_v150.xsd" || (profile == PerfilXml.PaqueteXsd && !draft)) return Open(name);

            // El original se conserva intacto. Estas variantes son locales.
            using var source = Open(name);
            var schema = XDocument.Load(source);
            XNamespace xs = XmlSchema.Namespace;
            if (profile == PerfilXml.Nt010)
                schema.Descendants(xs + "element").Single(x => (string?)x.Attribute("name") == "dSisFact").Remove();
            if (draft)
            {
                var root = schema.Descendants(xs + "complexType").Single(x => (string?)x.Attribute("name") == "rDE");
                root.Descendants(xs + "element").Where(x => (string?)x.Attribute("ref") == "ds:Signature" ||
                    (string?)x.Attribute("name") == "gCamFuFD").Remove();
            }
            var output = new MemoryStream();
            schema.Save(output);
            output.Position = 0;
            return output;
        }
    }

    private static XmlElement? Child(XmlElement? parent, string name)
    {
        var children = Children(parent, name).Take(2).ToArray();
        if (children.Length > 1) throw new FormatException("Elemento único repetido: " + name);
        return children.SingleOrDefault();
    }
    private static IEnumerable<XmlElement> Children(XmlElement? parent, string name) => parent?.ChildNodes.OfType<XmlElement>().Where(x => x.LocalName == name && x.NamespaceURI == Namespace) ?? [];
    private static string? Text(XmlElement? parent, string name) => Child(parent, name)?.InnerText;
    private static decimal? Number(XmlElement? parent, string name)
    {
        var text = Text(parent, name);
        if (text is null) return null;
        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException("Importe no válido: " + name);
    }
    private static string? JoinNumber(XmlElement node, string a, string b, string c) => Text(node, a) is { } first && Text(node, b) is { } second && Text(node, c) is { } third ? $"{first}-{second}-{third}" : null;
    private static void Walk(XmlElement element, string path, List<SifenTechnicalField> fields)
    {
        foreach (var attr in element.Attributes.OfType<XmlAttribute>()) fields.Add(new(path + "/@" + attr.Name, attr.Value));
        if (!element.ChildNodes.OfType<XmlElement>().Any()) fields.Add(new(path, element.InnerText));
        var counts = new Dictionary<string, int>();
        foreach (var child in element.ChildNodes.OfType<XmlElement>())
        {
            counts.TryGetValue(child.Name, out var index);
            counts[child.Name] = ++index;
            Walk(child, path + "/" + child.Name + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", fields);
        }
    }
}
