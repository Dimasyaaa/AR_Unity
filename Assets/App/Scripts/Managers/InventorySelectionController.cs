using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using ArInventory.Local;
using ArInventory.Network;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>Показывает активную опись и историю выбранного отдела.</summary>
public sealed class InventorySelectionController : MonoBehaviour
{
    private const int VisibleHistoryEntries = 5;
    private const string NoAssignment = "<b>Активная опись</b>\n\nДля этого отдела пока нет активной описи.";

    [Header("Компоненты должны быть размещены в сцене Unity")]
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private TMP_Text assignmentText;
    [SerializeField] private TMP_Text historyText;
    [SerializeField] private Button startButton;

    private string selectedBatchId;
    private string latestStatus = string.Empty;

    /// <summary>Экран выбора, доступный голосовому маршрутизатору.</summary>
    public static InventorySelectionController Instance { get; private set; }

    /// <summary>Показывает, что в строке состояния сейчас выведена голосовая справка.</summary>
    public bool IsVoiceHelpVisible { get; private set; }

    private void Awake() => Instance = this;

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    private IEnumerator Start()
    {
        SetStartAvailable(null);
        if (!SessionManager.IsLoggedIn)
        {
            SceneManager.LoadScene("LoginScene");
            yield break;
        }

        SetStatus($"{SessionManager.DepartmentName} · Загружаем описи…");
        LocalDatabase database = LocalDatabase.GetOrCreate();
        float deadline = Time.realtimeSinceStartup + 10f;
        while (!database.IsReady && Time.realtimeSinceStartup < deadline)
            yield return null;
        if (!database.IsReady)
        {
            SetStatus("Локальная база не готова. Вернитесь в меню и откройте описи снова.");
            yield break;
        }

        if (SessionManager.IsOffline)
            ShowOfflineData("Подключение к серверу недоступно.");
        else
            InventoryApiClient.GetAssignmentOverview(this, SessionManager.DepartmentCode, ShowOverview, ShowOfflineData);
    }

    private void ShowOverview(InventoryAssignmentOverviewResponse overview)
    {
        SessionManager.IsOffline = false;
        InventoryAssignmentResponse activeAssignment = overview.activeAssignment;
        LocalDatabase database = LocalDatabase.Instance;
        LocalInventoryBatch localBatch = database.SaveAssignedInventoryBatch(SessionManager.DepartmentCode, activeAssignment);
        SetStatus(activeAssignment != null && localBatch == null
            ? "Не удалось сохранить опись для работы без сети."
            : $"{SessionManager.DepartmentName} · Данные загружены");

        assignmentText.text = activeAssignment == null
            ? NoAssignment
            : FormatAssignment(activeAssignment, database);
        historyText.text = FormatHistory(overview.history);
        SetStartAvailable(localBatch?.status == "in_progress" ? localBatch.client_batch_id : null);
        if (localBatch?.status == "completed")
            SetStatus($"{SessionManager.DepartmentName} · Все позиции проверены. Отправьте сохранённые результаты через «Синхронизировать».");
    }

