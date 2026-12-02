using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArInventory.Local;
using ArInventory.Network;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Siccity.GLTFUtility;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

using Object = UnityEngine.Object;

/// <summary>Загружает 3D-модель позиции МТР и выводит состояние загрузки в префабе.</summary>
public sealed class BoxModelsCardController : MonoBehaviour
{
    [SerializeField] private Transform modelRoot;
    [SerializeField] private BoxCollider modelCollider;
    [SerializeField] private Canvas toolbar;
    [SerializeField] private TextMeshProUGUI titleText;
    [SerializeField] private Button closeButton;
    [SerializeField] private ImportSettings importSettings = new();
    [SerializeField, Min(5f)] private float modelImportTimeoutSeconds = 45f;

    private const float PreviewSize = .34f;
    private const float SurfaceGap = .015f;
    private const float ToolbarGap = .035f;

    private readonly HashSet<Object> previewResources = new();
    private string qrCode;
    private InventoryBoxResponse loadedBox;
    private LocalCabinetProfile localBox;
    private int importGeneration;
    private Coroutine importTimeoutRoutine;
    private float modelHeight;
    private Camera viewCamera;

    private void Start()
    {
        if (closeButton != null)
            closeButton.onClick.AddListener(Close);
        if (modelRoot == null || modelCollider == null)
        {
            SetTitle("Проверьте настройку префаба 3D-модели.");
            return;
        }

        modelCollider.enabled = false;
        qrCode = GameDataManager.LastScannedQR;
        if (string.IsNullOrWhiteSpace(qrCode))
        {
            SetTitle("Сначала отсканируйте QR-код позиции МТР.");
            return;
        }

        localBox = LocalDatabase.Instance?.FindCabinetByQr(qrCode);
        SetTitle("Загружаем данные 3D-модели…");
        InventoryApiClient.GetBox(this, qrCode, OnBoxLoaded, OnLoadFailed);
    }

    private void LateUpdate()
    {
        if (toolbar == null || modelRoot == null) return;
        if (viewCamera == null) viewCamera = Camera.main;
        if (viewCamera == null) return;

        if (toolbar.worldCamera != viewCamera)
            toolbar.worldCamera = viewCamera;

        // Кнопки следуют за моделью, остаются читаемыми и сохраняют свой размер при щипке.
        Transform controls = toolbar.transform;
        controls.position = modelRoot.TransformPoint(Vector3.up * modelHeight) +
            viewCamera.transform.up * ToolbarGap;
        controls.rotation = viewCamera.transform.rotation;
    }

    private void OnBoxLoaded(InventoryBoxResponse box)
    {
        loadedBox = box;
        if (!box.modelAvailable)
        {
            CreatePrimitivePreview();
            return;
        }

        SetTitle("Скачиваем GLB-модель…");
        string resolvedQr = string.IsNullOrWhiteSpace(box.qrCode) ? qrCode : box.qrCode;
        InventoryApiClient.GetBoxModel(this, resolvedQr, data => ImportModel(data, false),
            error => HandleImportFailure("Не удалось скачать GLB: " + error, false));
    }

    private void ImportModel(byte[] data, bool fromCache)
    {
        if (!TryPrepareGlb(data, out byte[] prepared, out string error))
        {
            HandleImportFailure(error, fromCache, data);
            return;
        }

        int generation = ++importGeneration;
        importTimeoutRoutine = StartCoroutine(WatchImport(generation, fromCache, data));
        SetTitle(fromCache ? "Открываем GLB из локальной базы…" : "Импортируем GLB-модель…");
        try
        {
            Importer.ImportGLBAsync(prepared, importSettings, (model, animations) =>
            {
                if (generation != importGeneration)
                {
                    ReleaseImportedModel(model, animations);
                    return;
                }

                StopImportTimer();
                if (model == null)
                {
                    HandleImportFailure("Импортёр не смог прочитать GLB.", fromCache, data);
                    return;
                }

                var content = new GameObject("GLB");
                content.transform.SetParent(modelRoot, false);
                model.transform.SetParent(content.transform, false);
                foreach (Camera camera in model.GetComponentsInChildren<Camera>(true))
                    camera.enabled = false;
                foreach (Light light in model.GetComponentsInChildren<Light>(true))
                    light.enabled = false;

                if (!TryFitPreview(content.transform))
                {
                    ReleaseImportedModel(content, animations);
                    HandleImportFailure("В GLB нет видимой геометрии.", fromCache, data);
                    return;
                }

                CollectImportedResources(model, animations, previewResources);
                SupplyMissingMaterials(model);
                SetTitle(string.IsNullOrWhiteSpace(loadedBox?.title) ? "3D-модель" : loadedBox.title);
            });
        }
        catch (Exception exception)
        {
            StopImportTimer();
            HandleImportFailure("Ошибка импорта GLB: " + exception.Message, fromCache, data);
        }
    }

