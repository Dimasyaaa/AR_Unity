using UnityEngine;
using UnityEngine.SceneManagement;
using TMPro;
using UnityEngine.UI;
using ArInventory.Local;
using ArInventory.Network;
using System.Collections;
using System.Collections.Generic;
using System.Text;

/// <summary>Показывает выбранный отдел и обрабатывает кнопки главного меню.</summary>
public class MainMenuManager : MonoBehaviour
{
    private static string batchToResume;

    [Header("Элементы меню")]
    [SerializeField] private GameObject instructionsPanel;
    [SerializeField] private TMP_Text userInfoText;
    [SerializeField] private TMP_Text batchProgressText;
    [SerializeField] private GameObject batchSummaryPanel;
    [SerializeField] private TMP_Text batchSummaryText;

    private bool assignmentRequestInProgress;

    public bool IsInstructionsOpen => instructionsPanel != null && instructionsPanel.activeSelf;
    public bool IsSummaryOpen => batchSummaryPanel != null && batchSummaryPanel.activeSelf;

    private void OnEnable() => VoiceHelpController.VisibilityChanged += RefreshProgressVisibility;
    private void OnDisable() => VoiceHelpController.VisibilityChanged -= RefreshProgressVisibility;

    /// <summary>Показывает отдел и возобновляет сканирование после подтверждения описи.</summary>
    private void Start()
    {
        if (!SessionManager.IsLoggedIn)
        {
            batchToResume = null;
            SceneManager.LoadScene("LoginScene");
            return;
        }

        LocalDatabase.GetOrCreate();
        LocalClient.GetOrCreate();

        if (userInfoText != null)
            userInfoText.text = $"Отдел: {SessionManager.DepartmentName}";

        if (batchSummaryPanel != null)
            batchSummaryPanel.SetActive(false);
        RefreshProgressVisibility();
        if (batchToResume != null)
        {
            string batchId = batchToResume;
            batchToResume = null;
            StartCoroutine(StartScanWhenLocalDataIsReady(batchId));
        }
        else
            RefreshBatchProgress(showCompletedSummary: true);
    }

    /// <summary>Снимает подписки на события сканера при выгрузке меню.</summary>
    private void OnDestroy()
    {
        // Снимаем подписки, чтобы старый объект меню не реагировал на следующее сканирование.
        StopListeningForQr();
    }

    /// <summary>Подписывается на результат сканирования и запускает QR-сканер.</summary>
    private void StartQrScan(string batchId)
    {
        if (assignmentRequestInProgress)
            return;
        if (!SessionManager.IsLoggedIn)
        {
            SetBatchMessage("Сначала войдите в систему.");
            return;
        }

        LocalDatabase database = LocalDatabase.Instance;
        if (database == null || !database.IsReady)
        {
            SetBatchMessage("Локальная база ещё загружается. Попробуйте через секунду.");
            return;
        }

        assignmentRequestInProgress = true;
        SetBatchMessage("Проверяем назначение инвентаризации…");
        string departmentCode = SessionManager.DepartmentCode;
        InventoryApiClient.GetAssignmentOverview(this, departmentCode,
            overview =>
            {
                assignmentRequestInProgress = false;
                var batch = database.SaveAssignedInventoryBatch(departmentCode, overview.activeAssignment);
                if (batch == null)
                {
                    SetBatchMessage(overview.activeAssignment == null
                        ? "Для этого отдела сейчас нет активной описи."
                        : "Не удалось сохранить опись. Проверьте локальную базу и повторите.");
                    return;
                }
                if (batch.client_batch_id != batchId)
                {
                    SetBatchMessage("Активная опись изменилась. Откройте список описей снова.");
                    return;
                }

                if (database.GetCompletedBoxCount(batch.client_batch_id) >= batch.expected_box_count)
                {
                    batch.status = "completed";
                    database.UpdateInventoryBatch(batch);
                    ShowBatchSummary();
                    RefreshBatchProgress(showCompletedSummary: true);
                    return;
                }
                BeginQrScanner();
            },
            error =>
            {
                assignmentRequestInProgress = false;
                LocalInventoryBatch cached = database.GetActiveInventoryBatch(departmentCode);
                if (cached?.client_batch_id == batchId && !string.IsNullOrWhiteSpace(cached.assigned_qr_codes))
                {
                    Debug.LogWarning("[Menu] API недоступен, продолжаем по сохранённому назначению: " + error);
                    BeginQrScanner();
                    return;
                }

                LocalInventoryBatch latest = database.GetLatestInventoryBatch(departmentCode);
                if (latest != null && latest.status == "completed")
                {
                    ShowBatchSummary();
                    RefreshBatchProgress(showCompletedSummary: true);
                    return;
                }

                SetBatchMessage("Сервер недоступен. На устройстве нет сохранённой описи этого отдела.");
                Debug.LogWarning("[Menu] Не удалось получить назначение: " + error);
            });
    }

