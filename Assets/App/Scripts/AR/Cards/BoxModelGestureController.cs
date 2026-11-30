using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

/// <summary>
/// Перемещает и масштабирует всю карточку с 3D-моделью касанием или мышью.
/// Это позволяет управлять ей так же, как остальными AR-карточками.
/// </summary>
public sealed class BoxModelGestureController : MonoBehaviour
{
    [Header("Настройки жестов")]
    [SerializeField, Min(0.1f)] private float minimumScaleMultiplier = 0.5f;
    [SerializeField, Min(1f)] private float maximumScaleMultiplier = 2.5f;
    [SerializeField, Min(1f)] private float dragThresholdPixels = 12f;
    [SerializeField, Min(1f)] private float raycastDistance = 30f;

    private readonly Dictionary<int, Vector2> pointers = new();
    private readonly Dictionary<int, Vector2> pointerStartPositions = new();
    private static readonly List<RaycastResult> UiRaycastResults = new(8);

    private Transform cardRoot;
    private Camera interactionCamera;
    private Vector3 initialScale;
    private Vector3 dragOffset;
    private Vector3 pinchStartScale;
    private float pinchStartDistance;
    private bool selected;
    private bool pointerMoved;
    private bool pinchActive;
    private bool locked;

    /// <summary>Сообщает карточке заголовка о закреплении или разблокировке.</summary>
    public event Action<string, bool> LockStateChanged;

    /// <summary>Подготавливает всю карточку к управлению жестами.</summary>
    public void Initialize(Transform root, Camera cameraOverride = null)
    {
        cardRoot = root != null ? root : transform;
        interactionCamera = cameraOverride != null ? cameraOverride : Camera.main;
        initialScale = cardRoot.localScale;
        locked = false;

        // На этой карточке ввод обрабатывает данный компонент, чтобы касание
        // не одновременно перемещало объект средствами XR и скрипта.
        XRGrabInteractable xrGrab = cardRoot.GetComponent<XRGrabInteractable>();
        if (xrGrab != null)
            xrGrab.enabled = false;
    }

    /// <summary>Меняет состояние фиксации, вызывается видимой кнопкой в prefab.</summary>
    public void SetCardLocked(bool value)
    {
        if (locked == value)
            return;

        locked = value;
        if (locked)
            ClearActiveGesture();

        Debug.Log($"[3D-карточка] {(locked ? "Карточка закреплена" : "Перемещение и масштабирование карточки разрешены")}");
        LockStateChanged?.Invoke(cardRoot != null ? cardRoot.name : gameObject.name, locked);
    }

    private void Update()
    {
        if (cardRoot == null)
            return;

        if (interactionCamera == null)
            interactionCamera = Camera.main;

        bool touchActive = ProcessTouchscreen();
        if (touchActive || pointers.Count > 0)
        {
            ApplyGesture();
            return;
        }

        ProcessMouse();
    }

    /// <summary>Обрабатывает перетаскивание и масштабирование двумя пальцами.</summary>
    private bool ProcessTouchscreen()
    {
        Touchscreen screen = Touchscreen.current;
        if (screen == null)
            return false;

        bool touchActive = false;
        foreach (TouchControl touch in screen.touches)
        {
            int pointerId = touch.touchId.ReadValue();
            Vector2 position = touch.position.ReadValue();
            if (touch.press.wasPressedThisFrame || touch.press.isPressed || touch.press.wasReleasedThisFrame)
                touchActive = true;

            if (touch.press.wasPressedThisFrame)
                BeginPointer(pointerId, position);

            if (touch.press.isPressed && pointers.ContainsKey(pointerId))
                pointers[pointerId] = position;

            if (touch.press.wasReleasedThisFrame)
                EndPointer(pointerId);
        }

        return touchActive;
    }

    /// <summary>Поддерживает мышь и колесо прокрутки в Unity Game Mode.</summary>
    private void ProcessMouse()
    {
        Mouse mouse = Mouse.current;
        if (mouse == null)
            return;

        const int mousePointerId = -1;
        Vector2 position = mouse.position.ReadValue();
        if (mouse.leftButton.wasPressedThisFrame)
            BeginPointer(mousePointerId, position);

        if (mouse.leftButton.isPressed && pointers.ContainsKey(mousePointerId))
            pointers[mousePointerId] = position;

        if (mouse.leftButton.wasReleasedThisFrame)
            EndPointer(mousePointerId);

        ApplyGesture();

        Vector2 scroll = mouse.scroll.ReadValue();
        if (!locked && Mathf.Abs(scroll.y) > 0.01f && (selected || HitCard(position)))
            ScaleCard(Mathf.Pow(1.1f, scroll.y / 120f), cardRoot.localScale);
    }

    /// <summary>Начинает жест, только если касание попало в эту карточку.</summary>
    private void BeginPointer(int pointerId, Vector2 position)
    {
        if (locked || IsPointerOverUi(pointerId, position))
            return;

        if (pointers.Count == 0)
        {
            if (!HitCard(position))
                return;

            selected = true;
            pointerMoved = false;
            pinchActive = false;
            UpdateDragOffset(position);
        }
        else if (!selected || pointers.Count >= 2 || !HitCard(position))
        {
            return;
        }

        pointers[pointerId] = position;
        pointerStartPositions[pointerId] = position;
    }

