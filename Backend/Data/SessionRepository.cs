using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Backend.Contracts; // SyncSessionDto
using Backend.Helpers;
using Npgsql;
using NpgsqlTypes;

namespace Backend.Data;

/// <summary>
/// Слой доступа к таблице "inventory_sessions" (журнал событий).
/// Сюда перенесена логика из эндпоинтов:
/// - GET/DELETE /api/admin/sessions (просмотр и очистка журнала)
/// - POST /api/sync/sessions (приём событий из локального журнала)
/// </summary>
public class SessionRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public SessionRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    /// <summary>
    /// Получение последних 500 записей журнала для админки (GET /api/admin/sessions).
    /// Показывает отдел, QR-код и описание события.
    /// </summary>
    public async Task<List<object>> GetSessionsAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT 
                s.id, s.action, s.action_time, s.comment, 
                COALESCE(d.name, u.department, ''),
                q.code, q.object_name
            FROM inventory_sessions s
            LEFT JOIN departments d ON d.code = s.department_code
            LEFT JOIN inventory_archive.users u ON u.id = s.legacy_user_id
            LEFT JOIN qr_codes q ON q.id = s.qr_code_id
            ORDER BY s.action_time DESC
            LIMIT 500", conn);

        var sessions = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sessions.Add(new
            {
                id = reader.GetInt64(0),
                action = reader.GetString(1),
                actionTime = DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                comment = reader.IsDBNull(3) ? null : reader.GetString(3),
                department = reader.GetString(4),
                qrCode = reader.IsDBNull(5) ? null : reader.GetString(5),
                qrObjectName = reader.IsDBNull(6) ? null : reader.GetString(6)
            });
        }
        return sessions;
    }

    /// <summary>
    /// Удаление одной записи журнала по ID (DELETE /api/admin/sessions/{id}).
    /// </summary>
    public async Task<bool> DeleteSessionAsync(long id)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM inventory_sessions WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>
    /// Полная очистка журнала (DELETE /api/admin/sessions).
    /// Возвращает количество удаленных строк.
    /// </summary>
    public async Task<int> DeleteAllSessionsAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM inventory_sessions", conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Принимает события отделов и поддерживает отправку старых журналов сотрудников.</summary>
    public async Task<(int imported, int skipped)> SyncSessionsAsync(List<SyncSessionDto> items)
    {
        int imported = 0;
        int skipped = 0;
        await using var conn = await _dataSource.OpenConnectionAsync();

        foreach (var entry in items)
        {
            string? departmentCode = entry.departmentCode?.Trim();
            long? legacyUserId = null;
            if (!string.IsNullOrEmpty(departmentCode))
            {
                if (!InventoryDepartments.IsValid(departmentCode) ||
                    entry.action is not ("login" or "logout" or "scan" or "calc"))
                {
                    skipped++;
                    continue;
                }
            }
            else
            {
                departmentCode = null;
                legacyUserId = await FindLegacyUserId(conn, entry);
                if (!legacyUserId.HasValue)
                {
                    skipped++;
                    continue;
                }
            }

            long? qrCodeId = await FindQrCodeId(conn, entry);
            string? comment = string.IsNullOrWhiteSpace(entry.comment) ? null : entry.comment;
            if (!qrCodeId.HasValue && entry.action == "scan" && !string.IsNullOrWhiteSpace(entry.qrCode))
                comment = $"{comment ?? "Сканирование QR"}: {entry.qrCode.Trim()}";

            DateTime time = TimeHelper.ParseTime(entry.actionTime, DateTimeOffset.UtcNow).UtcDateTime;
            await using var command = new NpgsqlCommand(@"
                INSERT INTO inventory_sessions (legacy_user_id, department_code, qr_code_id, action, comment, action_time)
                SELECT @userId, @departmentCode, @qrId, @action, @comment, @time
                WHERE NOT EXISTS (
                    SELECT 1 FROM inventory_sessions existing
                    WHERE existing.legacy_user_id IS NOT DISTINCT FROM @userId
                      AND existing.department_code IS NOT DISTINCT FROM @departmentCode
                      AND existing.qr_code_id IS NOT DISTINCT FROM @qrId
                      AND existing.action = @action
                      AND existing.comment IS NOT DISTINCT FROM @comment
                      AND existing.action_time = @time
                )", conn);
            command.Parameters.Add("userId", NpgsqlDbType.Bigint).Value = (object?)legacyUserId ?? DBNull.Value;
            command.Parameters.Add("departmentCode", NpgsqlDbType.Text).Value = (object?)departmentCode ?? DBNull.Value;
            command.Parameters.Add("qrId", NpgsqlDbType.Bigint).Value = (object?)qrCodeId ?? DBNull.Value;
            command.Parameters.AddWithValue("action", entry.action);
            command.Parameters.Add("comment", NpgsqlDbType.Text).Value = (object?)comment ?? DBNull.Value;
            command.Parameters.AddWithValue("time", time);

            if (await command.ExecuteNonQueryAsync() > 0) imported++;
            else skipped++;
        }

        return (imported, skipped);
    }

    private static async Task<long?> FindLegacyUserId(NpgsqlConnection connection, SyncSessionDto entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.fullName) && !string.IsNullOrWhiteSpace(entry.department))
        {
            await using var byName = new NpgsqlCommand(@"
                SELECT id FROM inventory_archive.users
                WHERE lower(full_name) = lower(@name) AND lower(department) = lower(@department)
                ORDER BY id LIMIT 1", connection);
            byName.Parameters.AddWithValue("name", entry.fullName.Trim());
            byName.Parameters.AddWithValue("department", entry.department.Trim());
            var found = await byName.ExecuteScalarAsync();
            if (found != null) return Convert.ToInt64(found);
        }

        if (entry.userId <= 0) return null;
        await using var byId = new NpgsqlCommand("SELECT id FROM inventory_archive.users WHERE id = @id", connection);
        byId.Parameters.AddWithValue("id", entry.userId);
        var matched = await byId.ExecuteScalarAsync();
        return matched == null ? null : Convert.ToInt64(matched);
    }

    private static async Task<long?> FindQrCodeId(NpgsqlConnection connection, SyncSessionDto entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.qrCode))
        {
            var codes = QrHelper.ExpandQr(entry.qrCode).ToArray();
            await using var byCode = new NpgsqlCommand(@"
                SELECT id FROM qr_codes WHERE code = ANY(@codes)
                ORDER BY array_position(@codes, code) LIMIT 1", connection);
            byCode.Parameters.AddWithValue("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, codes);
            var found = await byCode.ExecuteScalarAsync();
            return found == null ? null : Convert.ToInt64(found);
        }

        if (entry.qrCodeId <= 0) return null;
        await using var byId = new NpgsqlCommand("SELECT id FROM qr_codes WHERE id = @id", connection);
        byId.Parameters.AddWithValue("id", entry.qrCodeId);
        var matched = await byId.ExecuteScalarAsync();
        return matched == null ? null : Convert.ToInt64(matched);
    }
}
