using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ArInventory.Local;
using ArInventory.Network;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Управляет проверкой содержимого выбранной коробки и отправкой её результата.
/// Постоянная разметка настраивается в префабе; строки списка создаются по данным коробки.
/// </summary>
public sealed class InventoryChecklistController : MonoBehaviour
{
    public static InventoryChecklistController Active { get; private set; }
    public static bool Exists => Active != null;

    public IReadOnlyList<string> VoiceItemNames => itemOrder.Select(id => itemNames[id]).ToList();
    public bool CanFinalize => !saving && !completed && statuses.Count > 0 &&
        statuses.Values.All(value => value == "present" || value == "partial" || value == "missing");

    [Header("Интерфейс карточки")]
    [SerializeField] private TextMeshProUGUI message;
    [SerializeField] private RectTransform content;
    [SerializeField] private InventoryChecklistItemRow itemRowTemplate;
    [SerializeField] private Button finishButton;
    [SerializeField] private ScrollRect checklistScroll;

    private LocalCabinetProfile localBox;
    private InventoryAssignedBox localAssignment;
    private InventoryBoxResponse serverBox;
    private string qrCode;
    private DateTime startedAtUtc;
    private readonly Dictionary<long, string> statuses = new();
    private readonly Dictionary<long, string> itemNames = new();
    private readonly Dictionary<long, int> expectedQuantities = new();
    private readonly Dictionary<long, int> actualQuantities = new();
    private readonly Dictionary<long, InventoryChecklistItemRow> itemRows = new();
    private readonly List<long> itemOrder = new();
    private long? voiceItem;
    private bool saving;
    private bool completed;

    // При появлении карточки берём последний отсканированный QR и загружаем состав коробки.
    private void Start()
    {
        Active = this;
        qrCode = GameDataManager.LastScannedQR;
        startedAtUtc = DateTime.UtcNow;
        localBox = LocalDatabase.Instance != null
            ? LocalDatabase.Instance.FindCabinetByQr(qrCode)
            : null;
        localAssignment = LocalDatabase.Instance?.FindAssignedBox(SessionManager.DepartmentCode, qrCode);

        if (!HasRequiredUi())
            return;

        // Строка-шаблон хранится в префабе, но показывается только после копирования.
        itemRowTemplate.gameObject.SetActive(false);

        if (SessionManager.IsOffline)
        {
            OnApiLoadFailed("Сервер недоступен.");
        }
        else if (!string.IsNullOrWhiteSpace(qrCode))
        {
            SetMessage("Загружаем данные позиции МТР…");
            InventoryApiClient.GetBox(this, qrCode, OnBoxReceived, OnApiLoadFailed);
        }
        else
        {
            OnApiLoadFailed("Сначала отсканируйте QR-код позиции МТР.");
        }
    }

    // Проверяем связи из Inspector до обращения к разметке, чтобы ошибка была понятной.
    private bool HasRequiredUi()
    {
        if (message != null && content != null && itemRowTemplate != null &&
            finishButton != null && checklistScroll != null)
            return true;

        Debug.LogError("[Инвентаризация] В InventoryChecklistCard не назначены поля интерфейса. Проверьте префаб карточки.");
        return false;
    }

    public void OnScrollUpPressed() => ScrollChecklist(.24f);
    public void OnScrollDownPressed() => ScrollChecklist(-.24f);
    public void OnClosePressed() => ARCardModeSelector.CloseCard(gameObject);
    public void OnFinishPressed() => OpenReport();
    public void ScrollChecklistByVoice(bool up) => ScrollChecklist(up ? .24f : -.24f);

    private void ScrollChecklist(float amount)
    {
        if (checklistScroll == null || checklistScroll.content == null || checklistScroll.viewport == null)
            return;

        Canvas.ForceUpdateCanvases();
        checklistScroll.verticalNormalizedPosition =
            Mathf.Clamp01(checklistScroll.verticalNormalizedPosition + amount);
    }

