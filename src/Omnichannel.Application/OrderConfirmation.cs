using System.Globalization;
using System.Text;

namespace Omnichannel.Application;

public sealed record OrderConfirmationLine(string ProductName, int Quantity, decimal UnitPrice);

public static class OrderConfirmation
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("tr-TR");
    private const int DetailBudgetBytes = 800;

    public static string Render(Guid orderId, decimal total, IReadOnlyList<OrderConfirmationLine> lines)
    {
        var reference = orderId.ToString("N")[..8].ToUpperInvariant();
        var message = new StringBuilder($"Sipariş Onay ve Detay\nSipariş no: {reference}");
        var bytesUsed = Encoding.UTF8.GetByteCount(message.ToString());
        var included = 0;
        foreach (var item in lines)
        {
            var product = item.ProductName.Replace('\r', ' ').Replace('\n', ' ');
            var line = $"\n- {product} x {item.Quantity}: {FormatAmount(item.Quantity * item.UnitPrice)}";
            var bytes = Encoding.UTF8.GetByteCount(line);
            if (bytesUsed + bytes > DetailBudgetBytes)
                break;
            message.Append(line);
            bytesUsed += bytes;
            included++;
        }
        if (included < lines.Count)
            message.Append($"\nDiğer kalemler: {lines.Count - included}");
        return message.Append($"\nToplam: {FormatAmount(total)}").ToString();
    }

    private static string FormatAmount(decimal amount) => amount.ToString("N2", Culture) + " TL";
}
