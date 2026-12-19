namespace SifenAPI.Core;

// Control formal DNIT. Tributa cubre el caso numérico y PKuatia documenta el sufijo del XSD.
public static class RucIdentifier
{
    public static char ComputeVerificationDigit(string code)
    {
        if (code.Length is < 1 or > 43 || code.Any(c => !char.IsAsciiDigit(c) && c is not (>= 'A' and <= 'D')))
            throw new FormatException("Caracteres fuera del alfabeto de control módulo 11.");

        var sum = 0;
        var i = 0;
        foreach (var character in code.Reverse())
        {
            if (char.IsAsciiDigit(character))
            {
                sum += (character - '0') * (2 + i++ % 10);
                continue;
            }
            sum += character % 10 * (2 + i++ % 10);
            sum += character / 10 * (2 + i++ % 10);
        }
        return (char)('0' + (sum % 11 > 1 ? 11 - sum % 11 : 0));
    }

    public static bool IsValid(string? ruc, char digit) =>
        HasRucFormat(ruc) &&
        ComputeVerificationDigit(ruc!) == digit;

    public static bool HasRucFormat(string? ruc) =>
        ruc is { Length: >= 3 and <= 8 } && ruc[0] is >= '1' and <= '9' &&
        ruc[..^1].All(char.IsAsciiDigit) && (char.IsAsciiDigit(ruc[^1]) || ruc[^1] is >= 'A' and <= 'D');
}

public enum TipoDocumento { Factura = 1, NotaCredito = 5, NotaDebito = 6 }
public enum PerfilXml { Nt010, PaqueteXsd }
