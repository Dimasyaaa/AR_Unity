using System;
using System.Globalization;

namespace ArInventory.Local
{
    /// <summary>Читает действующие этикетки предприятия и короткие QR приложения.</summary>
    public static class InventoryQr
    {
        public static string PendingCode(string materialCode) => materialCode.Trim().ToUpperInvariant() + "#?";

        public static bool NeedsScannedQuantity(string code) =>
            code != null && code.EndsWith("#?", StringComparison.Ordinal);

        public static bool TryParse(string value, out string materialCode, out int quantity)
        {
            materialCode = string.Empty;
            quantity = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;

            var parts = value.Trim().Split('#');
            int offset;
            if (parts.Length == 2)
                offset = 0;
            else if (parts.Length == 5 && parts[0].Equals("lcul", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(parts[1]) && !string.IsNullOrWhiteSpace(parts[4]))
                offset = 2;
            else
                return false;

            string code = parts[offset].Trim();
            if (code.Length == 0 || code.Length > 100 ||
                Array.Exists(code.ToCharArray(), char.IsControl) ||
                !int.TryParse(parts[offset + 1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
                parsed < 1 || parsed > 100000)
                return false;

            materialCode = code;
            quantity = parsed;
            return true;
        }
    }
}
