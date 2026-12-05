using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ArInventory.Local;
using UnityEngine;
using UnityEngine.Networking;

namespace ArInventory.Network
{
    /// <summary>Данные коробки, полученные от REST API.</summary>
    [Serializable]
    public sealed class InventoryBoxResponse
    {
        public bool success;
        public long boxId;
        public long qrCodeId;
        public string qrCode;
        public string title;
        public bool photoAvailable;
        public string photoUrl;
        public bool modelAvailable;
        public string modelUrl;
        public InventoryBoxPhoto[] photos;
        public InventoryBoxItem[] items;
    }

    /// <summary>Изображение содержимого коробки из ответа API.</summary>
    [Serializable]
    public sealed class InventoryBoxPhoto
    {
        public int pageNumber;
        public string caption;
        public string contentType;
        public string photoUrl;
    }

    /// <summary>Позиция чек-листа коробки и тип её тестовой 3D-фигуры.</summary>
    [Serializable]
    public sealed class InventoryBoxItem
    {
        public long id;
        public string name;
        public string description;
        public int sortOrder;
        public int expectedQuantity;
        public string modelType;
    }

    /// <summary>Коробка, которую сотруднику разрешено проверить в текущем запуске.</summary>
    [Serializable]
    public sealed class InventoryAssignedBox
    {
        public long boxId;
        public long itemId;
        public int expectedQuantity;
        public bool completed;
        public long qrCodeId;
        public string qrCode;
        public string title;
    }

    /// <summary>Назначенное сервером задание на инвентаризацию выбранных коробок.</summary>
    [Serializable]
    public sealed class InventoryAssignmentResponse
    {
        public string title;
        public bool success;
        public string clientBatchId;
        public int expectedBoxCount;
        public string status;
        public InventoryAssignedBox[] boxes;
    }

    /// <summary>Сводные данные для экрана, где сотрудник выбирает назначение.</summary>
    [Serializable]
    public sealed class InventoryAssignmentOverviewResponse
    {
        public InventoryAssignmentResponse activeAssignment;
        public InventoryAssignmentHistory[] history;
    }

    /// <summary>Короткая строка истории общей инвентаризации сотрудника.</summary>
    [Serializable]
    public sealed class InventoryAssignmentHistory
    {
        public string title;
        public string clientBatchId;
        public int expectedBoxCount;
        public int completedBoxCount;
        public string status;
        public string startedAt;
        public string completedAt;
    }

    /// <summary>
    /// Общая точка связи приложения с сервером инвентаризации.
    /// Загружает содержимое коробки и его изображения, а также отправляет результат проверки.
    /// </summary>
    public static class InventoryApiClient
    {
        private const string BaseAddressKey = "ArInventory.ApiBaseUrl";
        private static string lastLoggedBaseUrl;

        [Serializable]
        private sealed class DepartmentLoginPayload
        {
            public string departmentCode;
            public string password;
        }

        // Запросы приложения и фоновая отправка журнала используют один адрес API.
        internal static string BaseUrl
        {
            get
            {
                var saved = PlayerPrefs.GetString(BaseAddressKey, string.Empty);
                string resolved;

                if (!string.IsNullOrWhiteSpace(saved))
                {
                    saved = saved.Trim().TrimEnd('/');

                    resolved = saved;
                }
                else
                {
                    resolved = Application.isEditor ? SyncManager.USB_URL : SyncManager.WIFI_URL;
                }

                if (resolved != lastLoggedBaseUrl)
                {
                    lastLoggedBaseUrl = resolved;
                    Debug.Log($"[API] Адрес API для запросов приложения: {resolved}");
                }

                return resolved;
            }
        }

        /// <summary>Проверяет пароль отдела и сохраняет локальный хеш для последующего входа без сети.</summary>
        public static void SignInDepartment(MonoBehaviour runner, string departmentCode, string password,
            Action onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(SignInDepartmentRoutine(departmentCode, password, onSuccess, onError));
        }

        private static IEnumerator SignInDepartmentRoutine(string departmentCode, string password,
            Action onSuccess, Action<string> onError)
        {
            string server = BaseUrl;
            string cacheKey = $"ArInventory.DepartmentLogin.{server}.{departmentCode}";
            var payload = new DepartmentLoginPayload { departmentCode = departmentCode, password = password };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));
            string alternative = server == SyncManager.USB_URL ? SyncManager.WIFI_URL : SyncManager.USB_URL;
            string[] addresses = Application.platform == RuntimePlatform.Android
                ? new[] { server, alternative } : new[] { server };
            foreach (string address in addresses)
            {
                using var request = new UnityWebRequest(address + "/api/auth/department", "POST");
                request.uploadHandler = new UploadHandlerRaw(bytes);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.timeout = 4;
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.ConnectionError) continue;

                if (request.result != UnityWebRequest.Result.Success)
                {
                    onError?.Invoke(request.responseCode == 401 ? "Неверный пароль отдела." : ReadableError(request));
                    yield break;
                }

