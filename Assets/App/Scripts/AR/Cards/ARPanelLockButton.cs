using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

/// <summary>
/// Закрепляет AR-карточку на месте и повторно разрешает её перемещение по нажатию.
/// Компонент ставится на заранее созданную в префабе кнопку.
/// </summary>
public sealed class ARPanelLockButton : MonoBehaviour
{
    private XRGrabInteractable grab;
    private BoxModelGestureController modelGestureController;
    private TextMeshProUGUI label;
    private bool locked;
    internal bool CanLock =>
        GetComponentInParent<BoxModelGestureController>() != null || GetComponentInParent<XRGrabInteractable>() != null;

    private void Awake()
    {
        grab = GetComponentInParent<XRGrabInteractable>();
        modelGestureController = GetComponentInParent<BoxModelGestureController>();
        label = GetComponentInChildren<TextMeshProUGUI>(true);
        GetComponent<Button>()?.onClick.AddListener(ToggleLock);
        RefreshLabel();
    }

    public void ToggleLock() => SetLocked(!locked);

    internal void SetLocked(bool value)
    {
        // Для карточки GLB переключаем жесты корневого объекта.
        if (modelGestureController == null)
            modelGestureController = GetComponentInParent<BoxModelGestureController>();

        if (modelGestureController != null)
        {
            locked = value;
            modelGestureController.SetCardLocked(locked);
            RefreshLabel();
            return;
        }

        // На остальных карточках блокируем штатный XR-захват.
        if (grab == null) grab = GetComponentInParent<XRGrabInteractable>();
        locked = value;
        if (grab != null) grab.enabled = !locked;
        RefreshLabel();
    }

    private void RefreshLabel()
    {
        if (label != null)
            label.text = !locked ? "Закрепить" : modelGestureController != null ? "Открепить" : "Переместить";
    }
}
