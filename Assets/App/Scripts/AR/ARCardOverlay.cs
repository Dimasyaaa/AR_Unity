using UnityEngine;
using UnityEngine.UI;

/// <summary>Вставляет выбранную AR-карточку в готовый экранный Canvas.</summary>
public sealed class ARCardOverlay : MonoBehaviour
{
    [SerializeField] private Canvas rootCanvas;
    [SerializeField] private Canvas scaleCanvas;
    [SerializeField] private Button decreaseButton;
    [SerializeField] private Button increaseButton;

    private Canvas cardCanvas;
    private RectTransform cardRect;
    private Vector2 lastCanvasSize;
    private Rect lastSafeArea;

    internal GameObject SourcePrefab { get; private set; }

    private void OnEnable() => Canvas.willRenderCanvases += FitCard;
    private void OnDisable() => Canvas.willRenderCanvases -= FitCard;

    internal bool Bind(GameObject prefab, int stackOrder)
    {
        SourcePrefab = prefab;
        GameObject card = Instantiate(prefab, transform, false);
        card.name = prefab.name + " (Overlay)";
        card.transform.localPosition = Vector3.zero;
        card.transform.localRotation = Quaternion.identity;
        card.transform.localScale = Vector3.one;

        cardCanvas = card.GetComponentInChildren<Canvas>(true);
        if (cardCanvas == null)
        {
            Debug.LogError($"[AR Cards] У карточки «{prefab.name}» нет Canvas для экранного режима.");
            return false;
        }

        foreach (var renderer in card.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
        foreach (var collider in card.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
        foreach (var body in card.GetComponentsInChildren<Rigidbody>(true))
        {
            body.isKinematic = true;
            body.detectCollisions = false;
        }
        foreach (var behaviour in card.GetComponents<Behaviour>())
            if (behaviour is not (InventoryChecklistController or ImageCardController or CalculatorController))
                behaviour.enabled = false;
        foreach (var lockButton in card.GetComponentsInChildren<ARPanelLockButton>(true))
            lockButton.gameObject.SetActive(false);

        cardCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        cardCanvas.overrideSorting = true;
        cardCanvas.worldCamera = null;
        cardRect = (RectTransform)cardCanvas.transform;
        cardRect.anchorMin = cardRect.anchorMax = new Vector2(.5f, .5f);
        cardRect.pivot = new Vector2(.5f, .5f);
        cardRect.localRotation = Quaternion.identity;
        cardRect.localScale = Vector3.one;

        decreaseButton.onClick.AddListener(() => SetScale(cardRect.localScale.x - .1f));
        increaseButton.onClick.AddListener(() => SetScale(cardRect.localScale.x + .1f));
        SetStackOrder(stackOrder);
        FitCard();
        return true;
    }

    internal void SetStackOrder(int index)
    {
        int order = 9000 + index * 10;
        rootCanvas.sortingOrder = order;
        cardCanvas.sortingOrder = order + 1;
        scaleCanvas.sortingOrder = order + 2;
    }

    internal void ScaleCard(float factor, bool reset) =>
        SetScale(reset ? 1f : cardRect.localScale.x * factor);

    private void SetScale(float scale) =>
        cardRect.localScale = Vector3.one * Mathf.Clamp(scale, .65f, 1f);

    private void FitCard()
    {
        if (cardRect == null || Screen.width <= 0 || Screen.height <= 0) return;
        Vector2 size = ((RectTransform)transform).rect.size;
        Rect safe = Screen.safeArea;
        if (size.x <= 0 || size.y <= 0 || (size == lastCanvasSize && safe == lastSafeArea)) return;
        lastCanvasSize = size;
        lastSafeArea = safe;

        // Сохраняем раскладку карточки при повороте, в том числе на экранах с вырезом.
        Vector2 units = new Vector2(size.x / Screen.width, size.y / Screen.height);
        Vector2 usable = Vector2.Scale(safe.size, units);
        cardRect.sizeDelta = new Vector2(Mathf.Min(920f, usable.x * .92f), usable.y * .76f);
        cardRect.anchoredPosition = Vector2.Scale(safe.center, units) - size * .5f -
            new Vector2(0f, usable.y * .06f);
    }
}
