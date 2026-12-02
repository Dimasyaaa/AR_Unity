using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace Backend.Services;

internal sealed class DepartmentPasswords(NpgsqlDataSource dataSource)
{
    private static readonly PasswordHasher<string> Hasher = new();

    // Устанавливаем тестовый пароль при первом запуске для отделов без учётных данных.
    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(@"
            UPDATE departments SET password_hash = @warehouseHash
            WHERE code = 'warehouse' AND password_hash IS NULL;
            UPDATE departments SET password_hash = @officeHash
            WHERE code = 'office' AND password_hash IS NULL");
        command.Parameters.AddWithValue("warehouseHash", Hasher.HashPassword("warehouse", "123456"));
        command.Parameters.AddWithValue("officeHash", Hasher.HashPassword("office", "123456"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> VerifyAsync(string departmentCode, string password)
    {
        await using var command = dataSource.CreateCommand("SELECT password_hash FROM departments WHERE code = @code");
        command.Parameters.AddWithValue("code", departmentCode);
        if (await command.ExecuteScalarAsync() is not string hash || string.IsNullOrEmpty(hash))
            return false;

        try
        {
            return Hasher.VerifyHashedPassword(departmentCode, hash, password) != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