    // Сервер присылает состав коробки; на его основе создаём строки из шаблона префаба.
    private void OnBoxReceived(InventoryBoxResponse response)
    {
        serverBox = response;
        var items = response.items ?? Array.Empty<InventoryBoxItem>();
        ClearRows();

        if (items.Any(item => item.expectedQuantity <= 0))
        {
            SetMessage("Отсканируйте этикетку с учётным количеством.");
            return;
        }

        foreach (var item in items)
        {
            statuses[item.id] = string.Empty;
            itemNames[item.id] = item.name;
            expectedQuantities[item.id] = Mathf.Max(1, item.expectedQuantity);
            actualQuantities[item.id] = 0;
            AddItem(item.id, item.name, expectedQuantities[item.id]);
        }

        if (items.Length == 0)
            SetMessage("Для этого QR-кода нет позиций в перечне.");
        else if (items.Length == 1 && string.Equals(items[0].name, response.title, StringComparison.Ordinal))
            SetMessage("Укажите фактическое количество и наличие.");
        else
            SetMessage($"{response.title} · позиций: {items.Length}");
    }

    // Если сеть недоступна, пытаемся продолжить с локальной копией чек-листа.
    private void OnApiLoadFailed(string error)
    {
        if (localAssignment != null)
        {
            int expected = localAssignment.expectedQuantity;
            if (InventoryQr.NeedsScannedQuantity(localAssignment.qrCode) &&
                InventoryQr.TryParse(qrCode, out _, out int quantity))
                expected = quantity;
            if (expected <= 0)
            {
                SetMessage("Отсканируйте этикетку с учётным количеством.");
                return;
            }

            ClearRows();
            long itemId = localAssignment.itemId;
            statuses[itemId] = string.Empty;
            itemNames[itemId] = localAssignment.title;
            expectedQuantities[itemId] = expected;
            actualQuantities[itemId] = 0;
            AddItem(itemId, localAssignment.title, expected);
            SetMessage("Офлайн-режим · данные позиции из сохранённой описи");
            return;
        }

        var fallbackItems = localBox != null && LocalDatabase.Instance != null
            ? LocalDatabase.Instance.GetCabinetChecklist(localBox.id)
            : new List<LocalCabinetChecklistItem>();

        if (fallbackItems.Count == 0)
        {
            SetMessage("Не удалось загрузить чек-лист. Проверьте сеть и адрес API.");
            Debug.LogWarning("[Инвентаризация] Не удалось получить список предметов: " + error);
            return;
        }

        ClearRows();
        var database = LocalDatabase.Instance;
        var batch = database?.GetActiveInventoryBatch(SessionManager.DepartmentCode);
        bool quantityFromQr = InventoryQr.NeedsScannedQuantity(database?.ResolveAssignedQr(batch?.client_batch_id, qrCode));
        int scannedQuantity = 0;
        if (quantityFromQr && !InventoryQr.TryParse(qrCode, out _, out scannedQuantity))
        {
            SetMessage("Отсканируйте этикетку с учётным количеством.");
            return;
        }

        foreach (var item in fallbackItems)
        {
            statuses[item.id] = string.Empty;
            itemNames[item.id] = item.item_name;
            expectedQuantities[item.id] = quantityFromQr ? scannedQuantity : Mathf.Max(1, item.expected_quantity);
            actualQuantities[item.id] = 0;
            AddItem(item.id, item.item_name, expectedQuantities[item.id]);
        }

        SetMessage("Офлайн-режим · данные позиции из локальной базы");
    }

    // Удаляем только созданные строки, оставляя шаблон и ScrollRect в префабе.
    private void ClearRows()
    {
        statuses.Clear();
        itemNames.Clear();
        expectedQuantities.Clear();
        actualQuantities.Clear();
        itemRows.Clear();
        itemOrder.Clear();
        voiceItem = null;

        if (content == null || itemRowTemplate == null)
            return;

        for (int index = content.childCount - 1; index >= 0; index--)
        {
            Transform child = content.GetChild(index);
            if (child == itemRowTemplate.transform)
                continue;

            Destroy(child.gameObject);
        }
    }

    // Каждая строка получает собственный ID и возвращает выбранный ответ контроллеру.
    private void AddItem(long id, string name, int expectedQuantity)
    {
        InventoryChecklistItemRow row = Instantiate(itemRowTemplate, content, false);
        row.name = "Item_" + id;
        row.gameObject.SetActive(true);
        row.Configure(id, name, expectedQuantity, SetStatus, SetActualQuantity);
        itemRows[id] = row;
        if (!itemOrder.Contains(id))
            itemOrder.Add(id);
    }