    /// <summary>Открывает отдельный экран активной описи и истории отдела.</summary>
    public void OpenInventorySelection()
    {
        if (!SessionManager.IsLoggedIn)
        {
            SetBatchMessage("Сначала войдите в систему.");
            return;
        }

        SceneManager.LoadScene("InventorySelectionScene");
    }

    /// <summary>Возвращает приложение в меню и после загрузки продолжает назначенное сканирование.</summary>
    public static void ResumeAssignedInventoryScan(string batchId)
    {
        batchToResume = batchId;
        SceneManager.LoadScene("StartScene");
    }

    private IEnumerator StartScanWhenLocalDataIsReady(string batchId)
    {
        float deadline = Time.realtimeSinceStartup + 10f;
        while (Time.realtimeSinceStartup < deadline)
        {
            LocalDatabase database = LocalDatabase.Instance;
            if (database != null && database.IsReady)
            {
                StartQrScan(batchId);
                yield break;
            }
            yield return null;
        }

        SetBatchMessage("Локальная база не успела загрузиться. Нажмите «Начать инвентаризацию» ещё раз.");
    }

    /// <summary>Открывает сканер только после получения или восстановления назначения.</summary>
    private void BeginQrScanner()
    {
        if (batchSummaryPanel != null)
            batchSummaryPanel.SetActive(false);
        RefreshBatchProgress();

        QRScanner scanner = QRScanner.Instance;
        if (scanner == null)
        {
            Debug.LogWarning("[Menu] QR scanner is not available");
            SetBatchMessage("Сканер QR-кодов недоступен в этой сцене.");
            return;
        }

#if UNITY_EDITOR
        // При повторном запуске теста сразу пропускаем уже проверенные демонстрационные коробки.
        scanner.SelectNextUncompletedEditorQr(SessionManager.DepartmentCode);
#endif

        StopListeningForQr();
        scanner.OnQRScanned += OnQRScanned;
        scanner.OnScanCancelled += OnScanCancelled;
        scanner.StartScanning();
    }

    /// <summary>Показывает панель инструкции.</summary>
    public void ShowInstructions()
    {
        if (instructionsPanel != null)
            instructionsPanel.SetActive(true);
        RefreshProgressVisibility();
    }

    /// <summary>Закрывает панель инструкции.</summary>
    public void CloseInstructions()
    {
        if (instructionsPanel != null)
            instructionsPanel.SetActive(false);
        RefreshProgressVisibility();
    }

    /// <summary>Показывает итоговую таблицу последнего завершённого запуска.</summary>
    public void ShowBatchSummary()
    {
        LocalDatabase database = LocalDatabase.Instance;
        LocalInventoryBatch batch = database != null && database.IsReady
            ? database.GetLatestInventoryBatch(SessionManager.DepartmentCode)
            : null;
        if (batch == null)
        {
            SetBatchMessage("Пока нет сохранённой общей инвентаризации.");
            return;
        }

        if (batchSummaryText != null)
        {
            batchSummaryText.text = BuildBatchSummary(batch);
            ResizeBatchSummary();
        }
        if (batchSummaryPanel != null)
            batchSummaryPanel.SetActive(true);
        RefreshProgressVisibility();
    }

