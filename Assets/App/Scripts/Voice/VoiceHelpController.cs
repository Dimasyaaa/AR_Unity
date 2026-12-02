using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>Показывает подсказки голосовых команд и краткий результат их выполнения.</summary>
[RequireComponent(typeof(Button))]
public sealed class VoiceHelpController : MonoBehaviour
{
    /// <summary>Текущая панель голосовой помощи; маршрутизатор использует её для подсказок.</summary>
    public static VoiceHelpController Instance { get; private set; }
    public static event Action VisibilityChanged;

    [Header("Элементы панели подсказок")]
    [SerializeField] private GameObject panelRoot;
    [SerializeField] private TextMeshProUGUI commandsText;
    [SerializeField] private Button closeButton;
    [SerializeField] private GameObject statusToast;
    [SerializeField] private TextMeshProUGUI statusText;

    // Храним корутину, чтобы новый ответ заменял предыдущий таймер скрытия.
    private Coroutine statusRoutine;

    /// <summary>Показывает, открыта ли панель подсказок в текущей сцене.</summary>
    public static bool IsOpen => Instance != null && Instance.panelRoot != null && Instance.panelRoot.activeSelf;

    /// <summary>Запоминает панель, подключает кнопки и скрывает элементы до первого открытия.</summary>
    private void Awake()
    {
        Instance = this;
        GetComponent<Button>().onClick.AddListener(Toggle);
        if (closeButton != null)
            closeButton.onClick.AddListener(Close);

        if (panelRoot != null)
            panelRoot.SetActive(false);
        if (statusToast != null)
            statusToast.SetActive(false);
    }

    /// <summary>Очищает ссылку на сценовый объект при выгрузке сцены.</summary>
    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    /// <summary>Открывает или закрывает подсказки по нажатию кнопки помощи.</summary>
    public void Toggle()
    {
        if (IsOpen)
            Close();
        else
            Open();
    }

    /// <summary>Собирает команды для активного экрана и показывает панель.</summary>
    public void Open()
    {
        if (panelRoot == null)
        {
            ShowFeedback("Голосовая помощь не настроена в сцене.");
            Debug.LogError("[Voice Help] Не назначен объект Panel Root в Inspector.");
            return;
        }

        HideFeedback();
        RefreshCommands();
        panelRoot.SetActive(true);
        VisibilityChanged?.Invoke();
        ScrollToTop();
    }

    /// <summary>Скрывает панель подсказок.</summary>
    public void Close()
    {
        if (panelRoot == null || !panelRoot.activeSelf)
            return;
        panelRoot.SetActive(false);
        VisibilityChanged?.Invoke();
    }

    /// <summary>Закрывает подсказки, если они открыты; вызывается, например, перед съёмкой отчёта.</summary>
    public static void CloseIfOpen()
    {
        if (IsOpen)
            Instance.Close();
    }

    /// <summary>Обновляет список команд с учётом открытых карточек и доступных элементов экрана.</summary>
    public void RefreshCommands()
    {
        if (commandsText == null)
            return;

        commandsText.text = BuildCommandsText();
    }

    public void Scroll(bool up)
    {
        ScrollRect scroll = commandsText != null ? commandsText.GetComponentInParent<ScrollRect>() : null;
        if (scroll != null)
            scroll.verticalNormalizedPosition = Mathf.Clamp01(scroll.verticalNormalizedPosition + (up ? .45f : -.45f));
    }

    private void ScrollToTop()
    {
        ScrollRect scroll = commandsText != null ? commandsText.GetComponentInParent<ScrollRect>() : null;
        if (scroll == null) return;
        Canvas.ForceUpdateCanvases();
        scroll.StopMovement();
        scroll.verticalNormalizedPosition = 1f;
    }

    /// <summary>Показывает короткое сообщение о результате голосовой команды.</summary>
    public void ShowFeedback(string message)
    {
        if (statusToast == null || statusText == null || string.IsNullOrWhiteSpace(message))
            return;

        statusText.text = message;
        statusToast.SetActive(true);
        if (statusRoutine != null)
            StopCoroutine(statusRoutine);
        statusRoutine = StartCoroutine(HideStatusAfterDelay());
    }

