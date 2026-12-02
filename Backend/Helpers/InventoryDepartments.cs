namespace Backend.Helpers;

/// <summary>Коды отделов, которым администратор может назначить опись.</summary>
internal static class InventoryDepartments
{
    public static bool IsValid(string? code) => code is "warehouse" or "office";
}
