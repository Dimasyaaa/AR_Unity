using Npgsql;
using Backend.Helpers;
using Backend.Services;

namespace Backend.Endpoints;

public static class PublicEndpoints
{
    public sealed record DepartmentLoginRequest(string? DepartmentCode, string? Password);

    public static IEndpointRouteBuilder MapPublicEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/departments", async (NpgsqlDataSource dataSource) =>
        {
            await using var command = dataSource.CreateCommand("SELECT name FROM departments ORDER BY code DESC");
            await using var reader = await command.ExecuteReaderAsync();
            var departments = new List<string>();
            while (await reader.ReadAsync())
                departments.Add(reader.GetString(0));
            return Results.Ok(new { departments });
        })
        .WithTags("Public")
        .WithSummary("Список отделов инвентаризации");

        endpoints.MapPost("/api/auth/department", async (DepartmentLoginRequest request, DepartmentPasswords passwords) =>
        {
            if (!InventoryDepartments.IsValid(request.DepartmentCode) || request.Password is not { Length: > 0 and <= 128 })
                return Results.BadRequest(new { message = "Укажите отдел и пароль." });

            return await passwords.VerifyAsync(request.DepartmentCode!, request.Password)
                ? Results.NoContent()
                : Results.Json(new { message = "Неверный пароль отдела." }, statusCode: 401);
        })
        .WithTags("Public")
        .WithSummary("Проверить пароль отдела");

        return endpoints;
    }
}
