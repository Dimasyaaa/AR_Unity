using TMPro;
using UnityEngine;

/// <summary>
/// Раскладывает готовые элементы сцены выбора инвентаризации с учётом ориентации и safe area.
/// Сам интерфейс остаётся в сцене; компонент меняет только якоря и параметры отображения текста.
/// </summary>
[RequireComponent(typeof(RectTransform))]
public sealed class ResponsiveInventorySelection : MonoBehaviour
{
    private RectTransform canvasRect;
    private Vector2Int lastScreenSize;
    private Vector2Int lastCanvasSize;
    private Rect lastSafeArea;
    private bool lastPortrait;

    private void Awake()
    {
        canvasRect = (RectTransform)transform;
        ApplyLayout();
    }

    private void OnEnable() => ApplyLayout();

    private void Update()
    {
        if (canvasRect == null)
            return;

        Vector2Int canvasSize = new Vector2Int(
            Mathf.RoundToInt(canvasRect.rect.width),
            Mathf.RoundToInt(canvasRect.rect.height));
        bool portrait = canvasSize.y >= canvasSize.x;

        if (lastScreenSize.x != Screen.width || lastScreenSize.y != Screen.height ||
            lastCanvasSize != canvasSize || lastSafeArea != Screen.safeArea || lastPortrait != portrait)
            ApplyLayout();
    }

    private void ApplyLayout()
    {
        if (canvasRect == null || canvasRect.rect.width <= 0 || canvasRect.rect.height <= 0 ||
            Screen.width <= 0 || Screen.height <= 0)
            return;

        Rect safeArea = Screen.safeArea;
        Vector2 safeMin = new Vector2(safeArea.xMin / Screen.width, safeArea.yMin / Screen.height);
        Vector2 safeMax = new Vector2(safeArea.xMax / Screen.width, safeArea.yMax / Screen.height);
        bool portrait = canvasRect.rect.height >= canvasRect.rect.width;

        // Фон покрывает экран, остальное размещается внутри безопасной зоны устройства.
        SetRect("Panel", 0f, 1f, 0f, 1f, Vector2.zero, Vector2.one);

        if (portrait)
        {
            SetRect("ScreenTitle", .06f, .86f, .89f, .97f, safeMin, safeMax);
            SetRect("StatusText", .07f, .93f, .80f, .885f, safeMin, safeMax);
            SetRect("AssignmentScroll", .045f, .955f, .415f, .79f, safeMin, safeMax);
            SetRect("HistoryScroll", .045f, .955f, .185f, .395f, safeMin, safeMax);
            SetRect("StartInventoryButton", .07f, .93f, .095f, .16f, safeMin, safeMax);
            SetRect("BackToMenuButton", .07f, .93f, .025f, .09f, safeMin, safeMax);
        }
        else
        {
            SetRect("ScreenTitle", .12f, .88f, .89f, .97f, safeMin, safeMax);
            SetRect("StatusText", .08f, .92f, .81f, .875f, safeMin, safeMax);
            SetRect("AssignmentScroll", .045f, .575f, .22f, .79f, safeMin, safeMax);
            SetRect("HistoryScroll", .605f, .955f, .22f, .79f, safeMin, safeMax);
            SetRect("StartInventoryButton", .09f, .485f, .075f, .16f, safeMin, safeMax);
            SetRect("BackToMenuButton", .515f, .91f, .075f, .16f, safeMin, safeMax);
        }

        SetRect("HelpButton", portrait ? .88f : .91f, .97f, .90f, .965f, safeMin, safeMax);
        ConfigureText("ScreenTitle", portrait ? 54f : 48f, true);
        ConfigureText("StatusText", portrait ? 34f : 29f, true);
        ConfigureText("AssignmentText", portrait ? 37f : 32f, false);
        ConfigureText("HistoryText", portrait ? 36f : 32f, false);
        ConfigureText("StartInventoryButton", portrait ? 44f : 35f, true);
        ConfigureText("BackToMenuButton", portrait ? 44f : 35f, true);

        lastScreenSize = new Vector2Int(Screen.width, Screen.height);
        lastCanvasSize = new Vector2Int(
            Mathf.RoundToInt(canvasRect.rect.width), Mathf.RoundToInt(canvasRect.rect.height));
        lastSafeArea = safeArea;
        lastPortrait = portrait;
    }

    private void SetRect(string objectName, float left, float right, float bottom, float top,
        Vector2 safeMin, Vector2 safeMax)
    {
        Transform item = FindChild(transform, objectName);
        if (!(item is RectTransform rect))
            return;

        rect.anchorMin = new Vector2(
            Mathf.Lerp(safeMin.x, safeMax.x, left),
            Mathf.Lerp(safeMin.y, safeMax.y, bottom));
        rect.anchorMax = new Vector2(
            Mathf.Lerp(safeMin.x, safeMax.x, right),
            Mathf.Lerp(safeMin.y, safeMax.y, top));
        rect.pivot = new Vector2(.5f, .5f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private void ConfigureText(string objectName, float size, bool fit)
    {
        Transform item = FindChild(transform, objectName);
        if (item == null)
            return;

        foreach (TMP_Text text in item.GetComponentsInChildren<TMP_Text>(true))
        {
            // Списки растут через Content Size Fitter, поэтому шрифт в них не уменьшается.
            text.enableAutoSizing = fit;
            text.fontSize = size;
            text.fontSizeMin = size * .72f;
            text.fontSizeMax = size;
            text.alignment = fit ? TextAlignmentOptions.Center : TextAlignmentOptions.TopLeft;
            text.textWrappingMode = TextWrappingModes.Normal;
            text.overflowMode = fit ? TextOverflowModes.Ellipsis : TextOverflowModes.Overflow;
            text.raycastTarget = false;
        }
    }

    private static Transform FindChild(Transform root, string objectName)
    {
        foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            if (child != root && child.name == objectName)
                return child;
        return null;
    }
}
