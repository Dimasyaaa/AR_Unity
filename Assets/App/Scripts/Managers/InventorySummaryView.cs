using System.Collections.Generic;
using ArInventory.Local;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>Подставляет результаты завершённой описи в готовые элементы сводки.</summary>
public sealed class InventorySummaryView : MonoBehaviour
{
    [SerializeField] private TMP_Text progressText;
    [SerializeField] private GameObject emptyState;
    [SerializeField] private ScrollRect scroll;
    [SerializeField] private InventorySummaryRow rowPrefab;
    [SerializeField] private Button closeButton;

    internal void Bind(int completed, int expected, IReadOnlyList<LocalInventoryBatchSummaryRow> rows, UnityAction close)
    {
        progressText.text = $"Проверено позиций МТР: {completed} из {expected}";
        emptyState.SetActive(rows.Count == 0);

        for (int i = 0; i < rows.Count; i++)
            Instantiate(rowPrefab, scroll.content, false).Bind(i + 1, rows[i]);

        closeButton.onClick.AddListener(close);
        Canvas.ForceUpdateCanvases();
        scroll.StopMovement();
        scroll.verticalNormalizedPosition = 1f;
    }
}
