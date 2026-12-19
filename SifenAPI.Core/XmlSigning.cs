using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SifenAPI.Core;

public static class XmlSigning
{
    private static readonly TimeZoneInfo Paraguay = TimeZoneInfo.FindSystemTimeZoneById("America/Asuncion");
    private static readonly XNamespace Ds = SignedXml.XmlDsigNamespaceUrl;

    public static X509Certificate2 LoadPfx(string path, string? password) =>
        X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.EphemeralKeySet);

    public static DocumentoGenerado Sign(DocumentoGenerado document, X509Certificate2 certificate,
        string cscId, string csc, bool production, DateTimeOffset now)
    {
        var draft = SifenDocumentValidator.Validate(Encoding.UTF8.GetBytes(document.Xml));
        if (!draft.IsValidDraft || draft.Document!.Cdc != document.Cdc ||
            cscId.Length is < 1 or > 4 || !cscId.All(char.IsAsciiDigit) ||
            cscId.All(c => c == '0') || csc.Length != 32 || !csc.All(char.IsAsciiLetterOrDigit))
            throw new FormatException("Borrador, identificador CSC o código CSC no válido.");
        var root = XElement.Parse(document.Xml, LoadOptions.PreserveWhitespace);
        var de = root.Element(Invoice.Ns + "DE")!;
        de.Element(Invoice.Ns + "dFecFirma")!.Value = LocalTime(now);
        var signed = SignElement(root, "DE", certificate, now);
        var digest = signed.Element(Ds + "Signature")!.Element(Ds + "SignedInfo")!
            .Element(Ds + "Reference")!.Element(Ds + "DigestValue")!.Value;
        var qr = Qr(draft.Document, digest, cscId, csc, production);
        signed.Add(Invoice.E("gCamFuFD", Invoice.E("dCarQR", qr)));
        var xml = signed.ToString(SaveOptions.DisableFormatting);
        var validation = SifenDocumentValidator.Validate(Encoding.UTF8.GetBytes(xml));
        if (!validation.CanImport) throw new DocumentoInvalidoException(validation);
        return new(document.Cdc, xml, "Firmado", validation);
    }

    public static XElement SignEvent(XElement eventData, long eventId, X509Certificate2 certificate, DateTimeOffset now)
    {
        var wrapper = Invoice.E("rGesEve", Invoice.E("rEve", new XAttribute("Id", eventId),
            Invoice.E("dFecFirma", LocalTime(now)), Invoice.E("dVerFor", 150),
            Invoice.E("gGroupTiEvt", eventData)));
        var signed = SignElement(wrapper, "rEve", certificate, now);
        SifenDocumentValidator.ValidateEvent(Invoice.E("gGroupGesEve", new XElement(signed)));
        return signed;
    }

    private static XElement SignElement(XElement root, string element, X509Certificate2 cert, DateTimeOffset now)
    {
        if (now.UtcDateTime < cert.NotBefore.ToUniversalTime() || now.UtcDateTime > cert.NotAfter.ToUniversalTime())
            throw new CryptographicException("El certificado configurado está fuera de vigencia.");
        using var rsa = cert.GetRSAPrivateKey();
        if (rsa is null || rsa.KeySize < 2048)
            throw new CryptographicException("Se requiere certificado RSA con clave privada de al menos 2048 bits.");
        var xml = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        xml.LoadXml(root.ToString(SaveOptions.DisableFormatting));
        var target = (XmlElement)xml.DocumentElement![element, SifenDocumentValidator.Namespace]!;
        var signed = new SifenDocumentValidator.DeSignedXml(xml, target) { SigningKey = rsa, Resolver = null! };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var reference = new Reference("#" + target.GetAttribute("Id")) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        signed.KeyInfo = new KeyInfo();
        signed.KeyInfo.AddClause(new KeyInfoX509Data(cert));
        signed.ComputeSignature();
        xml.DocumentElement.AppendChild(xml.ImportNode(signed.GetXml(), true));
        return XElement.Parse(xml.OuterXml, LoadOptions.PreserveWhitespace);
    }

    private static string LocalTime(DateTimeOffset now) =>
        TimeZoneInfo.ConvertTime(now, Paraguay).ToString(Invoice.LocalTimeFormat, CultureInfo.InvariantCulture);

    private static string Qr(SifenParsedDocument document, string digest, string cscId, string csc, bool production)
    {
        static string Hex(string value) => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(value));
        var recipient = document.Receiver.Ruc is { } ruc ? $"dRucRec={ruc}" :
            $"dNumIDRec={Uri.EscapeDataString(document.Receiver.IdentityNumber!)}";
        var query = FormattableString.Invariant($"nVersion=150&Id={document.Cdc}&dFeEmiDE={Hex(document.IssuedAt!)}&{recipient}&dTotGralOpe={FiscalMath.F(document.Totals.Total!.Value)}&dTotIVA={FiscalMath.F(document.Totals.VatTotal ?? 0)}&cItems={document.Items.Count}&DigestValue={Hex(digest)}&IdCSC={cscId.PadLeft(4, '0')}");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query + csc)));
        var path = production ? "consultas" : "consultas-test";
        return $"https://ekuatia.set.gov.py/{path}/qr?{query}&cHashQR={hash}";
    }
}
