using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Backend.Contracts;   // QrDto
using Backend.Helpers;
using Npgsql;
using NpgsqlTypes;

namespace Backend.Data;

/// <summary>
/// Слой доступа к таблице "qr_codes".
/// SQL (GET/POST/PUT /api/admin/qr) и из /api/scans.
/// Удаление QR со связанными данными (DELETE) вынесено отдельно в QrDeletionRepository,
/// потому что там транзакция и каскад по таблицам инвентаря.
/// </summary>
public class QrRepository
{
    internal const string LatestLabelJoin = """
        LEFT JOIN LATERAL (
            SELECT COALESCE(run.scanned_qr, CASE WHEN RIGHT(qr.code, 2) = '#?'
                THEN LEFT(qr.code, -1) || result.expected_quantity_snapshot::TEXT END) AS code
            FROM inventory_runs run
            JOIN inventory_run_items result ON result.inventory_run_id = run.id
            WHERE run.qr_code_id = qr.id AND (@batchId IS NULL OR run.batch_id = @batchId)
              AND (run.scanned_qr IS NOT NULL OR RIGHT(qr.code, 2) = '#?')
            ORDER BY run.completed_at DESC, run.id DESC, result.id
            LIMIT 1
        ) label ON TRUE
        """;

    private readonly NpgsqlDataSource _dataSource;
    public QrRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    /// <summary>
    /// Все QR-коды для админки (GET /api/admin/qr), сортировка по object_name.
    /// </summary>
    public async Task<List<object>> GetAllQrCodesAsync(long? batchId)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"
            SELECT qr.id, qr.code, COALESCE(assigned.position_data->>'itemName', qr.object_name),
                   qr.is_active, qr.created_at, COALESCE(label.code, qr.code)
            FROM qr_codes qr
            LEFT JOIN inventory_batch_materials assigned ON assigned.inventory_batch_id = @batchId
                AND assigned.qr_code_id = qr.id
            {LatestLabelJoin}
            WHERE @batchId IS NULL OR assigned.qr_code_id IS NOT NULL
            ORDER BY assigned.sort_order NULLS LAST, qr.object_name, qr.id", conn);
        cmd.Parameters.Add("batchId", NpgsqlDbType.Bigint).Value = (object?)batchId ?? DBNull.Value;

        var items = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            string code = reader.GetString(1);
            string displayCode = reader.GetString(5);
            bool isInventoryCode = ArInventory.Local.InventoryQr.TryParse(displayCode, out string ensCode, out int accountingQuantity);
            items.Add(new
            {
                id = reader.GetInt64(0),
                code,
                displayCode,
                ensCode = isInventoryCode ? ensCode : null,
                accountingQuantity = isInventoryCode ? accountingQuantity : (int?)null,
                isInventoryCode,
                objectName = reader.GetString(2),
                isActive = reader.GetBoolean(3),
                createdAt = reader.GetDateTime(4)
            });
        }
        return items;
    }

    /// <summary>
    /// Активный QR по значению кода (используется в POST /api/scans).
    /// Возвращает (id, objectName) либо null, если не найден/не активен.
    /// </summary>
    public async Task<(long id, string objectName)?> GetQrByCodeAsync(string code)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, object_name
            FROM qr_codes
            WHERE code = @code AND is_active = TRUE", conn);
        cmd.Parameters.AddWithValue("@code", code);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        return (reader.GetInt64(0), reader.GetString(1));
    }

    /// <summary>Возвращает сохранённое значение QR по его идентификатору для генерации изображения.</summary>
    public async Task<string?> GetCodeByIdAsync(long id)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT code FROM qr_codes WHERE id = @id AND is_active = TRUE", conn);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync() as string;
    }

    /// <summary>
    /// Занят ли уже такой код (проверка уникальности перед POST /api/admin/qr).
    /// </summary>
    public async Task<bool> ExistsByCodeAsync(string code)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM qr_codes WHERE code = @code", conn);
        cmd.Parameters.AddWithValue("@code", code);
        return await cmd.ExecuteScalarAsync() != null;
    }

    /// <summary>
    /// Занят ли код у ДРУГОЙ записи (проверка перед PUT /api/admin/qr/{id}).
    /// </summary>
    public async Task<bool> ExistsByCodeExceptAsync(long id, string code)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM qr_codes WHERE id != @id AND code = @code", conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@code", code);
        return await cmd.ExecuteScalarAsync() != null;
    }

    /// <summary>
    /// Создание QR (POST /api/admin/qr). Возвращает новый id.
    /// </summary>
    public async Task<long> CreateQrAsync(QrDto dto)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO qr_codes (code, object_name, is_active)
            VALUES (@code, @obj, @active)
            RETURNING id", conn);
        cmd.Parameters.AddWithValue("@code", dto.code.Trim());
        cmd.Parameters.AddWithValue("@obj", dto.objectName.Trim());
        cmd.Parameters.AddWithValue("@active", dto.isActive);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Обновление QR (PUT /api/admin/qr/{id}). true = найдена и обновлена запись.
    /// </summary>
    public async Task<bool> UpdateQrAsync(long id, QrDto dto)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            UPDATE qr_codes SET code = @code, object_name = @obj, is_active = @active
            WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@code", dto.code.Trim());
        cmd.Parameters.AddWithValue("@obj", dto.objectName.Trim());
        cmd.Parameters.AddWithValue("@active", dto.isActive);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>
    /// Удаление QR-кода по ID (используется в DELETE /api/admin/qr/{id}).
    /// Возвращает true, если запись была удалена.
    /// </summary>
    public async Task<bool> DeleteByIdAsync(long id)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM qr_codes WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>
    /// Проверка существования QR по ID (для DELETE /api/admin/qr/{id}).
    /// </summary>
    public async Task<bool> ExistsByIdAsync(long id)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM qr_codes WHERE id = @id)", conn);
        cmd.Parameters.AddWithValue("@id", id);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }
}