    /// <summary>Завершает один указатель и сбрасывает захват после последнего.</summary>
    private void EndPointer(int pointerId)
    {
        if (!pointers.Remove(pointerId))
            return;

        pointerStartPositions.Remove(pointerId);
        if (pointers.Count < 2)
            pinchActive = false;

        if (pointers.Count == 1)
        {
            UpdateDragOffset(pointers.Values.First());
            pointerStartPositions[pointers.Keys.First()] = pointers.Values.First();
            pointerMoved = false;
        }
        else
        {
            selected = false;
            pointerMoved = false;
        }
    }

    /// <summary>Перемещает карточку одним пальцем и масштабирует двумя.</summary>
    private void ApplyGesture()
    {
        if (locked || !selected || pointers.Count == 0)
            return;

        if (pointers.Count >= 2)
        {
            Vector2[] positions = pointers.Values.Take(2).ToArray();
            float distance = Vector2.Distance(positions[0], positions[1]);
            if (distance <= 1f)
                return;

            if (!pinchActive)
            {
                pinchActive = true;
                pinchStartDistance = distance;
                pinchStartScale = cardRoot.localScale;
            }

            if (pinchStartDistance > 1f)
                ScaleCard(distance / pinchStartDistance, pinchStartScale);

            return;
        }

        KeyValuePair<int, Vector2> pointer = pointers.First();
        if (pointerStartPositions.TryGetValue(pointer.Key, out Vector2 start) &&
            Vector2.Distance(start, pointer.Value) > dragThresholdPixels)
            pointerMoved = true;

        if (pointerMoved)
            MoveCard(pointer.Value);
    }

    /// <summary>Проверяет попадание в карточку или в любой её дочерний объект.</summary>
    private bool HitCard(Vector2 screenPosition)
    {
        if (interactionCamera == null)
            return false;

        Ray ray = interactionCamera.ScreenPointToRay(screenPosition);
        RaycastHit[] hits = Physics.RaycastAll(ray, raycastDistance, Physics.DefaultRaycastLayers,
            QueryTriggerInteraction.Ignore);
        Array.Sort(hits, (left, right) => left.distance.CompareTo(right.distance));

        foreach (RaycastHit hit in hits)
        {
            if (hit.transform == cardRoot || hit.transform.IsChildOf(cardRoot))
                return true;

            // Не даём лучу проходить сквозь другую уже размещённую карточку.
            ARPlacedCardMarker otherCard = hit.transform.GetComponentInParent<ARPlacedCardMarker>();
            if (otherCard != null && otherCard.transform != cardRoot)
                return false;
        }

        return false;
    }

    /// <summary>Перемещает корневой объект в плоскости перед камерой без рывка.</summary>
    private void MoveCard(Vector2 screenPosition)
    {
        if (interactionCamera == null)
            return;

        Plane movementPlane = new(interactionCamera.transform.forward, cardRoot.position);
        Ray ray = interactionCamera.ScreenPointToRay(screenPosition);
        if (movementPlane.Raycast(ray, out float distance))
            cardRoot.position = ray.GetPoint(distance) + dragOffset;
    }

    /// <summary>Сохраняет смещение точки касания относительно карточки.</summary>
    private void UpdateDragOffset(Vector2 screenPosition)
    {
        if (interactionCamera == null)
            return;

        Plane movementPlane = new(interactionCamera.transform.forward, cardRoot.position);
        Ray ray = interactionCamera.ScreenPointToRay(screenPosition);
        if (movementPlane.Raycast(ray, out float distance))
            dragOffset = cardRoot.position - ray.GetPoint(distance);
    }

    /// <summary>Ограничивает масштаб карточки относительно исходного размера.</summary>
    private void ScaleCard(float multiplier, Vector3 startScale)
    {
        if (initialScale.sqrMagnitude < 0.000001f)
            return;

        float currentMultiplier = startScale.x / initialScale.x;
        float targetMultiplier = Mathf.Clamp(currentMultiplier * multiplier,
            minimumScaleMultiplier, maximumScaleMultiplier);
        cardRoot.localScale = initialScale * targetMultiplier;
    }

    /// <summary>Сбрасывает выбранный объект при закреплении.</summary>
    private void ClearActiveGesture()
    {
        pointers.Clear();
        pointerStartPositions.Clear();
        selected = false;
        pointerMoved = false;
        pinchActive = false;
    }

    /// <summary>Проверяет UI-лучом, не нажимает ли пользователь кнопку карточки.</summary>
    private static bool IsPointerOverUi(int pointerId, Vector2 screenPosition)
    {
        EventSystem eventSystem = EventSystem.current;
        if (eventSystem == null)
            return false;

        // Выполняем raycast сразу по позиции касания, чтобы результат не зависел от
        // порядка Update у EventSystem и контроллера жестов.
        var pointer = new PointerEventData(eventSystem)
        {
            pointerId = pointerId,
            position = screenPosition
        };

        UiRaycastResults.Clear();
        eventSystem.RaycastAll(pointer, UiRaycastResults);
        return UiRaycastResults.Any(result => result.module is UnityEngine.UI.GraphicRaycaster);
    }
}
