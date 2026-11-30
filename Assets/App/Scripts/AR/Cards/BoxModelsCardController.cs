using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ArInventory.Local;
using ArInventory.Network;
using Siccity.GLTFUtility;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>Показывает 3D-содержимое коробки, найденной по последнему QR-коду.</summary>
public sealed class BoxModelsCardController : MonoBehaviour
{
    [Header("Связи, назначаемые в префабе")]
    [SerializeField] private Transform modelRoot;
    [SerializeField] private TextMeshProUGUI titleText;
    [SerializeField] private RawImage modelBackground;
    [SerializeField] private Button closeButton;
    [Header("Размер тестовых фигур в локальных единицах Canvas")]
    [SerializeField, Min(10f)] private float primitiveSize = 54f;
    [SerializeField, Min(40f)] private float itemSpacing = 142f;
    [Header("Загрузка моделей")]
    [SerializeField, Min(5f)] private float modelImportTimeoutSeconds = 45f;

    private readonly List<GameObject> generatedObjects = new();
    private string qrCode;
    private InventoryBoxResponse loadedBox;
    private LocalCabinetProfile localBox;
    private int previewCount;
    private int importGeneration;
    private Coroutine importTimeoutRoutine;
    private BoxModelGestureController gestureController;

    private static readonly Regex ExternalGlbUri = new(
        "\\\"uri\\\"\\s*:\\s*\\\"(?!data:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private void Start()
    {
        if (modelRoot == null)
        {
            Debug.LogError("[Модели коробки] В префабе не назначена область modelRoot.");
            return;
        }

        gestureController = GetComponent<BoxModelGestureController>();
        if (gestureController == null)
            gestureController = gameObject.AddComponent<BoxModelGestureController>();
        gestureController.Initialize(transform);
        gestureController.LockStateChanged += OnModelLockStateChanged;

        if (closeButton != null)
            closeButton.onClick.AddListener(Close);
        if (modelBackground != null)
        {
            modelBackground.texture = null;
            modelBackground.color = new Color(.12f, .15f, .21f, 1f);
            modelBackground.raycastTarget = false;
        }

        qrCode = GameDataManager.LastScannedQR;
        if (string.IsNullOrWhiteSpace(qrCode))
        {
            SetTitle("Сначала отсканируйте QR-код коробки");
            return;
        }

        localBox = LocalDatabase.Instance != null
            ? LocalDatabase.Instance.FindCabinetByQr(qrCode)
            : null;

        SetTitle("Загружаем 3D-содержимое…");
        InventoryApiClient.GetBox(this, qrCode, OnBoxLoaded, OnLoadFailed);
    }

    private void OnBoxLoaded(InventoryBoxResponse box)
    {
        loadedBox = box;
        if (box.modelAvailable)
        {
            SetTitle($"Загружаем 3D-модель · {box.title}");
            InventoryApiClient.GetBoxModel(this, qrCode, bytes => ImportModel(bytes), error =>
            {
                Debug.LogWarning("[Модели коробки] Не удалось загрузить GLB: " + error);
                if (!TryLoadCachedModel())
                    CreatePrimitivePreview(box, "Не удалось получить GLB; показаны тестовые фигуры.");
            });
            return;
        }

        if (!TryLoadCachedModel())
            CreatePrimitivePreview(box);
    }

    private void ImportModel(byte[] data, bool isCachedModel = false)
    {
        if (!TryValidateGlb(data, out string validationError))
        {
            HandleModelImportFailure(validationError, isCachedModel);
            return;
        }

        int currentGeneration = ++importGeneration;
        if (importTimeoutRoutine != null)
            StopCoroutine(importTimeoutRoutine);
        importTimeoutRoutine = StartCoroutine(WatchModelImport(currentGeneration, isCachedModel));

        try
        {
            Importer.ImportGLBAsync(data, new ImportSettings(), (model, animations) =>
            {
                if (currentGeneration != importGeneration)
                {
                    if (model != null) Destroy(model);
                    return;
                }

                if (importTimeoutRoutine != null)
                {
                    StopCoroutine(importTimeoutRoutine);
                    importTimeoutRoutine = null;
                }

                if (model == null)
                {
                    HandleModelImportFailure("Импортёр не смог прочитать GLB-модель.", isCachedModel);
                    return;
                }

                model.name = "Загруженная GLB-модель";
                model.transform.SetParent(modelRoot, false);
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                if (!NormalizeModel(model))
                {
                    Destroy(model);
                    HandleModelImportFailure("В GLB нет видимой геометрии.", isCachedModel);
                    return;
                }

                generatedObjects.Add(model);
                SetTitle("Модель готова · перетащите карточку, двумя пальцами измените масштаб");
                Debug.Log("[Модели коробки] GLB загружена. Перетаскивайте карточку пальцем или мышью; масштабируйте двумя пальцами или колесом мыши; используйте кнопку «Закрепить».");
            });
        }
        catch (Exception error)
        {
            Debug.LogWarning("[Модели коробки] Ошибка чтения GLB: " + error.Message);
            if (importTimeoutRoutine != null)
            {
                StopCoroutine(importTimeoutRoutine);
                importTimeoutRoutine = null;
            }
            HandleModelImportFailure("Ошибка чтения GLB: " + error.Message, isCachedModel);
        }
    }

    private System.Collections.IEnumerator WatchModelImport(int generation, bool isCachedModel)
    {
        yield return new WaitForSecondsRealtime(modelImportTimeoutSeconds);
        if (generation != importGeneration) yield break;

        importGeneration++;
        importTimeoutRoutine = null;
        HandleModelImportFailure("Импорт GLB превысил лимит ожидания.", isCachedModel);
    }

    private void HandleModelImportFailure(string reason, bool isCachedModel)
    {
        Debug.LogWarning("[Модели коробки] " + reason);
        if (!isCachedModel && TryLoadCachedModel())
            return;

        if (loadedBox != null)
            CreatePrimitivePreview(loadedBox, reason + " Показаны тестовые фигуры.");
        else
            SetTitle("Не удалось загрузить модель: " + reason);
    }

    private bool TryLoadCachedModel()
    {
        if (localBox == null || LocalDatabase.Instance == null)
            return false;

        LocalBoxModel cached = LocalDatabase.Instance.GetBoxModel(localBox.id);
        if (cached?.model_data == null || cached.model_data.Length == 0)
            return false;

        SetTitle($"Загружаем локальную 3D-модель · {localBox.title}");
        ImportModel(cached.model_data, isCachedModel: true);
        return true;
    }

    /// <summary>Проверяет заголовок GLB и внешние ссылки, которые нельзя скачать одним файлом.</summary>
    private static bool TryValidateGlb(byte[] data, out string error)
    {
        error = string.Empty;
        if (data == null || data.Length < 20)
        {
            error = "Файл короче заголовка GLB или пустой.";
            return false;
        }

        if (Encoding.ASCII.GetString(data, 0, 4) != "glTF")
        {
            error = "Файл не имеет заголовка GLB. Экспортируйте модель в бинарный формат .glb.";
            return false;
        }

        uint version = BitConverter.ToUInt32(data, 4);
        uint declaredLength = BitConverter.ToUInt32(data, 8);
        uint jsonLength = BitConverter.ToUInt32(data, 12);
        if (version != 2 || declaredLength != data.Length || jsonLength == 0 || jsonLength > data.Length - 20)
        {
            error = "Заголовок GLB повреждён или версия формата не поддерживается.";
            return false;
        }

        if (Encoding.ASCII.GetString(data, 16, 4) != "JSON")
        {
            error = "В GLB отсутствует обязательный JSON-блок.";
            return false;
        }

        try
        {
            string json = Encoding.UTF8.GetString(data, 20, (int)jsonLength);
            if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal) ||
                !json.TrimEnd().EndsWith("}", StringComparison.Ordinal))
            {
                error = "Описание GLB-модели повреждено.";
                return false;
            }

            // Не декодируем всё содержимое GLB в JObject: встроенная base64-текстура
            // может занимать десятки мегабайт и заметно увеличить расход памяти на телефоне.
            if (ExternalGlbUri.IsMatch(json))
            {
                error = "GLB ссылается на внешние файлы. Встройте текстуры и данные в один .glb-файл.";
                return false;
            }
        }
        catch (Exception exception)
        {
            error = "Не удалось проверить структуру GLB: " + exception.Message;
            return false;
        }

