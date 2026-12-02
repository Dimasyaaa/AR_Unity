using UnityEngine;

/// <summary>Выбирает один из двух макетов, сохранённых в Animator.</summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(Animator))]
public sealed class ScreenOrientationLayout : MonoBehaviour
{
    private static readonly int Portrait = Animator.StringToHash("Portrait");

    [SerializeField] private RectTransform screen;
    private Animator animator;

    private void OnEnable()
    {
        animator = GetComponent<Animator>();
        Canvas.preWillRenderCanvases += SelectLayout;
    }

    private void OnDisable() => Canvas.preWillRenderCanvases -= SelectLayout;

    private void SelectLayout()
    {
        if (screen == null || !animator.isInitialized) return;
        Rect bounds = screen.rect;
        if (bounds.width <= 0f || bounds.height <= 0f) return;

        bool portrait = bounds.height >= bounds.width;
        if (animator.GetBool(Portrait) == portrait) return;
        animator.SetBool(Portrait, portrait);
        animator.Update(0f);
    }
}
