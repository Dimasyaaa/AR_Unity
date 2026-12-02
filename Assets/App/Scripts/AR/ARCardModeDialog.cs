using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>Привязывает действия к готовым кнопкам диалога в префабе.</summary>
public sealed class ARCardModeDialog : MonoBehaviour
{
    [SerializeField] private TMP_Text title;
    [SerializeField] private Button screenButton;
    [SerializeField] private Button spatialButton;
    [SerializeField] private Button cancelButton;

    internal void Bind(string heading, UnityAction showOnScreen, UnityAction placeInSpace, UnityAction close)
    {
        title.text = heading;
        screenButton.onClick.AddListener(showOnScreen);
        spatialButton.onClick.AddListener(placeInSpace);
        cancelButton.onClick.AddListener(close);
    }
}