        return true;
    }

    private void CreatePrimitivePreview(InventoryBoxResponse box, string statusMessage = null)
    {
        ClearGeneratedObjects();
        InventoryBoxItem[] items = box.items ?? Array.Empty<InventoryBoxItem>();
        if (items.Length == 0)
        {
            SetTitle($"Для коробки «{box.title}» нет позиций");
            return;
        }

        const int maxDisplayed = 20;
        previewCount = items.Sum(item => Mathf.Clamp(item.expectedQuantity, 1, 4));
        previewCount = Mathf.Clamp(previewCount, 1, maxDisplayed);
        int total = 0;
        foreach (InventoryBoxItem item in items)
        {
            int count = Mathf.Clamp(item.expectedQuantity, 1, 4);
            for (int index = 0; index < count && total < maxDisplayed; index++, total++)
                CreatePrimitive(item, total);
            if (total >= maxDisplayed) break;
        }

        SetTitle(string.IsNullOrWhiteSpace(statusMessage)
            ? $"Тестовые 3D-фигуры · {box.title}"
            : statusMessage);
    }

    private void CreatePrimitive(InventoryBoxItem item, int index)
    {
        PrimitiveType type = item.modelType switch
        {
            "sphere" => PrimitiveType.Sphere,
            "cylinder" => PrimitiveType.Cylinder,
            "capsule" => PrimitiveType.Capsule,
            "cone" => PrimitiveType.Cylinder,
            _ => PrimitiveType.Cube
        };

        GameObject model = GameObject.CreatePrimitive(type);
        model.name = $"{item.name} · {index + 1}";
        model.transform.SetParent(modelRoot, false);
        model.transform.localScale = Vector3.one * primitiveSize;
        if (item.modelType == "cone")
            model.transform.localScale = new Vector3(primitiveSize, primitiveSize * 1.25f, primitiveSize);
        int columns = Mathf.Min(4, Mathf.Max(1, previewCount));
        int rows = Mathf.Max(1, Mathf.CeilToInt((float)previewCount / columns));
        int displayed = Mathf.Clamp(index, 0, previewCount - 1);
        int column = displayed % columns;
        int row = displayed / columns;
        float x = (column - (columns - 1) * .5f) * itemSpacing;
        float y = ((rows - 1) * .5f - row) * itemSpacing;
        model.transform.localPosition = new Vector3(x, y, 24f);

        Renderer renderer = model.GetComponent<Renderer>();
        if (renderer != null && renderer.material != null)
            renderer.material.color = ColorFor(item.modelType);
        generatedObjects.Add(model);
    }

    private static Color ColorFor(string modelType) => modelType switch
    {
        "sphere" => new Color(.15f, .75f, .93f),
        "cylinder" => new Color(.22f, .78f, .44f),
        "cone" => new Color(1f, .67f, .2f),
        "capsule" => new Color(.75f, .45f, .94f),
        _ => new Color(.35f, .62f, 1f)
    };

    private bool NormalizeModel(GameObject model)
    {
        Renderer[] renderers = model.GetComponentsInChildren<Renderer>(true);
        if (renderers.Length == 0) return false;
        Bounds bounds = renderers[0].bounds;
        for (int index = 1; index < renderers.Length; index++)
            bounds.Encapsulate(renderers[index].bounds);

        float largest = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z);
        if (largest <= .001f || float.IsNaN(largest) || float.IsInfinity(largest))
            return false;

        model.transform.localScale *= .34f / largest;
        // После масштабирования границы меняются, поэтому центрируем по новым значениям.
        renderers = model.GetComponentsInChildren<Renderer>(true);
        bounds = renderers[0].bounds;
        for (int index = 1; index < renderers.Length; index++)
            bounds.Encapsulate(renderers[index].bounds);
        model.transform.position += modelRoot.position - bounds.center;
        return true;
    }

    private void OnLoadFailed(string error)
    {
        Debug.LogWarning("[Модели коробки] " + error);
        if (localBox == null || LocalDatabase.Instance == null)
        {
            SetTitle("Не удалось загрузить данные коробки");
            return;
        }

        var localItems = LocalDatabase.Instance.GetCabinetChecklist(localBox.id);
        loadedBox = new InventoryBoxResponse
        {
            success = true,
            boxId = localBox.id,
            qrCode = qrCode,
            title = localBox.title,
            modelAvailable = LocalDatabase.Instance.GetBoxModel(localBox.id) != null,
            items = localItems.Select(item => new InventoryBoxItem
            {
                id = item.id,
                name = item.item_name,
                description = item.description,
                sortOrder = item.sort_order,
                expectedQuantity = item.expected_quantity,
                modelType = item.model_type
            }).ToArray()
        };

        if (!TryLoadCachedModel())
            CreatePrimitivePreview(loadedBox);
    }

    private void OnModelLockStateChanged(string modelName, bool isLocked)
    {
        SetTitle(isLocked
            ? $"Карточка с моделью закреплена: {modelName}"
            : $"Карточка с моделью снова доступна: {modelName}");
    }

    private void SetTitle(string value)
    {
        if (titleText != null) titleText.text = value;
    }

    private void ClearGeneratedObjects()
    {
        foreach (GameObject generated in generatedObjects)
            if (generated != null) Destroy(generated);
        generatedObjects.Clear();
    }

    private void Close() => ARCardModeSelector.CloseCard(gameObject);

    private void OnDestroy()
    {
        importGeneration++;
        if (importTimeoutRoutine != null)
            StopCoroutine(importTimeoutRoutine);
        if (gestureController != null)
            gestureController.LockStateChanged -= OnModelLockStateChanged;
        if (closeButton != null) closeButton.onClick.RemoveListener(Close);
        ClearGeneratedObjects();
    }
}
