using UnityEngine;
using UnityEngine.UI;

/// <summary>Вставляет выбранную AR-карточку в готовый экранный Canvas.</summary>
public sealed class ARCardOverlay : MonoBehaviour
{
    [SerializeField] private Canvas rootCanvas;
    [SerializeField] private Canvas scaleCanvas;
    [SerializeField] private RectTransform cardSlot;
    [SerializeField] private Button decreaseButton;
    [SerializeField] private Button increaseButton;

    private Canvas cardCanvas;
    private RectTransform cardRect;

    internal GameObject SourcePrefab { get; private set; }

    private void OnEnable() => Canvas.willRenderCanvases += MatchCardSlot;
    private void OnDisable() => Canvas.willRenderCanvases -= MatchCardSlot;

    internal bool Bind(GameObject prefab, int stackOrder)
    {
        SourcePrefab = prefab;
        GameObject card = Instantiate(prefab, cardSlot, false);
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
        cardRect.anchoredPosition3D = Vector3.zero;
        cardRect.localRotation = Quaternion.identity;
        cardRect.localScale = Vector3.one;

        decreaseButton.onClick.AddListener(() => SetScale(cardRect.localScale.x - .1f));
        increaseButton.onClick.AddListener(() => SetScale(cardRect.localScale.x + .1f));
        SetStackOrder(stackOrder);
        MatchCardSlot();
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

    private void MatchCardSlot()
    {
        // У мирового префаба обычный Transform в корне, поэтому Canvas берёт размер у слота.
        if (cardRect != null && cardRect.sizeDelta != cardSlot.rect.size)
            cardRect.sizeDelta = cardSlot.rect.size;
    }
}
