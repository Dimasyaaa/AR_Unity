using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.EnhancedTouch;
using UnityEngine.UI;
using FingerTouch = UnityEngine.InputSystem.EnhancedTouch.Touch;

/// <summary>Управление размещённой моделью через Input System.</summary>
public sealed class BoxModelGestureController : MonoBehaviour
{
    [SerializeField] private Transform modelRoot;
    [SerializeField] private BoxCollider modelCollider;
    [SerializeField, Min(.1f)] private float minimumScaleMultiplier = .5f;
    [SerializeField, Min(1f)] private float maximumScaleMultiplier = 2.5f;
    [SerializeField, Min(1f)] private float dragThresholdPixels = 12f;
    [SerializeField, Min(1f)] private float raycastDistance = 30f;

    private readonly List<RaycastResult> uiHits = new(8);
    private Camera interactionCamera;
    private ButtonControl mouseButton;
    private int? primaryTouchId;
    private int? secondaryTouchId;
    private Vector2 gestureStart;
    private Quaternion rotationStart;
    private Plane movementPlane;
    private Vector3 dragOffset;
    private Vector2 pinchVector;
    private float pinchScale;
    private bool dragging;

    internal bool IsLocked { get; private set; }

    private void OnEnable() => EnhancedTouchSupport.Enable();

    private void OnDisable()
    {
        ResetGesture();
        EnhancedTouchSupport.Disable();
    }

    internal void SetCardLocked(bool value)
    {
        IsLocked = value;
        ResetGesture();
    }

    internal bool TryScale(float multiplier, bool reset = false)
    {
        if (IsLocked || modelRoot == null || modelCollider == null || !modelCollider.enabled)
            return false;

        SetModelScale(reset ? 1f : modelRoot.localScale.x * multiplier);
        return true;
    }

    private void Update()
    {
        if (IsLocked || modelCollider == null || !modelCollider.enabled ||
            VoiceHelpController.IsOpen || ARCardModeSelector.ActiveDialog != null ||
            (InventoryReportCapture.Active != null && !InventoryReportCapture.Active.IsCameraOpen))
        {
            ResetGesture();
            return;
        }

        if (interactionCamera == null)
            interactionCamera = Camera.main;
        if (interactionCamera == null)
            return;

        if (FingerTouch.activeTouches.Count > 0)
        {
            mouseButton = null;
            UpdateTouch();
        }
        else
        {
            primaryTouchId = null;
            secondaryTouchId = null;
            UpdateMouse();
        }
    }

    private void UpdateTouch()
    {
        var touches = FingerTouch.activeTouches;
        FingerTouch? primary = null;
        FingerTouch? secondary = null;
        foreach (FingerTouch touch in touches)
        {
            if (!touch.inProgress) continue;
            if (touch.touchId == primaryTouchId) primary = touch;
            if (touch.touchId == secondaryTouchId) secondary = touch;
        }

        // После щипка оставшийся палец продолжает перенос без скачка.
        if (!primary.HasValue || (!secondary.HasValue && secondaryTouchId.HasValue))
        {
            primary ??= secondary;
            primaryTouchId = primary?.touchId;
            secondaryTouchId = null;
            secondary = null;
            if (primary.HasValue)
                BeginDrag(primary.Value.screenPosition);
        }

        foreach (FingerTouch touch in touches)
        {
            if (touch.phase != UnityEngine.InputSystem.TouchPhase.Began ||
                touch.touchId == primaryTouchId || touch.touchId == secondaryTouchId)
                continue;
            if (IsOverControl(touch.touchId, touch.screenPosition))
                continue;

            if (!primary.HasValue)
            {
                if (!HitModel(touch.screenPosition)) continue;
                primary = touch;
                primaryTouchId = touch.touchId;
                BeginDrag(touch.screenPosition);
            }
            else if (!secondary.HasValue)
            {
                secondary = touch;
                secondaryTouchId = touch.touchId;
                pinchVector = touch.screenPosition - primary.Value.screenPosition;
                pinchScale = modelRoot.localScale.x;
                rotationStart = modelRoot.localRotation;
            }
        }

        if (!primary.HasValue)
            return;

        Vector2 position = primary.Value.screenPosition;
        if (!secondary.HasValue)
        {
            Drag(position);
            return;
        }

        Vector2 currentVector = secondary.Value.screenPosition - position;
        if (currentVector.sqrMagnitude < 4f || pinchVector.sqrMagnitude < 4f)
            return;

        SetModelScale(pinchScale * currentVector.magnitude / pinchVector.magnitude);
        modelRoot.localRotation = rotationStart *
            Quaternion.AngleAxis(-Vector2.SignedAngle(pinchVector, currentVector), Vector3.up);
    }

