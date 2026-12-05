using UnityEngine;
using UnityEngine.SceneManagement;
using TMPro;
using ArInventory.Local;
using ArInventory.Network;
using System.Collections;
using System.Linq;

/// <summary>Показывает выбранный отдел и обрабатывает кнопки главного меню.</summary>
public class MainMenuManager : MonoBehaviour
{
    private static string batchToResume;

    [Header("Элементы меню")]
    [SerializeField] private GameObject instructionsPanel;
    [SerializeField] private TMP_Text userInfoText;
    [SerializeField] private TMP_Text batchProgressText;
    [SerializeField] private InventorySummaryView batchSummaryPrefab;

    private bool assignmentRequestInProgress;
    private InventorySummaryView batchSummary;

    public bool IsInstructionsOpen => instructionsPanel != null && instructionsPanel.activeSelf;
    public bool IsSummaryOpen => batchSummary != null;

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
        if (SessionManager.IsOffline)
        {
            UseCachedAssignment("Подключение к серверу недоступно.");
            return;
        }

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
            UseCachedAssignment);

        void UseCachedAssignment(string error)
        {
            SessionManager.IsOffline = true;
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
        }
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
        HideBatchSummary();
        RefreshProgressVisibility();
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
        if (IsSummaryOpen)
            return;

        LocalDatabase database = LocalDatabase.Instance;
        LocalInventoryBatch batch = database != null && database.IsReady
            ? database.GetCompletedInventoryBatches(SessionManager.DepartmentCode, 1).FirstOrDefault()
            : null;
        if (batch == null)
        {
            SetBatchMessage("Пока нет завершённой инвентаризации.");
            return;
        }

        if (batchSummaryPrefab == null)
        {
            Debug.LogError("[Инвентаризация] Префаб итоговой сводки не назначен.", this);
            return;
        }

        batchSummary = Instantiate(batchSummaryPrefab);
        batchSummary.Bind(database.GetCompletedBoxCount(batch.client_batch_id), batch.expected_box_count,
            database.GetInventoryBatchSummary(batch.client_batch_id), CloseBatchSummary);
        RefreshProgressVisibility();
    }

    /// <summary>Закрывает итоговую таблицу, оставляя общий прогресс доступным в меню.</summary>
    public void CloseBatchSummary()
    {
        HideBatchSummary();
        RefreshProgressVisibility();
        RefreshBatchProgress();
    }

    private void HideBatchSummary()
    {
        if (batchSummary == null) return;
        batchSummary.gameObject.SetActive(false);
        Destroy(batchSummary.gameObject);
        batchSummary = null;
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
            if (showCompletedSummary)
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