    /// <summary>Закрывает итоговую таблицу, оставляя общий прогресс доступным в меню.</summary>
    public void CloseBatchSummary()
    {
        if (batchSummaryPanel != null)
            batchSummaryPanel.SetActive(false);
        RefreshProgressVisibility();
        RefreshBatchProgress();
    }

    private void RefreshProgressVisibility()
    {
        if (batchProgressText != null)
            batchProgressText.gameObject.SetActive(!IsInstructionsOpen && !IsSummaryOpen && !VoiceHelpController.IsOpen);
    }

    /// <summary>Закрывает сеанс отдела и возвращает к форме входа.</summary>
    public void ExitApplication()
    {
        batchToResume = null;
        SessionManager.SignOut();
        SceneManager.LoadScene("LoginScene");
    }

    /// <summary>Сохраняет отсканированный QR, записывает событие и открывает AR-сцену.</summary>
    private void OnQRScanned(string qrData)
    {
        Debug.Log($"[Menu] QR scanned: {qrData}");

        LocalDatabase database = LocalDatabase.Instance;
        LocalInventoryBatch batch = database != null && database.IsReady
            ? database.GetActiveInventoryBatch(SessionManager.DepartmentCode)
            : null;
        if (batch == null)
        {
            ShowQrRejection("Нет активной описи. Вернитесь в меню и проверьте её в панели администратора.");
            return;
        }

        if (!database.IsQrAssignedToBatch(batch.client_batch_id, qrData))
        {
            ShowQrRejection($"QR «{qrData}» не входит в активную опись. Отсканируйте QR-код из неё.");
            return;
        }

        if (database.HasCompletedBox(batch.client_batch_id, qrData))
        {
            ShowQrRejection($"Позиция с QR-кодом «{qrData}» уже проверена. Отсканируйте следующую позицию из описи.");
            return;
        }

        int completed = database.GetCompletedBoxCount(batch.client_batch_id);
        if (completed >= batch.expected_box_count)
        {
            SetBatchMessage("Все позиции МТР проверены. Откройте итоговую таблицу.");
            StopListeningForQr();
            ShowBatchSummary();
            return;
        }

        GameDataManager.LastScannedQR = qrData;
        StopListeningForQr();

        if (LocalClient.Instance != null && SessionManager.IsLoggedIn)
        {
            LocalClient.Instance.SendScan(
                qrData,
                onSuccess: response =>
                    Debug.Log($"[Menu] QR сохранён в журнале: {response.objectName}; повторное сканирование: {response.wasRepeated}"),
                onError: err =>
                    Debug.LogWarning($"[Menu] Scan not saved: {err}"));
        }
        else
        {
            Debug.LogWarning("[Menu] Scan not saved: пользователь не вошел или LocalClient недоступен");
        }

        SceneManager.LoadScene("SampleScene");
    }

    /// <summary>Показывает понятное сообщение, когда сотрудник сканирует неподходящую коробку.</summary>
    private void ShowQrRejection(string message)
    {
        SetBatchMessage(message);
        VoiceHelpController.Instance?.ShowFeedback(message);
        StopListeningForQr();
    }

    private void RefreshBatchProgress(bool showCompletedSummary = false)
    {
        if (!SessionManager.IsLoggedIn)
            return;

        LocalDatabase database = LocalDatabase.Instance;
        if (database == null || !database.IsReady)
            return;

        LocalInventoryBatch active = database.GetActiveInventoryBatch(SessionManager.DepartmentCode);
        if (active != null)
        {
            int completed = database.GetCompletedBoxCount(active.client_batch_id);
            int remaining = Mathf.Max(0, active.expected_box_count - completed);
            SetBatchMessage($"Проверено позиций МТР: {completed} из {active.expected_box_count} · осталось {remaining}");
            return;
        }

        LocalInventoryBatch latest = database.GetLatestInventoryBatch(SessionManager.DepartmentCode);
        if (latest != null && latest.status == "completed")
        {
            int completed = database.GetCompletedBoxCount(latest.client_batch_id);
            SetBatchMessage($"Инвентаризация завершена: проверено {completed} из {latest.expected_box_count} позиций МТР.");
            if (showCompletedSummary && batchSummaryPanel != null)
                ShowBatchSummary();
        }
    }