    private IEnumerator WatchImport(int generation, bool fromCache, byte[] data)
    {
        yield return new WaitForSecondsRealtime(modelImportTimeoutSeconds);
        if (generation != importGeneration) yield break;
        importGeneration++;
        importTimeoutRoutine = null;
        HandleImportFailure("Импорт GLB не завершился.", fromCache, data);
    }

    private void StopImportTimer()
    {
        if (importTimeoutRoutine == null) return;
        StopCoroutine(importTimeoutRoutine);
        importTimeoutRoutine = null;
    }

    private void HandleImportFailure(string reason, bool fromCache, byte[] failedData = null)
    {
        Debug.LogWarning($"[3D-модель] QR «{qrCode}»: {reason}", this);
        if (!fromCache && TryLoadCachedModel(failedData))
            return;

        CreatePrimitivePreview(reason);
    }

    private bool TryLoadCachedModel(byte[] failedData = null)
    {
        long? materialId = loadedBox?.boxId ?? localBox?.id;
        if (!materialId.HasValue)
            return false;

        byte[] cached = LocalDatabase.Instance?.GetBoxModel(materialId.Value)?.model_data;
        if (cached == null || cached.Length == 0 || (failedData != null && cached.SequenceEqual(failedData)))
            return false;

        ImportModel(cached, true);
        return true;
    }

