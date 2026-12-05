using System.Globalization;
using ArInventory.Local;
using TMPro;
using UnityEngine;

/// <summary>Отображает учётное и фактическое количество по позиции МТР.</summary>
public sealed class InventorySummaryRow : MonoBehaviour
{
    [SerializeField] private TMP_Text itemTitle;
    [SerializeField] private TMP_Text qrText;
    [SerializeField] private TMP_Text expectedText;
    [SerializeField] private TMP_Text actualText;
    [SerializeField] private TMP_Text statusText;

    [SerializeField] private Color presentColor = new(.27f, .84f, .60f);
    [SerializeField] private Color partialColor = new(.96f, .78f, .37f);
    [SerializeField] private Color missingColor = new(1f, .47f, .47f);

    internal void Bind(int number, LocalInventoryBatchSummaryRow row)
    {
        string title = string.IsNullOrWhiteSpace(row.itemName) ? row.boxTitle : row.itemName;
        itemTitle.text = $"{number:00}. {title}";
        qrText.text = $"QR: {row.qrCode}";
        expectedText.text = row.expectedQuantity.ToString(CultureInfo.CurrentCulture);
        actualText.text = row.actualQuantity.ToString(CultureInfo.CurrentCulture);
        statusText.text = row.status;
        statusText.color = row.status switch
        {
            "Нехватка" => missingColor,
            "Излишек" => partialColor,
            _ => presentColor
        };
    }
}
