namespace SifenAPI.Core;

public enum SifenCheckState { NotChecked, Valid, Invalid, Missing, Unsupported, NotConfirmed }

public sealed record SifenValidationCheck(SifenCheckState State, string Description);
public sealed record SifenValidationIssue(string Stage, string Code, string Message,
    string? Path = null, int? Line = null, int? Position = null);
public sealed record SifenTechnicalField(string Path, string Value);
public sealed record SifenParty(string? Ruc, string? Dv, string? Name,
    string? Nature, string? IdentityType, string? IdentityNumber);
public sealed record SifenItem(int Position, string? Code, string? Description,
    string? Unit, decimal? Quantity, decimal? UnitPrice, decimal? Gross,
    decimal? Discount, decimal? GlobalDiscount, decimal? Advance,
    decimal? Total, decimal? VatRate, decimal? TaxableProportion,
    decimal? TaxBase, decimal? Vat, decimal? ExemptBase, decimal? ExchangeRate,
    string? VatAffection, decimal? TotalGuaranies = null, decimal? GlobalAdvance = null,
    decimal? DiscountPercent = null);
public sealed record SifenAssociatedDocument(string? Kind, string? Cdc,
    string? Timbrado, string? Number, string? IssuedOn, string? ConstancyType,
    string? ConstancyNumber, string? ControlNumber);
public sealed record SifenTotals(decimal? Exempt, decimal? Exonerated,
    decimal? Gross5, decimal? Gross10, decimal? OperationTotal,
    decimal? Discount, decimal? GlobalDiscount, decimal? Advances,
    decimal? Rounding, decimal? Total, decimal? Vat5, decimal? Vat10,
    decimal? VatTotal, decimal? TaxBase5, decimal? TaxBase10,
    decimal? TaxBaseTotal, decimal? TotalGuaranies, decimal? RoundingVat5 = null,
    decimal? RoundingVat10 = null, decimal? Commission = null, decimal? CommissionVat = null);
public sealed record SifenParsedDocument(string Version, TipoDocumento Kind,
    string Cdc, SifenParty Issuer, SifenParty Receiver, string? Timbrado,
    string? Establishment, string? PointOfIssue, string? DocumentNumber,
    string? Series, string? IssuedAt, string? Currency, string? ExchangeCondition,
    decimal? ExchangeRate, string? PaymentCondition, string? OperationType,
    string? TaxType, SifenTotals Totals, IReadOnlyList<SifenItem> Items,
    IReadOnlyList<SifenAssociatedDocument> AssociatedDocuments,
    IReadOnlyList<SifenTechnicalField> TechnicalFields);

public sealed record SifenValidationResult(SifenParsedDocument? Document,
    SifenValidationCheck Parsing, SifenValidationCheck Structure,
    SifenValidationCheck Schema, SifenValidationCheck Cdc,
    SifenValidationCheck Signature, SifenValidationCheck CertificateChain,
    SifenValidationCheck Revocation, SifenValidationCheck ExternalStatus,
    IReadOnlyList<SifenValidationIssue> Issues, string? TechnicalSnapshot = null,
    SifenValidationCheck? ProfileSchema = null, SifenValidationCheck? Tax = null)
{
    public bool CanImport => Document is not null &&
        Parsing.State == SifenCheckState.Valid && Structure.State == SifenCheckState.Valid &&
        ProfileSchema?.State == SifenCheckState.Valid && Cdc.State == SifenCheckState.Valid &&
        Signature.State == SifenCheckState.Valid && Tax?.State == SifenCheckState.Valid;

    public bool IsValidDraft => Document is not null &&
        Parsing.State == SifenCheckState.Valid && Structure.State == SifenCheckState.Valid &&
        ProfileSchema?.State == SifenCheckState.Valid && Cdc.State == SifenCheckState.Valid &&
        Signature.State == SifenCheckState.Missing && Tax?.State == SifenCheckState.Valid;
}