    private void ShowOfflineData(string error)
    {
        SessionManager.IsOffline = true;
        LocalDatabase database = LocalDatabase.Instance;
        List<LocalInventoryBatch> completedBatches = database != null && database.IsReady
            ? database.GetCompletedInventoryBatches(SessionManager.DepartmentCode, VisibleHistoryEntries)
            : new List<LocalInventoryBatch>();
        if (historyText != null)
            historyText.text = FormatLocalHistory(completedBatches, database);

        LocalInventoryBatch cached = database != null && database.IsReady
            ? database.GetActiveInventoryBatch(SessionManager.DepartmentCode)
            : null;

        if (cached != null && !string.IsNullOrWhiteSpace(cached.assigned_qr_codes))
        {
            string[] qrCodes = cached.assigned_qr_codes.Split(new[] { '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            var activeAssignment = new InventoryAssignmentResponse
            {
                success = true,
                clientBatchId = cached.client_batch_id,
                title = cached.title,
                expectedBoxCount = cached.expected_box_count,
                status = cached.status,
                boxes = Array.ConvertAll(qrCodes, code => new InventoryAssignedBox
                {
                    qrCode = code.Trim(),
                    title = database.FindAssignedBox(SessionManager.DepartmentCode, code.Trim())?.title
                        ?? database.FindCabinetByQr(code.Trim())?.title
                })
            };
            assignmentText.text = FormatAssignment(activeAssignment, database);
            SetStatus($"{SessionManager.DepartmentName} · Без сети. Открыта сохранённая опись.");
            SetStartAvailable(database.GetCompletedBoxCount(cached.client_batch_id) < cached.expected_box_count
                ? cached.client_batch_id : null);
            return;
        }

        assignmentText.text = "<b>Активная опись</b>\n\nНа устройстве нет сохранённой описи этого отдела.";
        SetStatus($"{SessionManager.DepartmentName} · Сервер недоступен");
        SetStartAvailable(null);
        Debug.LogWarning("[Выбор инвентаризации] Не удалось загрузить данные: " + error);
    }

    /// <summary>Показывает локальную историю, не выдавая её за полную серверную историю.</summary>
    private static string FormatLocalHistory(List<LocalInventoryBatch> batches, LocalDatabase database)
    {
        if (batches == null || batches.Count == 0)
            return "<b>Завершённые инвентаризации</b>\n\nСервер недоступен. На этом устройстве нет сохранённых завершённых проверок.";

        var text = new StringBuilder("<b>Завершённые проверки на этом устройстве</b>\n\n");
        for (int index = 0; index < batches.Count; index++)
        {
            LocalInventoryBatch batch = batches[index];
            string timestamp = string.IsNullOrWhiteSpace(batch.completed_at)
                ? batch.started_at
                : batch.completed_at;
            DateTime.TryParse(timestamp, out DateTime completed);
            string date = completed == default
                ? "Дата не указана"
                : completed.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
            int completedBoxes = database != null ? database.GetCompletedBoxCount(batch.client_batch_id) : 0;
            text.AppendLine($"<color=#1676B8><b>{index + 1:00}</b></color>  {date}");
            if (!string.IsNullOrWhiteSpace(batch.title)) text.AppendLine(Escape(batch.title));
            text.AppendLine($"     Позиций: {completedBoxes} из {batch.expected_box_count}\n");
        }

        return text.ToString();
    }

    public void StartAssignedInventory()
    {
        if (selectedBatchId == null || !SessionManager.IsLoggedIn) return;

        string batchId = selectedBatchId;
        SetStartAvailable(null);
        MainMenuManager.ResumeAssignedInventoryScan(batchId);
    }

    public void ReturnToMenu()
    {
        SceneManager.LoadScene("StartScene");
    }

    private void SetStartAvailable(string batchId)
    {
        selectedBatchId = batchId;
        startButton.interactable = batchId != null;
    }

    private void SetStatus(string message)
    {
        latestStatus = message ?? string.Empty;
        IsVoiceHelpVisible = false;
        if (statusText != null) statusText.text = message;
    }

    /// <summary>Показывает команды для этого экрана, если в сцене нет отдельного окна помощи.</summary>
    public void ShowVoiceHelp()
    {
        if (statusText == null)
            return;

        IsVoiceHelpVisible = true;
        statusText.text = "Голосом: «начать инвентаризацию», «вернуться в меню», " +
                          "«прокрути список вверх/вниз». Скажите «закрой подсказки», чтобы скрыть этот текст.";
    }

    /// <summary>Возвращает строку состояния после закрытия голосовой справки.</summary>
    public void HideVoiceHelp()
    {
        if (!IsVoiceHelpVisible)
            return;

        IsVoiceHelpVisible = false;
        if (statusText != null)
            statusText.text = latestStatus;
    }

    private static string FormatAssignment(InventoryAssignmentResponse assignment, LocalDatabase database)
    {
        var text = new StringBuilder();
        text.AppendLine("<b>Активная опись</b>");
        if (!string.IsNullOrWhiteSpace(assignment.title)) text.AppendLine(Escape(assignment.title));
        var completed = database.GetCompletedQrCodes(assignment.clientBatchId);
        text.AppendLine($"Проверено позиций: {completed.Count} из {assignment.expectedBoxCount}");
        text.AppendLine();
        for (int index = 0; index < assignment.boxes.Length; index++)
        {
            InventoryAssignedBox box = assignment.boxes[index];
            string title = string.IsNullOrWhiteSpace(box.title) ? box.qrCode : box.title;
            bool done = box.completed || completed.Contains(LocalDatabase.GetQrIdentity(box.qrCode));
            string label = InventoryQr.NeedsScannedQuantity(box.qrCode)
                ? $"ТУС: {box.qrCode.Substring(0, box.qrCode.Length - 2)}"
                : $"QR: {box.qrCode}";
            text.AppendLine($"<color=#72B7F2><b>{index + 1}.</b></color> {Escape(title)}  <color=#AAB8CB>{Escape(label)}</color>{(done ? " · проверено" : "")}");
        }
        return text.ToString();
    }

    private static string FormatHistory(InventoryAssignmentHistory[] history)
    {
        if (history == null || history.Length == 0)
            return "<b>Завершённые инвентаризации</b>\n\nПока нет завершённых запусков.";

        var text = new StringBuilder("<b>Завершённые инвентаризации</b>\n\n");
        // Сервер отдаёт последние записи первыми; показываем пять, чтобы история оставалась читаемой.
        int visibleCount = Mathf.Min(history.Length, VisibleHistoryEntries);
        for (int index = 0; index < visibleCount; index++)
        {
            InventoryAssignmentHistory entry = history[index];
            DateTime.TryParse(entry.completedAt, out DateTime completed);
            string date = completed == default ? "Дата не указана" : completed.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
            text.AppendLine($"<color=#1676B8><b>{index + 1:00}</b></color>  {date}");
            if (!string.IsNullOrWhiteSpace(entry.title)) text.AppendLine(Escape(entry.title));
            text.AppendLine($"     Позиций: {entry.completedBoxCount} из {entry.expectedBoxCount}\n");
        }

        if (history.Length > visibleCount)
            text.AppendLine($"Показаны последние {visibleCount} из {history.Length} записей.");

        return text.ToString();
    }

    private static string Escape(string value)
    {
        return (value ?? string.Empty).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

}
