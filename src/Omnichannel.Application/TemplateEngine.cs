using System.Globalization;
using System.Text.RegularExpressions;

namespace Omnichannel.Application;

public static partial class TemplateEngine
{
    public static string Expand(string content, string? customerName, DateTimeOffset date, string? iban) =>
        Variables().Replace(content, match => match.Value switch
        {
            "{Müşteri_Adı}" when !string.IsNullOrWhiteSpace(customerName) => customerName,
            "{Tarih}" => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
            "{IBAN}" when !string.IsNullOrWhiteSpace(iban) => iban,
            _ => match.Value
        });

    public static bool HasUnresolvedVariables(string content) => Variables().IsMatch(content);

    [GeneratedRegex(@"\{(?:Müşteri_Adı|Tarih|IBAN)\}")]
    private static partial Regex Variables();
}
