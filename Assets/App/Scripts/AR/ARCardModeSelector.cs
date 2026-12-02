using System.Collections.Generic;
using UnityEngine;

/// <summary>Открывает подготовленный диалог и управляет экземплярами экранных AR-карточек.</summary>
[DisallowMultipleComponent]
public sealed class ARCardModeSelector : MonoBehaviour
{
    [SerializeField] private ARCardModeDialog dialogPrefab;
    [SerializeField] private ARCardOverlay overlayPrefab;

    private const int MaximumOverlays = 3;
    private static ARCardModeSelector instance;
    private static ARCardModeDialog dialog;
    private static readonly List<ARCardOverlay> Overlays = new();

    internal static Transform ActiveDialog => dialog != null ? dialog.transform : null;

    private void Awake() => instance = this;

    private void OnDestroy()
    {
        if (instance == this)
            instance = null;
    }

    public static bool HasOverlay(GameObject prefab)
    {
        Overlays.RemoveAll(item => item == null);
        return Overlays.Exists(item => item.SourcePrefab == prefab);
    }

    public static void Show(GameObject prefab)
    {
        if (prefab == null)
        {
            Debug.LogError("[AR Cards] Префаб карточки не назначен.");
            return;
        }

        if (prefab.GetComponentInChildren<BoxModelsCardController>(true) != null)
        {
            if (!ARCardSpawnUtility.IsCardAlreadyPresent(prefab))
                ARCardSpawnUtility.SelectForPlacement(prefab);
            return;
        }

        if (instance == null || instance.dialogPrefab == null || instance.overlayPrefab == null)
        {
            Debug.LogError("[AR Cards] В сцене не назначены префабы выбора режима и экранной карточки.");
            return;
        }

        CloseDialog();
        dialog = Instantiate(instance.dialogPrefab);
        dialog.Bind($"Как показать: {GetDisplayName(prefab)}?", () =>
        {
            CloseDialog();
            ARCardSpawnUtility.DisablePlacement();
            ShowOverlay(prefab);
        }, () =>
        {
            CloseDialog();
            ARCardSpawnUtility.SelectForPlacement(prefab);
        }, CloseDialog);
    }

    private static void ShowOverlay(GameObject prefab)
    {
        if (ARCardSpawnUtility.IsCardAlreadyPresent(prefab))
        {
            Debug.LogWarning($"[AR Cards] «{GetDisplayName(prefab)}» уже открыто.");
            return;
        }
        if (Overlays.Count >= MaximumOverlays)
        {
            Debug.LogWarning("[AR Cards] Уже открыты три экранные карточки. Закройте одну, чтобы открыть ещё.");
            return;
        }

        ARCardOverlay overlay = Instantiate(instance.overlayPrefab);
        if (!overlay.Bind(prefab, Overlays.Count))
        {
            Destroy(overlay.gameObject);
            return;
        }

        Overlays.Add(overlay);
    }

    internal static bool TryScaleOverlay(Transform card, float factor, bool reset)
    {
        if (card.parent == null || !card.parent.TryGetComponent(out ARCardOverlay overlay))
            return false;

        overlay.ScaleCard(factor, reset);
        return true;
    }

    public static void CloseCard(GameObject card)
    {
        if (card == null) return;
        Transform parent = card.transform.parent;
        if (parent == null || !parent.TryGetComponent(out ARCardOverlay overlay))
        {
            Destroy(card);
            return;
        }

        Overlays.Remove(overlay);
        Overlays.RemoveAll(item => item == null);
        Destroy(overlay.gameObject);
        for (int i = 0; i < Overlays.Count; i++)
            Overlays[i].SetStackOrder(i);
    }

    internal static void CloseDialog()
    {
        if (dialog != null)
        {
            dialog.gameObject.SetActive(false);
            Destroy(dialog.gameObject);
        }
        dialog = null;
    }

    private static string GetDisplayName(GameObject prefab)
    {
        if (prefab.GetComponent<InventoryChecklistController>() != null) return "инвентаризацию";
        if (prefab.GetComponent<ImageCardController>() != null) return "содержимое коробки";
        if (prefab.GetComponent<CalculatorController>() != null) return "калькулятор";
        return prefab.name;
    }
}
