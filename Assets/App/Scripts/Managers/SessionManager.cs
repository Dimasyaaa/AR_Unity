using ArInventory.Local;

/// <summary>Хранит выбранный отдел до выхода или закрытия приложения.</summary>
public static class SessionManager
{
    public static string DepartmentCode { get; private set; }
    public static string DepartmentName { get; private set; }
    public static bool IsLoggedIn => !string.IsNullOrEmpty(DepartmentCode);
    public static bool IsOffline { get; internal set; }

    // В журнале и отчётах ноль означает работу без персонального пользователя.
    public static int UserId => IsLoggedIn ? 0 : -1;

    public static string GetDepartmentCode(string department) => department switch
    {
        "Склад" => "warehouse",
        "Офисное помещение" => "office",
        _ => null
    };

    public static void SetDepartment(string departmentCode, string department)
    {
        DepartmentCode = departmentCode;
        DepartmentName = department;
        LocalClient.GetOrCreate().LogDepartmentEvent(departmentCode, "login", "Вход в систему");
    }

    public static void SignOut()
    {
        if (IsLoggedIn)
            LocalClient.GetOrCreate().LogDepartmentEvent(DepartmentCode, "logout", "Выход из системы");

        DepartmentCode = null;
        DepartmentName = null;
        IsOffline = false;
        GameDataManager.LastScannedQR = null;
    }
}