    private void SetBatchMessage(string text)
    {
        if (batchProgressText != null)
        {
            batchProgressText.text = text;
            return;
        }

        if (userInfoText != null)
            userInfoText.text = SessionManager.IsLoggedIn
                ? $"Отдел: {SessionManager.DepartmentName}\n{text}"
                : text;
    }

    private string BuildBatchSummary(LocalInventoryBatch batch)
    {
        List<LocalInventoryBatchSummaryRow> rows = LocalDatabase.Instance
            .GetInventoryBatchSummary(batch.client_batch_id);
        var summary = new StringBuilder();
        int completedBoxes = LocalDatabase.Instance.GetCompletedBoxCount(batch.client_batch_id);
        summary.AppendLine("<size=34><b>Итоги инвентаризации</b></size>");
        summary.AppendLine($"<size=22><color=#34C88A>Проверено позиций МТР: {completedBoxes} из {batch.expected_box_count}</color></size>");
        summary.AppendLine("<size=20><color=#8FA5C3>Учётное и фактическое количество указаны отдельно.</color></size>\n");

        int boxNumber = 0;
        string previousQr = null;
        foreach (LocalInventoryBatchSummaryRow row in rows)
        {
            if (!string.Equals(previousQr, row.qrCode, System.StringComparison.Ordinal))
            {
                if (boxNumber > 0) summary.AppendLine();
                boxNumber++;
                previousQr = row.qrCode;
                summary.AppendLine($"<size=25><b>{boxNumber:00}. {EscapeRichText(row.boxTitle)}</b></size>");
                summary.AppendLine($"<size=18><color=#72B7F2>QR: {EscapeRichText(row.qrCode)}</color></size>");
            }

            string status = row.actualQuantity <= 0
                ? "Нет"
                : row.actualQuantity < row.expectedQuantity ? "Частично" : "Есть";
            string statusColor = row.actualQuantity <= 0 ? "#FF7777" : row.actualQuantity < row.expectedQuantity ? "#F4C65E" : "#45D79A";
            summary.AppendLine($"<size=19>• {EscapeRichText(row.itemName)}  <color=#AAB8CB>Учёт: {row.expectedQuantity} · Факт: {row.actualQuantity}</color>  <color={statusColor}><b>{status}</b></color></size>");
        }

        return summary.ToString();
    }

    private void ResizeBatchSummary()
    {
        // Высота содержимого подстраивается под число пунктов, поэтому прокрутка не уходит в пустое место.
        if (batchSummaryText == null) return;
        ScrollRect scroll = batchSummaryText.GetComponentInParent<ScrollRect>();
        if (scroll == null || scroll.content == null || scroll.viewport == null) return;

        Canvas.ForceUpdateCanvases();
        float preferredHeight = batchSummaryText.GetPreferredValues(
            batchSummaryText.text, batchSummaryText.rectTransform.rect.width, 0f).y;
        float contentHeight = Mathf.Max(scroll.viewport.rect.height, preferredHeight + 48f);
        batchSummaryText.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, contentHeight);
        scroll.content.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, contentHeight);
        Canvas.ForceUpdateCanvases();
        scroll.verticalNormalizedPosition = 1f;
    }

    private static string EscapeRichText(string value)
    {
        return (value ?? string.Empty)
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");
    }

    /// <summary>Снимает ожидание результата, если пользователь закрыл сканер.</summary>
    private void OnScanCancelled()
    {
        // После отмены сканирования меню больше не ждёт результат.
        StopListeningForQr();
    }

    /// <summary>Удаляет обработчики с текущего QR-сканера, чтобы не накапливать подписки.</summary>
    private void StopListeningForQr()
    {
        // Операция безопасна при повторном вызове: удалённую подписку снять можно ещё раз.
        QRScanner scanner = QRScanner.Instance;
        if (scanner == null)
            return;

        scanner.OnQRScanned -= OnQRScanned;
        scanner.OnScanCancelled -= OnScanCancelled;
    }
}