    internal void HideFeedback()
    {
        if (statusRoutine != null)
            StopCoroutine(statusRoutine);
        statusRoutine = null;
        if (statusToast != null)
            statusToast.SetActive(false);
    }

    /// <summary>Скрывает сообщение после небольшой паузы.</summary>
    private System.Collections.IEnumerator HideStatusAfterDelay()
    {
        yield return new WaitForSeconds(3.5f);
        if (statusToast != null)
            statusToast.SetActive(false);
        statusRoutine = null;
    }

    /// <summary>Показывает команды того окна, которое было открыто перед вызовом помощи.</summary>
    private string BuildCommandsText()
    {
        var sections = new List<string>();
        var menu = FindAnyObjectByType<MainMenuManager>();
        var report = InventoryReportCapture.Active;
        if (report != null)
        {
            if (report.IsCameraOpen)
                sections.Add("<b>Фотофиксация</b>\n«Сделай фото» или «закрой камеру».");
            else
                sections.Add("<b>Отчёт</b>\n«Ещё фото», «пересними», «надиктуй заметку», «примечание [текст]», «очисти заметку», «отправь отчёт», «закрой отчёт».");
        }
        else if (ARCardModeSelector.ActiveDialog != null)
            sections.Add("<b>Режим карточки</b>\n«Поверх экрана», «в пространстве» или «отмена».");
        else if (menu != null && menu.IsInstructionsOpen)
            sections.Add("<b>Инструкция</b>\nСкажите «закрой инструкцию», чтобы вернуться в главное меню.");
        else if (menu != null && menu.IsSummaryOpen)
            sections.Add("<b>Сводка</b>\n«Прокрути вверх», «прокрути вниз», «закрой сводку».");
        else
        {
            switch (SceneManager.GetActiveScene().name)
            {
                case "LoginScene":
                    sections.Add("<b>Вход в отдел</b>\n«Выбери склад» или «выбери офис». Затем «введи пароль [цифры]» и «войти». Если нужно исправить ввод, скажите «очисти пароль».");
                    break;
                case "StartScene":
                    sections.Add("<b>Главное меню</b>\n«Начать инвентаризацию» открывает описи отдела. Также доступны «инструкция», «синхронизировать», «покажи сводку» и «сменить отдел».");
                    break;
                case "InventorySelectionScene":
                    sections.Add("<b>Описи отдела</b>\n«Начать проверку» открывает сканер. «Прокрути опись вниз», «прокрути историю вверх» и «вернуться в меню».");
                    break;
                case "SampleScene":
                    AddArCommands(sections);
                    break;
            }
        }

        sections.Add("«Прокрути вниз» / «прокрути вверх» листает эту справку. Скажите «закрой подсказки», чтобы вернуться к работе.");
        return string.Join("\n\n", sections);
    }

    private static void AddArCommands(List<string> sections)
    {
        sections.Add("<b>AR-сцена</b>\n«Начать», «сканировать QR», «главное меню», «меню объектов», «настройки», «камера», «закрой все карточки».");
        sections.Add("<b>Карточки</b>\n«Чек-лист», «калькулятор», «фото МТР», «3D-модель». Выберите «поверх экрана» или «в пространстве», где доступен выбор. Для размещения наведите центр экрана на поверхность и скажите «размести здесь». Можно сказать «увеличь калькулятор», «уменьши калькулятор», «сбрось размер», «закрепи калькулятор», «открепи калькулятор» или «закрой калькулятор».");
        if (InventoryChecklistController.Active is { } inventory && inventory != null)
        {
            sections.Add("<b>Проверка МТР</b>\n«Позиция два» выбирает строку. Скажите «есть», «нет» или «количество пять». Если строка одна, её можно сразу отметить. После проверки скажите «завершить проверку».");
            var items = inventory.VoiceItemNames;
            if (items.Count > 1)
                sections.Add(string.Join("\n", items.Select((name, index) => $"{index + 1}. {name}")));
        }
        if (FindAnyObjectByType<CalculatorController>() != null)
            sections.Add("<b>Калькулятор</b>\n«Пять плюс четыре», «равно» или «очистить калькулятор».");
        if (FindAnyObjectByType<ImageCardController>() != null)
            sections.Add("<b>Фото МТР</b>\n«Следующее фото», «предыдущее фото» или «изображение три».");
    }
}
