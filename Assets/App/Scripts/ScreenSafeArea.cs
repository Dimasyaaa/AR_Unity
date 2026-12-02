using UnityEngine;

/// <summary>Передаёт контейнеру безопасную область устройства. Дочерние якоря редактируются в Unity.</summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(RectTransform))]
public sealed class ScreenSafeArea : MonoBehaviour
{
    private RectTransform container;
    private Rect lastArea;
    private Vector2Int lastScreenSize;

    private void OnEnable()
    {
        container = (RectTransform)transform;
        lastScreenSize = Vector2Int.zero;
        Apply();
    }

    private void Update() => Apply();

    private void Apply()
    {
        var size = new Vector2Int(Screen.width, Screen.height);
        Rect area = Screen.safeArea;
        if (size.x <= 0 || size.y <= 0 || (size == lastScreenSize && area == lastArea)) return;

        lastScreenSize = size;
        lastArea = area;
        container.anchorMin = new Vector2(area.xMin / size.x, area.yMin / size.y);
        container.anchorMax = new Vector2(area.xMax / size.x, area.yMax / size.y);
    }
}
