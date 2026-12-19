using System.Globalization;

namespace SifenAPI.Core;

internal static class FiscalMath
{
    internal sealed record Line(decimal Bruto, decimal Neto, decimal Base, decimal Iva, decimal BaseExenta,
        decimal DescuentoGlobal, decimal? Guaranies);

    internal static decimal R(decimal value) => decimal.Round(value, 8, MidpointRounding.AwayFromZero);
    internal static string F(decimal value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    // MT150 EA008, NT001 y NT013. Los precios y las reducciones incluyen impuestos.
    internal static Line Calculate(decimal quantity, decimal price, decimal discount, decimal globalPercent,
        decimal advance, decimal globalAdvance, int category, decimal rate, decimal proportion, decimal? exchange)
    {
        if (quantity <= 0 || price < 0 || discount < 0 || advance < 0 || globalAdvance < 0 ||
            globalPercent is < 0 or > 100 || exchange is <= 0)
            throw new FormatException("Cantidad, precio, reducciones o tipo de cambio fuera del rango admitido.");
        if (category is < 1 or > 4 || (category, rate, proportion) switch
            {
                (1, 5 or 10, 100) => false,
                (4, 5 or 10, > 0 and < 100) => false,
                (2 or 3, 0, 0) => false,
                _ => true
            })
            throw new FormatException("Afectación, tasa o proporción de IVA incompatible.");
        var global = R(price * globalPercent / 100);
        var netPrice = price - discount - global - advance - globalAdvance;
        if (netPrice < 0) throw new FormatException("Las reducciones unitarias superan el precio.");
        var total = R(quantity * netPrice);
        var divisor = 10000 + rate * proportion;
        var taxBase = R(100 * total * proportion / divisor);
        var exemptBase = category == 4 ? R(100 * total * (100 - proportion) / divisor) : 0;
        return new(R(quantity * price), total, taxBase, R(taxBase * rate / 100), exemptBase,
            global, exchange is { } fx ? R(total * fx) : null);
    }

    internal static string? Validate(SifenParsedDocument document)
    {
        try
        {
            if (document.TaxType != "1" || document.Items.Count == 0)
                return "Validación fiscal disponible para documentos con IVA y detalle de ítems.";

            decimal? Field(string name) => document.TechnicalFields.SingleOrDefault(
                f => f.Path == $"/rDE/DE/gTotSub[1]/{name}[1]") is { } f
                ? decimal.Parse(f.Value, CultureInfo.InvariantCulture) : null;
            var globalPercent = Field("dPorcDescTotal") ?? 0;
            var usesItemExchange = document.Currency != "PYG" && document.ExchangeCondition == "2";
            var usesGlobalExchange = document.Currency != "PYG" && document.ExchangeCondition == "1";
            if (document.Currency == "PYG" ? document.ExchangeCondition is not null || document.ExchangeRate is not null :
                !usesGlobalExchange && !usesItemExchange ||
                (usesGlobalExchange ? document.ExchangeRate is null or <= 0 : document.ExchangeRate is not null))
                return "Modalidad de cambio incompatible con la moneda.";

            foreach (var item in document.Items)
            {
                var qty = item.Quantity ?? throw new FormatException("Falta cantidad.");
                var price = item.UnitPrice ?? throw new FormatException("Falta precio unitario.");
                var category = int.Parse(item.VatAffection ?? "0", CultureInfo.InvariantCulture);
                var expected = Calculate(qty, price, item.Discount ?? 0, globalPercent, item.Advance ?? 0,
                    item.GlobalAdvance ?? 0, category, item.VatRate ?? -1, item.TaxableProportion ?? -1, item.ExchangeRate);
                if (item.Discount is > 0 && (item.DiscountPercent is null ||
                    Math.Abs(item.DiscountPercent.Value - R(100 * item.Discount.Value / price)) > 0.8m))
                    return $"Ítem {item.Position}. Falta el porcentaje de descuento particular o es incoherente.";
                if (usesItemExchange != item.ExchangeRate.HasValue || item.Gross != expected.Bruto ||
                    item.Total != expected.Neto || item.TaxBase != expected.Base || item.Vat != expected.Iva ||
                    item.ExemptBase != expected.BaseExenta || (item.GlobalDiscount ?? 0) != expected.DescuentoGlobal ||
                    item.TotalGuaranies != expected.Guaranies)
                    return $"Ítem {item.Position}. Bruto, neto, base, IVA, descuento global o cambio incoherente.";
            }

            var t = document.Totals;
            var lines = document.Items;
            decimal Sum(Func<SifenItem, decimal> value) => lines.Sum(value);
            decimal TaxableGross(SifenItem line) => line.VatAffection == "4"
                ? line.TaxBase!.Value + line.Vat!.Value : line.Total!.Value;
            decimal At(decimal rate, Func<SifenItem, decimal> select) => lines.Where(x => x.VatRate == rate).Sum(select);
            var exempt = Sum(x => x.VatAffection == "3" ? x.Total!.Value : x.ExemptBase!.Value);
            var exonerated = Sum(x => x.VatAffection == "2" ? x.Total!.Value : 0);
            var gross5 = At(5, TaxableGross);
            var gross10 = At(10, TaxableGross);
            var vat5 = At(5, x => x.Vat!.Value);
            var vat10 = At(10, x => x.Vat!.Value);
            var base5 = At(5, x => x.TaxBase!.Value);
            var base10 = At(10, x => x.TaxBase!.Value);
            var discount = R(Sum(x => (x.Discount ?? 0) * x.Quantity!.Value));
            var globalDiscount = R(Sum(x => (x.GlobalDiscount ?? 0) * x.Quantity!.Value));
            var advance = R(Sum(x => (x.Advance ?? 0) * x.Quantity!.Value));
            var globalAdvance = R(Sum(x => (x.GlobalAdvance ?? 0) * x.Quantity!.Value));
            var operation = exempt + exonerated + gross5 + gross10;
            var rounding = t.Rounding ?? 0;
            var commission = t.Commission ?? 0;
            if ((t.Exempt ?? 0) != exempt || (t.Exonerated ?? 0) != exonerated ||
                (t.Gross5 ?? 0) != gross5 || (t.Gross10 ?? 0) != gross10 ||
                t.OperationTotal != operation || t.Total != operation - rounding + commission ||
                (t.Vat5 ?? 0) != vat5 || (t.Vat10 ?? 0) != vat10 ||
                (t.TaxBase5 ?? 0) != base5 || (t.TaxBase10 ?? 0) != base10 || (t.TaxBaseTotal ?? 0) != base5 + base10 ||
                t.Discount != discount || t.GlobalDiscount != globalDiscount || Field("dDescTotal") != discount + globalDiscount ||
                Field("dTotAntItem") != advance || Field("dTotAnt") != globalAdvance || t.Advances != advance + globalAdvance)
                return "Los subtotales, reducciones, impuestos o bases no coinciden con el detalle.";

            var adjustment = RoundingTax(rounding, document.Currency!, operation, vat5, vat10, usesItemExchange);
            var commissionVat = R(commission / 11);
            if ((t.RoundingVat5 ?? 0) != adjustment.Vat5 || (t.RoundingVat10 ?? 0) != adjustment.Vat10 ||
                (t.CommissionVat ?? 0) != commissionVat ||
                (t.VatTotal ?? 0) != vat5 + vat10 - adjustment.Vat5 - adjustment.Vat10 + commissionVat)
                return "El IVA de redondeo, el IVA de comisión o el IVA total es incoherente.";
            if (usesItemExchange && (commission != 0 || t.TotalGuaranies != Sum(x => x.TotalGuaranies!.Value)) ||
                usesGlobalExchange && t.TotalGuaranies != R(t.Total!.Value * document.ExchangeRate!.Value) ||
                document.Currency == "PYG" && t.TotalGuaranies is not null)
                return "El equivalente en guaraníes no coincide con el cambio declarado.";
            return null;
        }
        catch (FormatException e) { return e.Message; }
        catch (OverflowException) { return "Los importes exceden la precisión admitida."; }
    }

    internal static (decimal Vat5, decimal Vat10) RoundingTax(decimal rounding, string currency,
        decimal total, decimal vat5, decimal vat10, bool itemExchange)
    {
        if (rounding < 0 || rounding > total ||
            rounding != 0 && (itemExchange || vat5 > 0 && vat10 > 0 ||
                (currency == "PYG" ? rounding != total % 50 : rounding > 0.5m)))
            throw new FormatException("Redondeo fuera del perfil admitido para esta moneda, cambio o combinación de tasas.");
        var tax5 = vat5 == 0 ? 0 : R(rounding / 21);
        var tax10 = vat10 == 0 ? 0 : R(rounding / 11);
        if (tax5 > vat5 || tax10 > vat10)
            throw new FormatException("El IVA de redondeo supera el IVA de la operación.");
        return (tax5, tax10);
    }
}