                SessionManager.IsOffline = false;
                var hashTask = Task.Run(() => BCrypt.Net.BCrypt.EnhancedHashPassword(password));
                while (!hashTask.IsCompleted) yield return null;
                if (hashTask.Status == TaskStatus.RanToCompletion)
                    PlayerPrefs.SetString($"ArInventory.DepartmentLogin.{address}.{departmentCode}", hashTask.Result);
                RememberBaseUrl(address);
                onSuccess?.Invoke();
                yield break;
            }

            string savedHash = PlayerPrefs.GetString(cacheKey, string.Empty);
            var database = LocalDatabase.GetOrCreate();
            float deadline = Time.realtimeSinceStartup + 10f;
            while (!database.IsReady && Time.realtimeSinceStartup < deadline)
                yield return null;

            var assignment = database.GetActiveInventoryBatch(departmentCode);
            if (assignment == null)
            {
                onError?.Invoke("На устройстве нет активной описи отдела. Загрузите её с сервера или включите в экспорт SQLite.");
                yield break;
            }

            string exportedHash = assignment.offline_password_hash;
            if (string.IsNullOrEmpty(savedHash) && string.IsNullOrEmpty(exportedHash))
            {
                onError?.Invoke("Локальная опись найдена. Повторите экспорт SQLite с паролем отдела или войдите при подключённом сервере.");
                yield break;
            }

            var verifyTask = Task.Run(() => string.IsNullOrEmpty(savedHash)
                ? VerifyExportedPassword(password, exportedHash)
                : BCrypt.Net.BCrypt.EnhancedVerify(password, savedHash));
            while (!verifyTask.IsCompleted) yield return null;
            if (verifyTask.Status == TaskStatus.RanToCompletion && verifyTask.Result)
            {
                SessionManager.IsOffline = true;
                onSuccess?.Invoke();
            }
            else
                onError?.Invoke("Пароль для входа без сети не подошёл. Подключитесь к серверу и повторите.");
        }

        // Формат Identity V3: версия, PRF, число итераций и длина соли в сетевом порядке байтов.
        private static bool VerifyExportedPassword(string password, string hash)
        {
            byte[] data;
            try { data = Convert.FromBase64String(hash); }
            catch (FormatException) { return false; }
            if (data.Length < 45 || data[0] != 1) return false;
            uint algorithm = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(1, 4));
            uint iterations = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(5, 4));
            uint saltLength = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(9, 4));
            if (algorithm > 2 || iterations < 1 || iterations > 2000000 ||
                saltLength < 16 || saltLength > data.Length - 29) return false;

            var prf = algorithm == 2 ? HashAlgorithmName.SHA512
                : algorithm == 1 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
            byte[] salt = data.AsSpan(13, (int)saltLength).ToArray();
            var expected = data.AsSpan(13 + salt.Length);
            using var derive = new Rfc2898DeriveBytes(password, salt, (int)iterations, prf);
            return CryptographicOperations.FixedTimeEquals(derive.GetBytes(expected.Length), expected);
        }

        /// <summary>Получает из API карточку МТР по тексту её QR-кода.</summary>
        public static void GetBox(MonoBehaviour runner, string qrCode,
            Action<InventoryBoxResponse> onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(GetBoxRoutine(qrCode, onSuccess, onError));
        }

        /// <summary>Загружает изображение содержимого коробки.</summary>
        public static void GetBoxPhoto(MonoBehaviour runner, string qrCode, int pageNumber,
            Action<Texture2D> onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(GetBoxPhotoRoutine(qrCode, pageNumber, onSuccess, onError));
        }

        /// <summary>Скачивает GLB-модель коробки, если она загружена в админ-панели.</summary>
        public static void GetBoxModel(MonoBehaviour runner, string qrCode,
            Action<byte[]> onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(GetBoxModelRoutine(qrCode, onSuccess, onError));
        }

        /// <summary>Загружает активную опись и историю выбранного отдела.</summary>
        public static void GetAssignmentOverview(MonoBehaviour runner, string departmentCode,
            Action<InventoryAssignmentOverviewResponse> onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(GetAssignmentOverviewRoutine(departmentCode, onSuccess, onError));
        }

        /// <summary>Отправляет завершённую инвентаризацию на сервер.</summary>
        public static void SubmitInventory(MonoBehaviour runner, InventoryRunSyncDto run,
            Action<InventoryRunsSyncResult> onSuccess, Action<string> onError)
        {
            runner.StartCoroutine(SubmitRoutine(run, onSuccess, onError));
        }

        /// <summary>Сохраняет выбранный адрес API, например адрес USB- или Wi-Fi-подключения.</summary>
        public static void RememberBaseUrl(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) return;
            PlayerPrefs.SetString(BaseAddressKey, baseUrl.Trim().TrimEnd('/'));
            PlayerPrefs.Save();
        }

        /// <summary>Выполняет HTTP-запрос содержимого коробки и проверяет ответ сервера.</summary>
        private static IEnumerator GetBoxRoutine(string qrCode,
            Action<InventoryBoxResponse> onSuccess, Action<string> onError)
        {
            string url = $"{BaseUrl}/api/inventory/boxes?qrCode={UnityWebRequest.EscapeURL(qrCode)}";
            var batch = LocalDatabase.Instance?.GetActiveInventoryBatch(SessionManager.DepartmentCode);
            if (Guid.TryParse(batch?.client_batch_id, out var batchId))
                url += $"&clientBatchId={batchId:D}";
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = 10;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (request.result == UnityWebRequest.Result.ConnectionError) SessionManager.IsOffline = true;
                    onError?.Invoke(ReadableError(request));
                    yield break;
                }

                var response = JsonUtility.FromJson<InventoryBoxResponse>(request.downloadHandler.text);
                if (response == null || !response.success)
                { onError?.Invoke("Сервер вернул некорректные данные коробки."); yield break; }
                onSuccess?.Invoke(response);
            }
        }

        /// <summary>Выполняет HTTP-запрос фотографии и преобразует ответ в текстуру Unity.</summary>
        private static IEnumerator GetBoxPhotoRoutine(string qrCode, int pageNumber,
            Action<Texture2D> onSuccess, Action<string> onError)
        {
            string url = $"{BaseUrl}/api/inventory/box-photo?qrCode={UnityWebRequest.EscapeURL(qrCode)}&pageNumber={Mathf.Max(1, pageNumber)}";
            using (var request = UnityWebRequestTexture.GetTexture(url, true))
            {
                request.timeout = 15;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                { onError?.Invoke(ReadableError(request)); yield break; }
                onSuccess?.Invoke(DownloadHandlerTexture.GetContent(request));
            }
        }

        private static IEnumerator GetBoxModelRoutine(string qrCode,
            Action<byte[]> onSuccess, Action<string> onError)
        {
            string url = $"{BaseUrl}/api/inventory/box-model?qrCode={UnityWebRequest.EscapeURL(qrCode)}";
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = 30;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                { onError?.Invoke(ReadableError(request)); yield break; }
                onSuccess?.Invoke(request.downloadHandler.data);
            }
        }

        private static IEnumerator GetAssignmentOverviewRoutine(string departmentCode,
            Action<InventoryAssignmentOverviewResponse> onSuccess, Action<string> onError)
        {
            string url = $"{BaseUrl}/api/inventory/assignments/departments/{UnityWebRequest.EscapeURL(departmentCode)}/overview";
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = 10;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                { onError?.Invoke(ReadableError(request)); yield break; }

                var response = JsonUtility.FromJson<InventoryAssignmentOverviewResponse>(request.downloadHandler.text);
                if (response == null)
                { onError?.Invoke("Сервер вернул некорректный список инвентаризаций."); yield break; }
                response.history ??= Array.Empty<InventoryAssignmentHistory>();
                if (response.activeAssignment != null && !response.activeAssignment.success)
                    response.activeAssignment = null;
                if (response.activeAssignment != null &&
                    (response.activeAssignment.boxes == null || response.activeAssignment.boxes.Length == 0))
                { onError?.Invoke("В назначении не найдено ни одной коробки."); yield break; }
                onSuccess?.Invoke(response);
            }
        }

        /// <summary>Упаковывает одну проверку в формат пакетной синхронизации и отправляет её.</summary>
        private static IEnumerator SubmitRoutine(InventoryRunSyncDto run,
            Action<InventoryRunsSyncResult> onSuccess, Action<string> onError)
        {
            var payload = new InventoryRunsSyncPayload { items = new List<InventoryRunSyncDto> { run } };
            var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));
            using (var request = new UnityWebRequest(BaseUrl + "/api/sync/inventory-runs", "POST"))
            {
                request.uploadHandler = new UploadHandlerRaw(bytes);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
                request.timeout = 45;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    if (request.result == UnityWebRequest.Result.ConnectionError) SessionManager.IsOffline = true;
                    onError?.Invoke(ReadableError(request));
                    yield break;
                }

                var response = JsonUtility.FromJson<InventoryRunsSyncResult>(request.downloadHandler.text);
                if (response == null || response.skipped > 0 || response.imported + response.duplicates != 1)
                {
                    var detail = response != null && response.errors != null && response.errors.Count > 0
                        ? response.errors[0]
                        : "Сервер не подтвердил сохранение проверки.";
                    onError?.Invoke(detail);
                    yield break;
                }
                onSuccess?.Invoke(response);
            }
        }

        /// <summary>Добавляет к сетевой ошибке адрес сервера и текст ответа, если он есть.</summary>
        private static string ReadableError(UnityWebRequest request)
        {
            var serverMessage = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
            string target = request.url;
            if (Uri.TryCreate(request.url, UriKind.Absolute, out var uri))
                target = uri.GetLeftPart(UriPartial.Authority);

            return string.IsNullOrWhiteSpace(serverMessage)
                ? $"{request.error} (API: {target})"
                : $"{request.error} (API: {target}): {serverMessage}";
        }

    }
}