    // GLTFUtility читает длину UTF-8 блока как число символов. Передаём ему ASCII JSON
    // с экранированным Unicode, сохраняя исходный бинарный блок модели без изменений.
    internal static bool TryPrepareGlb(byte[] data, out byte[] prepared, out string error)
    {
        prepared = null;
        error = null;
        if (data == null || data.Length < 20 || Encoding.ASCII.GetString(data, 0, 4) != "glTF" ||
            BitConverter.ToUInt32(data, 4) != 2 || BitConverter.ToUInt32(data, 8) != data.Length ||
            Encoding.ASCII.GetString(data, 16, 4) != "JSON")
        {
            error = "Файл не является GLB версии 2 или повреждён.";
            return false;
        }

        uint jsonLength = BitConverter.ToUInt32(data, 12);
        if (jsonLength == 0 || jsonLength > data.Length - 20 || jsonLength % 4 != 0)
        {
            error = "Повреждён заголовок JSON-блока GLB.";
            return false;
        }

        try
        {
            string text = Encoding.UTF8.GetString(data, 20, (int)jsonLength);
            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
            JObject json = JObject.Load(reader);
            if (reader.Read()) throw new JsonReaderException("Лишние данные после JSON.");

            if (new[] { "buffers", "images" }.SelectMany(key => json[key]?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
                .Select(item => (string)item["uri"])
                .Any(uri => !string.IsNullOrEmpty(uri) && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
            {
                error = "Переэкспортируйте GLB со встроенными текстурами и геометрией.";
                return false;
            }

            var required = json["extensionsRequired"]?.Values<string>();
            string compression = required?.FirstOrDefault(name => name == "EXT_meshopt_compression" ||
                name == "KHR_texture_basisu" || name == "EXT_texture_webp");
            if (compression != null)
            {
                error = $"Импортёр не поддерживает {compression}. Экспортируйте GLB без этого сжатия, с PNG или JPEG.";
                return false;
            }

            bool changed = text.Any(character => character > 127);
            foreach (JObject material in json["materials"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                if (material["pbrMetallicRoughness"] != null ||
                    material["extensions"]?["KHR_materials_pbrSpecularGlossiness"] != null)
                    continue;

                // По умолчанию пакет выбирает Built-in Standard, а сцена использует URP.
                material["pbrMetallicRoughness"] = new JObject { ["metallicFactor"] = 0 };
                changed = true;
            }

            if (!changed)
            {
                prepared = data;
                return true;
            }

            string serialized = JsonConvert.SerializeObject(json, new JsonSerializerSettings
                { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii });
            byte[] jsonBytes = Encoding.ASCII.GetBytes(serialized);
            int paddedLength = (jsonBytes.Length + 3) & ~3;
            int binaryOffset = 20 + (int)jsonLength;
            int binaryLength = data.Length - binaryOffset;
            prepared = new byte[20 + paddedLength + binaryLength];
            Buffer.BlockCopy(data, 0, prepared, 0, 20);
            Buffer.BlockCopy(BitConverter.GetBytes(prepared.Length), 0, prepared, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(paddedLength), 0, prepared, 12, 4);
            Buffer.BlockCopy(jsonBytes, 0, prepared, 20, jsonBytes.Length);
            for (int i = jsonBytes.Length; i < paddedLength; i++)
                prepared[20 + i] = 0x20;
            Buffer.BlockCopy(data, binaryOffset, prepared, 20 + paddedLength, binaryLength);
            return true;
        }
        catch (Exception exception) when (exception is JsonException || exception is ArgumentException)
        {
            error = "Не удалось прочитать описание GLB: " + exception.Message;
            return false;
        }
    }

    private void OnLoadFailed(string error)
    {
        if (localBox != null && LocalDatabase.Instance != null)
        {
            loadedBox = new InventoryBoxResponse
            {
                boxId = localBox.id,
                title = localBox.title,
                items = LocalDatabase.Instance.GetCabinetChecklist(localBox.id).Select(item => new InventoryBoxItem
                {
                    name = item.item_name,
                    expectedQuantity = item.expected_quantity,
                    modelType = item.model_type
                }).ToArray()
            };
        }

        if (!TryLoadCachedModel())
            CreatePrimitivePreview(loadedBox != null ? null : "Не удалось загрузить данные позиции МТР: " + error);
    }

    private void CreatePrimitivePreview(string error = null)
    {
        InventoryBoxItem[] items = loadedBox?.items ?? Array.Empty<InventoryBoxItem>();
        if (items.Length == 0)
        {
            SetTitle(error ?? "Для позиции МТР модель не добавлена.");
            return;
        }

        const int maxDisplayed = 20;
        int count = Mathf.Min(maxDisplayed, items.Sum(item => Mathf.Clamp(item.expectedQuantity, 1, 4)));
        int columns = Mathf.Min(4, count);
        int rows = Mathf.CeilToInt((float)count / columns);
        var content = new GameObject("Тестовые фигуры");
        content.transform.SetParent(modelRoot, false);
        int total = 0;
        foreach (InventoryBoxItem item in items)
        {
            int amount = Mathf.Clamp(item.expectedQuantity, 1, 4);
            for (int i = 0; i < amount && total < count; i++, total++)
            {
                PrimitiveType type = item.modelType switch
                {
                    "sphere" => PrimitiveType.Sphere,
                    "cylinder" or "cone" => PrimitiveType.Cylinder,
                    "capsule" => PrimitiveType.Capsule,
                    _ => PrimitiveType.Cube
                };
                GameObject primitive = GameObject.CreatePrimitive(type);
                Destroy(primitive.GetComponent<Collider>());
                primitive.transform.SetParent(content.transform, false);
                primitive.transform.localPosition = new Vector3(
                    (total % columns - (columns - 1) * .5f) * 1.4f, 0f,
                    (total / columns - (rows - 1) * .5f) * 1.4f);
                var material = new Material(importSettings.shaderOverrides.Metallic);
                material.SetColor("_BaseColor", ColorFor(item.modelType));
                primitive.GetComponent<Renderer>().sharedMaterial = material;
                previewResources.Add(material);
            }
            if (total >= count) break;
        }

        if (!TryFitPreview(content.transform))
            Destroy(content);
        SetTitle(error != null ? error + "\nПоказаны тестовые фигуры." : "Тестовые фигуры · GLB не добавлена");
    }

    private static Color ColorFor(string modelType) => modelType switch
    {
        "sphere" => new Color(.15f, .75f, .93f),
        "cylinder" => new Color(.22f, .78f, .44f),
        "cone" => new Color(1f, .67f, .2f),
        "capsule" => new Color(.75f, .45f, .94f),
        _ => new Color(.35f, .62f, 1f)
    };

    private bool TryFitPreview(Transform content)
    {
        Bounds bounds = default;
        bool hasBounds = false;
        foreach (Renderer renderer in content.GetComponentsInChildren<Renderer>())
        {
            if (!renderer.enabled) continue;
            Bounds local = renderer.localBounds;
            Matrix4x4 toModel = modelRoot.worldToLocalMatrix * renderer.localToWorldMatrix;
            for (int corner = 0; corner < 8; corner++)
            {
                var point = new Vector3(
                    (corner & 1) == 0 ? local.min.x : local.max.x,
                    (corner & 2) == 0 ? local.min.y : local.max.y,
                    (corner & 4) == 0 ? local.min.z : local.max.z);
                Vector3 modelPoint = toModel.MultiplyPoint3x4(point);
                if (!float.IsFinite(modelPoint.x) || !float.IsFinite(modelPoint.y) || !float.IsFinite(modelPoint.z))
                    return false;
                if (hasBounds) bounds.Encapsulate(modelPoint);
                else { bounds = new Bounds(modelPoint, Vector3.zero); hasBounds = true; }
            }
        }

        float largest = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z);
        float fit = PreviewSize / largest;
        if (!hasBounds || largest <= 0f || float.IsNaN(fit) || float.IsInfinity(fit))
            return false;

        // Выравниваем основание, чтобы нижняя часть GLB не уходила под AR-поверхность.
        Vector3 offset = new(-bounds.center.x, -bounds.min.y, -bounds.center.z);
        content.localScale = Vector3.one * fit;
        content.localPosition = offset * fit + Vector3.up * SurfaceGap;
        Vector3 size = bounds.size * fit;
        modelHeight = size.y + SurfaceGap;
        modelCollider.center = Vector3.up * (size.y * .5f + SurfaceGap);
        modelCollider.size = Vector3.Max(size + Vector3.one * .03f, Vector3.one * .07f);
        modelCollider.enabled = true;
        return true;
    }

    private void SupplyMissingMaterials(GameObject model)
    {
        Material fallback = null;
        foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
        {
            Material[] materials = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < materials.Length; i++)
            {
                if (materials[i] != null && materials[i] != GLTFMaterial.defaultMaterial &&
                    materials[i].shader != null && materials[i].shader.isSupported)
                    continue;

                if (fallback == null)
                {
                    fallback = new Material(importSettings.shaderOverrides.Metallic);
                    previewResources.Add(fallback);
                }
                materials[i] = fallback;
                changed = true;
            }
            if (changed) renderer.sharedMaterials = materials;
        }
    }

    private static void CollectImportedResources(GameObject model, AnimationClip[] animations, HashSet<Object> resources)
    {
        if (model != null)
        {
            foreach (MeshFilter filter in model.GetComponentsInChildren<MeshFilter>(true))
                resources.Add(filter.sharedMesh);
            foreach (SkinnedMeshRenderer renderer in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                resources.Add(renderer.sharedMesh);
            foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
            foreach (Material material in renderer.sharedMaterials)
            {
                if (material == null || material == GLTFMaterial.defaultMaterial || !resources.Add(material))
                    continue;
                foreach (int property in material.GetTexturePropertyNameIDs())
                    if (material.GetTexture(property) is Texture2D texture &&
                        texture != Texture2D.whiteTexture && texture != Texture2D.blackTexture &&
                        texture != Texture2D.grayTexture && texture != Texture2D.normalTexture)
                        resources.Add(texture);
            }
        }
        if (animations != null)
            foreach (AnimationClip animation in animations)
                resources.Add(animation);
    }

    private static void ReleaseImportedModel(GameObject model, AnimationClip[] animations)
    {
        var resources = new HashSet<Object>();
        CollectImportedResources(model, animations, resources);
        if (model != null) Destroy(model);
        foreach (Object resource in resources)
            if (resource != null) Destroy(resource);
    }

    private void SetTitle(string value)
    {
        if (titleText != null) titleText.text = value;
    }

    private void Close() => ARCardModeSelector.CloseCard(gameObject);

    private void OnDestroy()
    {
        importGeneration++;
        StopImportTimer();
        if (closeButton != null) closeButton.onClick.RemoveListener(Close);
        foreach (Object resource in previewResources)
            if (resource != null) Destroy(resource);
    }
}