    private void UpdateMouse()
    {
        Mouse mouse = Mouse.current;
        if (mouse == null) return;

        Vector2 position = mouse.position.ReadValue();
        ButtonControl pressed = mouse.leftButton.wasPressedThisFrame ? mouse.leftButton :
            mouse.rightButton.wasPressedThisFrame ? mouse.rightButton : null;
        if (mouseButton == null && pressed != null && !IsOverControl(-1, position) && HitModel(position))
        {
            mouseButton = pressed;
            BeginDrag(position);
            rotationStart = modelRoot.localRotation;
        }

        if (mouseButton != null)
        {
            if (!mouseButton.isPressed)
                mouseButton = null;
            else if (mouseButton == mouse.leftButton)
                Drag(position);
            else
                modelRoot.localRotation = rotationStart * Quaternion.AngleAxis(
                    (position.x - gestureStart.x) * .35f, Vector3.up);
        }

        float scroll = mouse.scroll.ReadValue().y;
        if (Mathf.Abs(scroll) > .01f && !IsOverControl(-1, position) && HitModel(position))
        {
            float steps = Mathf.Abs(scroll) >= 120f ? scroll / 120f : Mathf.Clamp(scroll, -4f, 4f);
            TryScale(Mathf.Pow(1.12f, steps));
        }
    }

    private void BeginDrag(Vector2 position)
    {
        gestureStart = position;
        dragging = false;
        movementPlane = new Plane(interactionCamera.transform.forward, transform.position);
        Ray ray = interactionCamera.ScreenPointToRay(position);
        dragOffset = movementPlane.Raycast(ray, out float distance)
            ? transform.position - ray.GetPoint(distance)
            : Vector3.zero;
    }

    private void Drag(Vector2 position)
    {
        dragging |= (position - gestureStart).sqrMagnitude >= dragThresholdPixels * dragThresholdPixels;
        Ray ray = interactionCamera.ScreenPointToRay(position);
        if (dragging && movementPlane.Raycast(ray, out float distance))
            transform.position = ray.GetPoint(distance) + dragOffset;
    }

    private bool HitModel(Vector2 position)
    {
        // Transform был изменён жестом в этом же кадре. Луч должен видеть текущий коллайдер.
        Physics.SyncTransforms();
        Ray ray = interactionCamera.ScreenPointToRay(position);
        if (!modelCollider.Raycast(ray, out RaycastHit modelHit, raycastDistance))
            return false;

        foreach (RaycastHit hit in Physics.RaycastAll(ray, modelHit.distance, Physics.DefaultRaycastLayers,
                     QueryTriggerInteraction.Ignore))
        {
            ARPlacedCardMarker marker = hit.collider.GetComponentInParent<ARPlacedCardMarker>();
            if (marker != null && marker.transform != transform)
                return false;
        }
        return true;
    }

    private bool IsOverControl(int pointerId, Vector2 position)
    {
        EventSystem eventSystem = EventSystem.current;
        if (eventSystem == null)
            return false;

        var pointer = new PointerEventData(eventSystem) { pointerId = pointerId, position = position };
        eventSystem.RaycastAll(pointer, uiHits);
        foreach (RaycastResult hit in uiHits)
        {
            if (hit.module is GraphicRaycaster &&
                (ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit.gameObject) != null ||
                 ExecuteEvents.GetEventHandler<IDragHandler>(hit.gameObject) != null))
                return true;
        }
        return false;
    }

    private void SetModelScale(float scale) =>
        modelRoot.localScale = Vector3.one * Mathf.Clamp(scale, minimumScaleMultiplier, maximumScaleMultiplier);

    private void ResetGesture()
    {
        primaryTouchId = null;
        secondaryTouchId = null;
        mouseButton = null;
        dragging = false;
    }
}
