using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using System.Text.RegularExpressions;

namespace ArInventory.Local
{
    /// <summary>Проверяет вход и записывает пользовательские события в локальную базу.</summary>
    public class LocalClient : MonoBehaviour
    {
        /// <summary>Единственный постоянно работающий клиент локальных данных.</summary>
        public static LocalClient Instance { get; private set; }

        /// <summary>Оставляет один экземпляр клиента при переходах между сценами.</summary>
        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        /// <summary>Возвращает существующий клиент или создаёт его при необходимости.</summary>
        public static LocalClient GetOrCreate()
        {
            if (Instance != null)
                return Instance;

            GameObject go = new GameObject("LocalClient");
            go.AddComponent<LocalClient>();
            return Instance;
        }

        /// <summary>Получает список отделов из активных пользователей локальной базы.</summary>
        public void GetDepartments(Action<List<string>> onSuccess, Action<string> onError)
        {
            if (!LocalDatabase.Instance.IsReady)
            {
                onError?.Invoke("База данных еще не готова");
                return;
            }

            List<string> names = LocalDatabase.Instance.Connection
                .Table<LocalUser>()
                .Where(u => u.is_active)
                .ToList()
                .Select(u => u.department)
                .Distinct()
                .OrderBy(d => d)
                .ToList();

            onSuccess?.Invoke(names);
        }

        /// <summary>Проверяет пользователя и пароль по локальной базе, чтобы вход работал офлайн.</summary>
        public void Login(
            string fullName,
            string department,
            string password,
            Action<LocalLoginResult> onSuccess,
            Action<string> onError)
        {
            if (!LocalDatabase.Instance.IsReady)
            {
                onError?.Invoke("База данных еще не готова");
                return;
            }

            string cleanFullName = CleanString(fullName);
            string cleanDepartment = CleanString(department);

            LocalUser user = LocalDatabase.Instance.Connection
                .Table<LocalUser>()
                .ToList()
                .FirstOrDefault(u =>
                    u.is_active &&
                    CleanString(u.full_name) == cleanFullName &&
                    CleanString(u.department) == cleanDepartment);

            if (user == null)
            {
                onError?.Invoke("Неверный отдел или ФИО");
                return;
            }

            // Пароль хранится как BCrypt-хеш; сравниваем его, не восстанавливая исходный текст.
            bool passwordOk;
            try
            {
                passwordOk = BCrypt.Net.BCrypt.Verify(password, user.password_hash);
            }
            catch (Exception e)
            {
                Debug.LogError("[Login] BCrypt error: " + e.Message);
                onError?.Invoke("Ошибка проверки пароля");
                return;
            }

            if (!passwordOk)
            {
                onError?.Invoke("Неверный пароль");
                return;
            }

            // Вход сохраняется в локальную очередь для общего журнала сервера.
            var session = new LocalInventorySession
            {
                user_id = user.id,
                action = "login",
                action_time = DateTime.Now,
                comment = "Вход в систему"
            };
            LocalDatabase.Instance.Connection.Insert(session);

            var response = new LocalLoginResult
            {
                userId = (int)user.id,
                fullName = user.full_name,
                department = user.department
            };

            onSuccess?.Invoke(response);
        }

        /// <summary>Записывает вход или выход отдела, в том числе в момент открытия локальной базы.</summary>
        internal void LogDepartmentEvent(string departmentCode, string action, string comment)
        {
            var entry = new LocalInventorySession
            {
                department_code = departmentCode,
                action = action,
                action_time = DateTime.UtcNow,
                comment = comment
            };
            LocalDatabase database = LocalDatabase.GetOrCreate();
            if (database.IsReady)
                StoreEvent(database, entry, error => Debug.LogWarning("[Журнал] " + error));
            else
                StartCoroutine(StoreEventWhenReady(database, entry));
        }

        private IEnumerator StoreEventWhenReady(LocalDatabase database, LocalInventorySession entry)
        {
            float deadline = Time.realtimeSinceStartup + 10f;
            while (!database.IsReady && Time.realtimeSinceStartup < deadline)
                yield return null;
            StoreEvent(database, entry, error => Debug.LogWarning("[Журнал] " + error));
        }

        /// <summary>Записывает принятый QR даже тогда, когда его ещё нет в локальном справочнике.</summary>
        public void SendScan(string qrCode, Action<LocalScanResult> onSuccess, Action<string> onError)
        {
            if (!TryGetDepartmentDatabase(out var database, onError))
                return;

            var candidates = LocalDatabase.ExpandQr(qrCode);
            LocalQrCode qr = database.Connection.Table<LocalQrCode>()
                .ToList().FirstOrDefault(item => item.is_active && candidates.Contains(item.code));
            string value = qr?.code ?? qrCode.Trim();
            string departmentCode = SessionManager.DepartmentCode;
            bool repeated = database.Connection.Table<LocalInventorySession>()
                .Where(entry => entry.department_code == departmentCode && entry.action == "scan" && entry.qr_value == value)
                .Count() > 0;
            var entry = new LocalInventorySession
            {
                department_code = departmentCode,
                qr_code_id = qr?.id,
                qr_value = value,
                action = "scan",
                action_time = DateTime.UtcNow,
                comment = repeated ? "Повторное сканирование QR" : "Сканирование QR"
            };

            if (StoreEvent(database, entry, onError))
                onSuccess?.Invoke(new LocalScanResult { objectName = qr?.object_name ?? value, wasRepeated = repeated });
        }

        /// <summary>Записывает завершённый расчёт в журнал выбранного отдела.</summary>
        public void LogCalculator(string expression, string result, Action onSuccess, Action<string> onError)
        {
            if (!TryGetDepartmentDatabase(out var database, onError))
                return;

            var entry = new LocalInventorySession
            {
                department_code = SessionManager.DepartmentCode,
                qr_value = GameDataManager.LastScannedQR,
                action = "calc",
                action_time = DateTime.UtcNow,
                comment = $"Калькулятор: {expression} = {result}"
            };

            if (StoreEvent(database, entry, onError))
                onSuccess?.Invoke();
        }

        private static bool TryGetDepartmentDatabase(out LocalDatabase database, Action<string> onError)
        {
            database = LocalDatabase.Instance;
            if (database == null || !database.IsReady)
            {
                onError?.Invoke("База данных ещё не готова.");
                return false;
            }
            if (!SessionManager.IsLoggedIn)
            {
                onError?.Invoke("Сначала войдите в отдел.");
                return false;
            }
            return true;
        }

        private static bool StoreEvent(LocalDatabase database, LocalInventorySession entry, Action<string> onError)
        {
            if (!database.IsReady)
            {
                onError?.Invoke("Не удалось записать событие: локальная база не готова.");
                return false;
            }
            try
            {
                database.Connection.Insert(entry);
            }
            catch (Exception error)
            {
                onError?.Invoke("Не удалось записать событие: " + error.Message);
                return false;
            }

            SyncManager.GetOrCreate().RequestJournalSync();
            return true;
        }

        /// <summary>Убирает пробелы и знаки препинания для сравнения ФИО и названий отделов.</summary>
        private static string CleanString(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";

            string lower = s.ToLowerInvariant();
            return Regex.Replace(lower, "[^a-zа-яё]", "");
        }
    }

}