    // Голосовая команда находит упомянутый предмет и меняет его ответ так же, как кнопка.
    public bool HandleVoiceAnswer(string phrase, out string feedback)
    {
        feedback = null;
        if (completed || saving || itemOrder.Count == 0)
            return false;

        long? target = voiceItem;
        Match selection = Regex.Match(phrase, @"^(?:выбери |выбрать )?позици[яию] (.+?)(?= (?:количество|есть|нет)(?: |$)|$)");
        if (selection.Success)
        {
            if (!VoiceRouter.TryParseNumber(selection.Groups[1].Value, out int index) ||
                index < 1 || index > itemOrder.Count)
            {
                feedback = $"Назовите номер позиции от 1 до {itemOrder.Count}.";
                return true;
            }

            target = voiceItem = itemOrder[index - 1];
            phrase = phrase.Substring(selection.Length).TrimStart();
            if (phrase.Length == 0)
            {
                feedback = $"Выбрана позиция {index}: {itemNames[target.Value]}";
                return true;
            }
        }

        Match answer = Regex.Match(phrase, @"^(?:(?:отметь|укажи|поставь) )?(?:фактическое )?(количество|есть|нет|имеется|отсутствует)(?: (.*))?$");
        if (!answer.Success)
            return false;

        string command = answer.Groups[1].Value;
        string argument = answer.Groups[2].Value;
        bool quantityCommand = command == "количество";
        int quantity = 0;
        if (quantityCommand && !VoiceRouter.TryParseNumber(argument, out quantity))
        {
            feedback = "Назовите целое количество от 0 до 100 000.";
            return true;
        }

        if (!quantityCommand && argument.Length > 0)
        {
            long[] matches = itemOrder.Where(id => VoiceRouter.Normalize(itemNames[id]) == argument).ToArray();
            if (matches.Length == 0)
                matches = itemOrder.Where(id => (" " + VoiceRouter.Normalize(itemNames[id]) + " ").Contains(" " + argument + " ")).ToArray();
            target = matches.Length == 1 ? matches[0] : null;
        }
        else if (!target.HasValue && itemOrder.Count == 1)
            target = itemOrder[0];

        if (!target.HasValue)
        {
            feedback = "Сначала укажите номер строки. Например, «позиция два».";
            return true;
        }

        long id = target.Value;
        if (quantityCommand)
            SetActualQuantity(id, quantity);
        else
            SetStatus(id, command == "есть" || command == "имеется" ? "present" : "missing");
        feedback = FormatQuantityFeedback(id);
        SetMessage(feedback);
        return true;
    }

    public void SaveByVoice() => OpenReport();

    private void SetStatus(long id, string value)
    {
        if (completed || saving || !statuses.ContainsKey(id))
            return;

        SetActualQuantity(id, value == "missing" ? 0
            : actualQuantities[id] > 0 ? actualQuantities[id] : expectedQuantities[id]);
    }

    // Количество уточняет отметку наличия: любое значение выше нуля означает «Есть».
    private void SetActualQuantity(long id, int quantity)
    {
        if (completed || saving || !statuses.ContainsKey(id))
            return;

        int actual = Mathf.Clamp(quantity, 0, 100000);
        actualQuantities[id] = actual;
        int expected = expectedQuantities[id];
        string status = actual == 0 ? "missing" : actual < expected ? "partial" : "present";
        statuses[id] = status;

        if (itemRows.TryGetValue(id, out InventoryChecklistItemRow row))
            row.ShowStatus(status, actual, expected);
        SetMessage(FormatQuantityFeedback(id));
    }

    private string FormatQuantityFeedback(long id)
    {
        int expected = expectedQuantities[id], actual = actualQuantities[id];
        int difference = actual - expected;
        if (difference < 0) return $"Учёт: {expected} · факт: {actual} · нехватка {-difference}";
        if (difference > 0) return $"Учёт: {expected} · факт: {actual} · излишек {difference}";
        return $"Учёт: {expected} · факт: {actual}";
    }

    private void OpenReport()
    {
        if (saving || completed)
            return;

        if (!CanFinalize)
        {
            SetMessage("Для каждой позиции нажмите «Есть» или «Нет» и при необходимости укажите количество.");
            return;
        }

        InventoryReportCapture.Open(this);
    }

    // Сначала сохраняем результат локально, затем отправляем его; при ошибке API
    // отчёт остаётся в очереди и может уйти при следующей синхронизации.
    public void SubmitReport(List<byte[]> photos, string reportNote, Action<bool, string> onDone,
        Action<string> onProgress)
    {
        if (!CanFinalize || photos == null || photos.Count == 0)
        {
            onDone(false, "Отметьте каждый предмет и добавьте хотя бы одно фото.");
            return;
        }

        if (!SessionManager.IsLoggedIn)
        {
            onDone(false, "Для отправки отчёта войдите в приложение.");
            return;
        }

        if (serverBox == null && localBox == null && localAssignment == null)
        {
            onDone(false, "Не удалось определить позицию МТР для отчёта. Загрузите её данные и повторите.");
            return;
        }

        string runId = Guid.NewGuid().ToString("D");
        LocalDatabase database = LocalDatabase.Instance;
        LocalInventoryBatch batch = database?.GetActiveInventoryBatch(SessionManager.DepartmentCode);
        if (batch == null || !database.IsQrAssignedToBatch(batch.client_batch_id, qrCode) ||
            database.HasCompletedBox(batch.client_batch_id, qrCode))
        {
            onDone(false, "Позиция уже проверена или отсутствует в активной описи отдела.");
            return;
        }

        var payload = new InventoryRunSyncDto
        {
            clientRunId = runId,
            clientBatchId = batch.client_batch_id,
            expectedBoxCount = batch.expected_box_count,
            departmentCode = batch.department_code,
            userId = SessionManager.UserId,
            qrCode = InventoryQr.TryParse(qrCode, out _, out _) ? qrCode : serverBox?.qrCode ?? qrCode,
            startedAt = startedAtUtc.ToUniversalTime().ToString("o"),
            completedAt = DateTime.UtcNow.ToString("o"),
            items = statuses.Select(pair => new InventoryRunItemSyncDto
            {
                itemId = pair.Key,
                status = pair.Value,
                actualQuantity = actualQuantities[pair.Key],
                comment = statuses.Count == 1 ? reportNote?.Trim() : null
            }).ToList(),
            photoBase64 = Convert.ToBase64String(photos[0]),
            photosBase64 = photos.ConvertAll(Convert.ToBase64String).ToArray(),
            reportNote = string.IsNullOrWhiteSpace(reportNote) ? null : reportNote.Trim()
        };

        try
        {
            long cabinetId = serverBox?.boxId ?? localAssignment?.boxId ?? localBox.id;
            long qrCodeId = serverBox?.qrCodeId ?? localAssignment?.qrCodeId ?? localBox.qr_code_id;
            string boxTitle = serverBox?.title ?? localAssignment?.title ?? localBox?.title ?? qrCode;
            database.SaveInventoryRun(payload, cabinetId, qrCodeId, boxTitle, itemNames, expectedQuantities);
        }
        catch (Exception error)
        {
            Debug.LogWarning("[Отчёт инвентаризации] Не удалось сохранить: " + error.Message);
            onDone(false, "Не удалось сохранить отчёт на устройстве. Повторите отправку.");
            return;
        }

        completed = true;
        finishButton.interactable = false;
        const string savedOffline = "Отчёт и вложения сохранены на устройстве. Отправьте их через «Синхронизировать» в главном меню.";
        if (SessionManager.IsOffline)
        {
            SetMessage(savedOffline);
            onDone(true, savedOffline);
            return;
        }

        saving = true;
        SetMessage("Отправляем отчёт на сервер…");
        onProgress(string.IsNullOrWhiteSpace(reportNote)
            ? "Отправляем отчёт с фотографиями…"
            : "Отправляем отчёт с фотографиями и текстовой заметкой…");

        InventoryApiClient.SubmitInventory(this, payload,
            result =>
            {
                saving = false;
                try
                {
                    LocalDatabase.Instance?.MarkInventoryRunSynced(runId);
                }
                catch (Exception error)
                {
                    Debug.LogWarning("[Отчёт инвентаризации] " + error.Message);
                }

                string messageText = string.IsNullOrWhiteSpace(reportNote)
                    ? "Отчёт с фотографиями доступен администратору."
                    : "Отчёт с фотографиями и заметкой доступен администратору.";
                SetMessage(messageText);
                onDone(true, messageText);
            },
            error =>
            {
                saving = false;
                SetMessage(savedOffline);
                onDone(true, savedOffline);
                Debug.LogWarning("[Инвентаризация] Не удалось отправить проверку: " + error);
            });
    }

    private void SetMessage(string text)
    {
        if (message != null)
            message.text = text;
    }

    private void OnDestroy()
    {
        if (Active != this)
            return;

        Active = FindObjectsByType<InventoryChecklistController>(FindObjectsInactive.Include)
            .FirstOrDefault(controller => controller != null && controller != this);
    }
}
