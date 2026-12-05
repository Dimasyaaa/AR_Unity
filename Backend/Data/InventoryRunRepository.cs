using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Backend.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Backend.Data;

/// <summary>Вложение отчёта вместе с MIME-типом, сохранённым в базе.</summary>
public sealed record InventoryRunAttachment(byte[] Data, string ContentType);
public sealed record InventoryBatchExportRow(
    string BoxTitle, string QrCode, string StructuralDivision, string Warehouse,
    string ItemName, string EnsCode, string AccountCode, string Mol,
    string StorageLocation, string Unit,
    int ExpectedQuantity, int ActualQuantity, string Status, string Comment,
    string UserFullName, string Department, DateTime CompletedAt,
    long InventoryRunId, int? PhotoIndex);

/// <summary>
/// Слой доступа к таблицам инвентаризаций:
/// - inventory_runs (записи о проверках)
/// - inventory_run_items (отметки по чек-листу)
/// - inventory_run_attachments (фотографии и необязательная голосовая запись)
/// 
/// Содержит как методы чтения (для админки), так и транзакционные методы записи
/// (принимают готовое соединение и транзакцию), которые использует InventorySyncService.
/// </summary>
public class InventoryRunRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public InventoryRunRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    /// <summary>Возвращает общую активную опись, а при её отсутствии — назначение сотрудника.</summary>
    public async Task<InventoryAssignmentDto?> GetActiveAssignmentForUserAsync(long userId, string? departmentCode = null)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        long batchId;
        var assignment = new InventoryAssignmentDto();

        await using (var batchCommand = new NpgsqlCommand(@"
            SELECT batch.id, batch.client_batch_id, batch.expected_material_count, batch.status, batch.inventory_title
            FROM inventory_batches batch
            WHERE (batch.department_code = @departmentCode OR
                   (@departmentCode IS NULL AND batch.department_code IS NULL
                    AND (batch.source_file_data IS NOT NULL OR (@userId > 0 AND batch.legacy_user_id = @userId))))
              AND batch.status IN ('assigned', 'in_progress')
              AND EXISTS (
                  SELECT 1 FROM inventory_batch_materials assigned
                  WHERE assigned.inventory_batch_id = batch.id
              )
            ORDER BY CASE WHEN batch.source_file_data IS NOT NULL THEN 0 ELSE 1 END,
                     batch.started_at DESC
            LIMIT 1", conn))
        {
            batchCommand.Parameters.AddWithValue("userId", userId);
            batchCommand.Parameters.Add("departmentCode", NpgsqlDbType.Text).Value = (object?)departmentCode ?? DBNull.Value;
            await using var reader = await batchCommand.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            batchId = reader.GetInt64(0);
            assignment.clientBatchId = reader.GetGuid(1).ToString("D");
            assignment.expectedBoxCount = reader.GetInt32(2);
            assignment.status = reader.GetString(3);
            assignment.title = reader.IsDBNull(4) ? null : reader.GetString(4);
        }

        await using var boxesCommand = new NpgsqlCommand(@"
            SELECT qr.id, qr.code, COALESCE(assigned.position_data->>'itemName', box.title, qr.object_name, qr.code),
                   EXISTS (SELECT 1 FROM inventory_runs run
                           WHERE run.batch_id = @batchId AND run.qr_code_id = qr.id),
                   COALESCE(box.id, 0), COALESCE((assigned.position_data->>'itemId')::BIGINT, 0),
                   COALESCE((assigned.position_data->>'accountingQuantity')::INT, 0)
            FROM inventory_batch_materials assigned
            JOIN qr_codes qr ON qr.id = assigned.qr_code_id
            LEFT JOIN materials box ON box.qr_code_id = qr.id
            WHERE assigned.inventory_batch_id = @batchId
            ORDER BY assigned.sort_order NULLS LAST, qr.code", conn);
        boxesCommand.Parameters.AddWithValue("batchId", batchId);
        await using var boxesReader = await boxesCommand.ExecuteReaderAsync();
        while (await boxesReader.ReadAsync())
        {
            assignment.boxes.Add(new AssignedBoxDto
            {
                qrCodeId = boxesReader.GetInt64(0),
                qrCode = boxesReader.GetString(1),
                title = boxesReader.GetString(2),
                completed = boxesReader.GetBoolean(3),
                boxId = boxesReader.GetInt64(4),
                itemId = boxesReader.GetInt64(5),
                expectedQuantity = boxesReader.GetInt32(6)
            });
        }

        return assignment;
    }

    /// <summary>Возвращает активное назначение и последние завершённые общие проверки сотрудника.</summary>
    public async Task<InventoryAssignmentOverviewDto> GetAssignmentOverviewForUserAsync(long userId, string? departmentCode = null)
    {
        var overview = new InventoryAssignmentOverviewDto
        {
            activeAssignment = await GetActiveAssignmentForUserAsync(userId, departmentCode)
        };

        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT batch.client_batch_id, batch.expected_material_count, batch.status,
                   batch.started_at, batch.completed_at, COUNT(DISTINCT run.qr_code_id)::INT, batch.inventory_title
            FROM inventory_batches batch
            LEFT JOIN inventory_runs run ON run.batch_id = batch.id
            WHERE batch.status = 'completed' AND
                  (batch.department_code = @departmentCode OR
                   (@departmentCode IS NULL AND batch.department_code IS NULL AND batch.legacy_user_id = @userId))
            GROUP BY batch.id
            ORDER BY batch.completed_at DESC NULLS LAST, batch.started_at DESC
            LIMIT 20", conn);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.Add("departmentCode", NpgsqlDbType.Text).Value = (object?)departmentCode ?? DBNull.Value;

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            DateTime started = reader.GetDateTime(3);
            overview.history.Add(new InventoryBatchHistoryDto
            {
                clientBatchId = reader.GetGuid(0).ToString("D"),
                expectedBoxCount = reader.GetInt32(1),
                status = reader.GetString(2),
                startedAt = new DateTimeOffset(DateTime.SpecifyKind(started, DateTimeKind.Utc)),
                completedAt = reader.IsDBNull(4)
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)),
                completedBoxCount = reader.GetInt32(5),
                title = reader.IsDBNull(6) ? null : reader.GetString(6)
            });
        }

        return overview;
    }

    /// <summary>Проверяет QR в назначении; старые локальные запуски без списка остаются совместимыми.</summary>
    public async Task<bool> IsQrAllowedInBatchAsync(
        NpgsqlConnection conn, NpgsqlTransaction tran, long batchId, long qrCodeId)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT NOT EXISTS (
                       SELECT 1 FROM inventory_batch_materials WHERE inventory_batch_id = @batchId
                   ) OR EXISTS (
                       SELECT 1 FROM inventory_batch_materials
                       WHERE inventory_batch_id = @batchId AND qr_code_id = @qrCodeId
                   )", conn, tran);
        cmd.Parameters.AddWithValue("batchId", batchId);
        cmd.Parameters.AddWithValue("qrCodeId", qrCodeId);
        return (bool)(await cmd.ExecuteScalarAsync() ?? false);
    }

    // ==========================================
    // Методы чтения (открывают соединение сами)
    // ==========================================

    /// <summary>
    /// Список последних инвентаризаций для админки (GET /api/admin/inventory/runs).
    /// </summary>
    public async Task<List<object>> GetRunsAsync(int limit)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT r.id, r.completed_at,
                   COALESCE(u.full_name, ''), COALESCE(d.name, u.department, ''),
                   c.title, c.id,
                   COUNT(i.id) FILTER (WHERE i.actual_quantity = i.expected_quantity_snapshot),
                   COUNT(i.id) FILTER (WHERE i.actual_quantity < i.expected_quantity_snapshot),
                   COUNT(i.id) FILTER (WHERE i.actual_quantity = 0),
                   COUNT(i.id) FILTER (WHERE i.actual_quantity > i.expected_quantity_snapshot),
                   COALESCE(r.scanned_qr, CASE WHEN RIGHT(q.code, 2) = '#?' AND COUNT(i.id) = 1
                       THEN LEFT(q.code, -1) || MAX(i.expected_quantity_snapshot)::TEXT END, q.code),
                   COALESCE(SUM(i.actual_quantity - i.expected_quantity_snapshot)
                       FILTER (WHERE i.actual_quantity < i.expected_quantity_snapshot), 0),
                   COALESCE(SUM(i.actual_quantity - i.expected_quantity_snapshot)
                       FILTER (WHERE i.actual_quantity > i.expected_quantity_snapshot), 0)
            FROM inventory_runs r
            LEFT JOIN inventory_batches b ON b.id = r.batch_id
            LEFT JOIN departments d ON d.code = b.department_code
            LEFT JOIN inventory_archive.users u ON u.id = r.legacy_user_id
            JOIN materials c ON c.id = r.material_id
            JOIN qr_codes q ON q.id = r.qr_code_id
            LEFT JOIN inventory_run_items i ON i.inventory_run_id = r.id
            GROUP BY r.id, u.full_name, u.department, d.name, c.id, c.title, q.code
            ORDER BY r.completed_at DESC
            LIMIT @limit", conn);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 500));

        var runs = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            runs.Add(new
            {
                id = reader.GetInt64(0),
                completedAt = reader.GetDateTime(1),
                userFullName = reader.GetString(2),
                userDepartment = reader.GetString(3),
                boxTitle = reader.GetString(4),
                materialId = reader.GetInt64(5),
                qrCode = reader.GetString(10),
                presentCount = reader.GetInt64(6),
                partialCount = reader.GetInt64(7) - reader.GetInt64(8),
                shortageCount = reader.GetInt64(7),
                surplusCount = reader.GetInt64(9),
                missingCount = reader.GetInt64(8),
                shortageQuantity = reader.GetInt64(11),
                surplusQuantity = reader.GetInt64(12)
            });
        }
        return runs;
    }

    /// <summary>
    /// Детальная информация по одной инвентаризации (GET /api/admin/inventory/runs/{runId}).
    /// Возвращает null, если не найдено.
    /// </summary>
    public async Task<object?> GetRunDetailsAsync(long runId)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        
        // 1. Основная информация
        long id; Guid clientRunId; DateTime startedAt, completedAt; long userId;
        string userFullName, userDepartment, boxTitle, qrCode;
        string? reportNote;
        bool hasPhotos, hasVoice;

        await using var mainCmd = new NpgsqlCommand(@"
            SELECT r.id, r.client_run_id, r.started_at, r.completed_at,
                   COALESCE(r.legacy_user_id, 0), COALESCE(u.full_name, ''),
                   COALESCE(d.name, u.department, ''), c.title, COALESCE(r.scanned_qr, q.code), r.report_note,
                   EXISTS (
                       SELECT 1 FROM inventory_run_attachments a
                       WHERE a.inventory_run_id = r.id AND a.attachment_type = 'photo'
                   ),
                   EXISTS (
                       SELECT 1 FROM inventory_run_attachments a
                       WHERE a.inventory_run_id = r.id AND a.attachment_type = 'voice'
                   )
            FROM inventory_runs r
            LEFT JOIN inventory_batches b ON b.id = r.batch_id
            LEFT JOIN departments d ON d.code = b.department_code
            LEFT JOIN inventory_archive.users u ON u.id = r.legacy_user_id
            JOIN materials c ON c.id = r.material_id
            JOIN qr_codes q ON q.id = r.qr_code_id
            WHERE r.id = @runId", conn);
        mainCmd.Parameters.AddWithValue("runId", runId);

        await using var reader = await mainCmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        id = reader.GetInt64(0); clientRunId = reader.GetGuid(1);
        startedAt = reader.GetDateTime(2); completedAt = reader.GetDateTime(3);
        userId = reader.GetInt64(4); userFullName = reader.GetString(5);
        userDepartment = reader.GetString(6); boxTitle = reader.GetString(7);
        qrCode = reader.GetString(8);
        reportNote = reader.IsDBNull(9) ? null : reader.GetString(9);
        hasPhotos = reader.GetBoolean(10);
        hasVoice = reader.GetBoolean(11);
        await reader.CloseAsync();

        // 2. Читаем реальные индексы фото: они могут отсутствовать или идти не подряд.
        var photoIndices = new List<int>();
        await using (var photoIndexCmd = new NpgsqlCommand(@"
            SELECT attachment_index
            FROM inventory_run_attachments
            WHERE inventory_run_id = @id AND attachment_type = 'photo'
            ORDER BY attachment_index", conn))
        {
            photoIndexCmd.Parameters.AddWithValue("id", runId);
            await using var photoIndexReader = await photoIndexCmd.ExecuteReaderAsync();
            while (await photoIndexReader.ReadAsync())
                photoIndices.Add(photoIndexReader.GetInt32(0));
        }

        // 3. Предметы чек-листа
        var items = new List<object>();
        int expectedQuantity = 0;
        await using var itemsCmd = new NpgsqlCommand(@"
            SELECT runItem.item_name_snapshot, runItem.status, COALESCE(runItem.comment, ''),
                   runItem.expected_quantity_snapshot, runItem.actual_quantity
            FROM inventory_run_items runItem
            JOIN material_items checklistItem ON checklistItem.id = runItem.material_item_id
            WHERE runItem.inventory_run_id = @runId
            ORDER BY checklistItem.sort_order, checklistItem.id, runItem.id", conn);
        itemsCmd.Parameters.AddWithValue("runId", runId);
        await using var itemsReader = await itemsCmd.ExecuteReaderAsync();
        while (await itemsReader.ReadAsync())
        {
            expectedQuantity = itemsReader.GetInt32(3);
            int actualQuantity = itemsReader.GetInt32(4);
            items.Add(new {
                itemName = itemsReader.GetString(0),
                status = actualQuantity < expectedQuantity ? "shortage" : actualQuantity > expectedQuantity ? "surplus" : "present",
                comment = itemsReader.GetString(2),
                expectedQuantity,
                actualQuantity
            });
        }

        if (ArInventory.Local.InventoryQr.NeedsScannedQuantity(qrCode) && items.Count == 1)
            qrCode = qrCode[..^1] + expectedQuantity;

        return new {
            id, clientRunId, startedAt, completedAt, userId, userFullName,
            userDepartment, boxTitle, qrCode, items, reportNote,
            photoUrl = hasPhotos ? $"/api/admin/inventory/runs/{id}/media/photo" : null,
            photoUrls = photoIndices.Select(index => $"/api/admin/inventory/runs/{id}/media/photo/{index}").ToArray(),
            voiceUrl = hasVoice ? $"/api/admin/inventory/runs/{id}/media/voice" : null
        };
    }

    /// <summary>
    /// Получение байт фотографии отчета (GET .../media/photo/{index}).
    /// index=0 — основное фото, index>0 — дополнительные.
    /// </summary>
    public async Task<InventoryRunAttachment?> GetRunPhotoAsync(long runId, int index)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT data, content_type
            FROM inventory_run_attachments
            WHERE inventory_run_id = @id
              AND attachment_type = 'photo'
              AND attachment_index = @index", conn);
        cmd.Parameters.AddWithValue("id", runId);
        cmd.Parameters.AddWithValue("index", index);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new InventoryRunAttachment(reader.GetFieldValue<byte[]>(0), reader.GetString(1))
            : null;
    }

    /// <summary>
    /// Получение байт медиа (фото или голос) по типу (GET .../media/{kind}).
    /// </summary>
    public async Task<InventoryRunAttachment?> GetRunMediaAsync(long runId, string kind)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        if (kind is not ("photo" or "voice"))
            return null;

        await using var cmd = new NpgsqlCommand(@"
            SELECT data, content_type
            FROM inventory_run_attachments
            WHERE inventory_run_id = @runId
              AND attachment_type = @kind
              AND attachment_index = 0", conn);
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.AddWithValue("kind", kind);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new InventoryRunAttachment(reader.GetFieldValue<byte[]>(0), reader.GetString(1))
            : null;
    }

    // ==========================================
    // Транзакционные методы (принимают conn + tran)
    // Используются внутри InventorySyncService.SaveRunAsync
    // ==========================================

    public async Task<bool> ExistsByClientRunIdAsync(NpgsqlConnection conn, NpgsqlTransaction tran, Guid clientRunId)
    {
        await using var cmd = new NpgsqlCommand("SELECT id FROM inventory_runs WHERE client_run_id = @clientRunId", conn, tran);
        cmd.Parameters.AddWithValue("clientRunId", clientRunId);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    /// <summary>Создаёт общую проверку либо возвращает уже созданную для офлайн-пакета.</summary>
    public async Task<long?> GetOrCreateBatchIdAsync(
        NpgsqlConnection conn, NpgsqlTransaction tran, Guid clientBatchId,
        int userId, int expectedBoxCount, DateTime startedAt, string? departmentCode)
    {
        // Отчёт отдела может только продолжить существующую опись, выданную сервером.
        string sql = departmentCode != null ? @"
            UPDATE inventory_batches
            SET status = 'in_progress', updated_at = NOW()
            WHERE client_batch_id = @clientBatchId AND department_code = @departmentCode
              AND expected_material_count = @expectedBoxCount AND status IN ('assigned', 'in_progress')
            RETURNING id" : @"
            INSERT INTO inventory_batches (client_batch_id, legacy_user_id, expected_material_count, started_at)
            VALUES (@clientBatchId, NULLIF(@userId, 0), @expectedBoxCount, @startedAt)
            ON CONFLICT (client_batch_id) DO UPDATE
                SET status = 'in_progress', updated_at = NOW()
                WHERE inventory_batches.department_code IS NULL
                  AND (inventory_batches.legacy_user_id IS NOT DISTINCT FROM EXCLUDED.legacy_user_id
                       OR inventory_batches.source_file_data IS NOT NULL)
                  AND inventory_batches.expected_material_count = EXCLUDED.expected_material_count
                  AND inventory_batches.status IN ('assigned', 'in_progress')
            RETURNING id";
        await using var cmd = new NpgsqlCommand(sql, conn, tran);
        cmd.Parameters.AddWithValue("clientBatchId", clientBatchId);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("expectedBoxCount", expectedBoxCount);
        cmd.Parameters.AddWithValue("startedAt", startedAt);
        if (departmentCode != null)
            cmd.Parameters.AddWithValue("departmentCode", departmentCode);

        var result = await cmd.ExecuteScalarAsync();
        return result is long id ? id : null;
    }

    /// <summary>Не позволяет повторно проверять ту же коробку в рамках одной общей проверки.</summary>
    public async Task<bool> BatchAlreadyContainsQrAsync(
        NpgsqlConnection conn, NpgsqlTransaction tran, long batchId, long qrCodeId)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM inventory_runs WHERE batch_id = @batchId AND qr_code_id = @qrCodeId)",
            conn, tran);
        cmd.Parameters.AddWithValue("batchId", batchId);
        cmd.Parameters.AddWithValue("qrCodeId", qrCodeId);
        return (bool)(await cmd.ExecuteScalarAsync() ?? false);
    }

    /// <summary>Завершает общую проверку, как только записаны все ожидаемые коробки.</summary>
    public async Task<bool> CompleteBatchIfReadyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tran, long batchId, DateTime completedAt)
    {
        await using var cmd = new NpgsqlCommand(@"
            UPDATE inventory_batches batch
            SET status = 'completed', completed_at = @completedAt, updated_at = NOW()
            WHERE batch.id = @batchId
              AND batch.status = 'in_progress'
              AND (SELECT COUNT(*) FROM inventory_runs run WHERE run.batch_id = batch.id)
                    >= batch.expected_material_count
            RETURNING id", conn, tran);
        cmd.Parameters.AddWithValue("batchId", batchId);
        cmd.Parameters.AddWithValue("completedAt", completedAt);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    public async Task<long> CreateRunAsync(NpgsqlConnection conn, NpgsqlTransaction tran,
        Guid clientRunId, long boxId, int userId, long qrCodeId, DateTime startedAt, DateTime completedAt,
        long? batchId, string? reportNote, string scannedQr)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO inventory_runs
                (client_run_id, material_id, legacy_user_id, qr_code_id, started_at, completed_at, batch_id, report_note, scanned_qr)
            VALUES (@clientRunId, @boxId, NULLIF(@userId, 0), @qrCodeId, @startedAt, @completedAt, @batchId, @reportNote, @scannedQr)
            ON CONFLICT (client_run_id) DO NOTHING
            RETURNING id", conn, tran);
        
        cmd.Parameters.AddWithValue("clientRunId", clientRunId);
        cmd.Parameters.AddWithValue("boxId", boxId);
        cmd.Parameters.AddWithValue("userId", userId);
        cmd.Parameters.AddWithValue("qrCodeId", qrCodeId);
        cmd.Parameters.AddWithValue("startedAt", startedAt);
        cmd.Parameters.AddWithValue("completedAt", completedAt);
        cmd.Parameters.AddWithValue("batchId", batchId is null ? DBNull.Value : batchId.Value);
        cmd.Parameters.AddWithValue("reportNote", string.IsNullOrWhiteSpace(reportNote) ? DBNull.Value : reportNote.Trim());
        cmd.Parameters.AddWithValue("scannedQr", scannedQr);

        var result = await cmd.ExecuteScalarAsync();
        return result is long id ? id : -1; // -1 означает дубликат (DO NOTHING)
    }

    public async Task InsertRunAttachmentAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tran,
        long runId,
        string attachmentType,
        int attachmentIndex,
        string contentType,
        byte[] data)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO inventory_run_attachments
                (inventory_run_id, attachment_type, attachment_index, content_type, data)
            VALUES (@runId, @type, @index, @contentType, @data)", conn, tran);
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.AddWithValue("type", attachmentType);
        cmd.Parameters.AddWithValue("index", attachmentIndex);
        cmd.Parameters.AddWithValue("contentType", contentType);
        cmd.Parameters.AddWithValue("data", NpgsqlDbType.Bytea, data);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task InsertRunItemAsync(NpgsqlConnection conn, NpgsqlTransaction tran,
        long runId, long itemId, string itemName, string status, int expectedQuantity,
        int actualQuantity, string? comment)
    {
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO inventory_run_items
                (inventory_run_id, material_item_id, item_name_snapshot, status,
                 expected_quantity_snapshot, actual_quantity, comment,
                 structural_division_snapshot, warehouse_snapshot, ens_code_snapshot,
                 account_code_snapshot, mol_snapshot, storage_location_snapshot, unit_snapshot)
            SELECT @runId, item.id, @itemName, @status, @expectedQuantity, @actualQuantity, @comment,
                   COALESCE(assigned.position_data->>'structuralDivision', item.structural_division),
                   COALESCE(assigned.position_data->>'warehouse', item.warehouse),
                   COALESCE(assigned.position_data->>'ensCode', item.ens_code),
                   COALESCE(assigned.position_data->>'accountCode', item.account_code),
                   COALESCE(assigned.position_data->>'mol', item.mol),
                   COALESCE(assigned.position_data->>'storageLocation', item.storage_location),
                   COALESCE(assigned.position_data->>'unit', item.unit)
            FROM material_items item
            JOIN inventory_runs run ON run.id = @runId
            LEFT JOIN inventory_batch_materials assigned ON assigned.inventory_batch_id = run.batch_id
                AND assigned.qr_code_id = run.qr_code_id AND (assigned.position_data->>'itemId')::BIGINT = item.id
            WHERE item.id = @itemId", conn, tran);
        
        cmd.Parameters.AddWithValue("runId", runId);
        cmd.Parameters.AddWithValue("itemId", itemId);
        cmd.Parameters.AddWithValue("itemName", itemName);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("expectedQuantity", expectedQuantity);
        cmd.Parameters.AddWithValue("actualQuantity", actualQuantity);
        cmd.Parameters.AddWithValue("comment", string.IsNullOrWhiteSpace(comment) ? (object)DBNull.Value : comment.Trim());
        if (await cmd.ExecuteNonQueryAsync() == 0)
            throw new InvalidOperationException("Не удалось сохранить снимок реквизитов позиции инвентаризации.");
    }

    /// <summary>Возвращает строки общей инвентаризации в плоском виде для таблицы и Excel.</summary>
    public async Task<List<InventoryBatchExportRow>> GetBatchExportRowsAsync(long batchId)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT box.title, COALESCE(run.scanned_qr, CASE WHEN RIGHT(qr.code, 2) = '#?'
                       THEN LEFT(qr.code, -1) || result.expected_quantity_snapshot::TEXT END, qr.code),
                   COALESCE(result.structural_division_snapshot, ''),
                   COALESCE(result.warehouse_snapshot, ''),
                   result.item_name_snapshot,
                   COALESCE(result.ens_code_snapshot, ''),
                   COALESCE(result.account_code_snapshot, ''),
                   COALESCE(result.mol_snapshot, ''),
                   COALESCE(result.storage_location_snapshot, ''),
                   COALESCE(result.unit_snapshot, ''),
                   result.expected_quantity_snapshot, result.actual_quantity,
                   CASE WHEN result.actual_quantity < result.expected_quantity_snapshot THEN 'shortage'
                        WHEN result.actual_quantity > result.expected_quantity_snapshot THEN 'surplus'
                        ELSE 'present' END,
                   COALESCE(NULLIF(BTRIM(result.comment), ''), NULLIF(BTRIM(run.report_note), ''), ''),
                   COALESCE(userRow.full_name, ''),
                   COALESCE(d.name, userRow.department, ''),
                   run.completed_at,
                   run.id,
                   (
                       SELECT MIN(photo.attachment_index)
                       FROM inventory_run_attachments photo
                       WHERE photo.inventory_run_id = run.id
                         AND photo.attachment_type = 'photo'
                   )
            FROM inventory_runs run
            JOIN inventory_run_items result ON result.inventory_run_id = run.id
            JOIN materials box ON box.id = run.material_id
            JOIN qr_codes qr ON qr.id = run.qr_code_id
            LEFT JOIN inventory_batch_materials assigned
                   ON assigned.inventory_batch_id = run.batch_id AND assigned.qr_code_id = run.qr_code_id
            LEFT JOIN inventory_archive.users userRow ON userRow.id = run.legacy_user_id
            LEFT JOIN inventory_batches b ON b.id = run.batch_id
            LEFT JOIN departments d ON d.code = b.department_code
            WHERE run.batch_id = @batchId
            ORDER BY assigned.sort_order NULLS LAST, qr.code, result.item_name_snapshot", conn);
        cmd.Parameters.AddWithValue("batchId", batchId);

        var rows = new List<InventoryBatchExportRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new InventoryBatchExportRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetInt32(10), reader.GetInt32(11),
                reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
                reader.GetDateTime(16), reader.GetInt64(17),
                reader.IsDBNull(18) ? null : reader.GetInt32(18)));
        }
        return rows;
    }

    /// <summary>Возвращает только поля, нужные выпадающим спискам инвентаризаций.</summary>
    public async Task<List<object>> GetBatchOptionsAsync()
    {
        await using var command = _dataSource.CreateCommand(@"
            SELECT batch.id, batch.inventory_title, department.name, batch.started_at
            FROM inventory_batches batch
            LEFT JOIN departments department ON department.code = batch.department_code
            WHERE EXISTS (
                SELECT 1 FROM inventory_batch_materials assigned WHERE assigned.inventory_batch_id = batch.id
            )
            ORDER BY batch.started_at DESC, batch.id DESC");
        var options = new List<object>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            long id = reader.GetInt64(0);
            options.Add(new
            {
                id,
                title = reader.IsDBNull(1) ? $"Опись №{id}" : reader.GetString(1),
                department = reader.IsDBNull(2) ? null : reader.GetString(2),
                startedAt = reader.GetDateTime(3)
            });
        }
        return options;
    }

    /// <summary>Список общих проверок для администраторской панели.</summary>
    public async Task<List<object>> GetBatchesAsync(int limit)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT batch.id, batch.expected_material_count, batch.status, batch.started_at,
                   batch.completed_at,
                   COALESCE(batch.inventory_title, 'Старая инвентаризация'),
                   COUNT(DISTINCT run.id) AS boxes_completed,
                   COUNT(DISTINCT run_item.id) AS positions_count, department.name
            FROM inventory_batches batch
            LEFT JOIN departments department ON department.code = batch.department_code
            LEFT JOIN inventory_runs run ON run.batch_id = batch.id
            LEFT JOIN inventory_run_items run_item ON run_item.inventory_run_id = run.id
            GROUP BY batch.id, department.name
            ORDER BY batch.started_at DESC
            LIMIT @limit", conn);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 500));

        var batches = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            batches.Add(new
            {
                id = reader.GetInt64(0),
                expectedPositionCount = reader.GetInt32(1),
                status = reader.GetString(2),
                startedAt = reader.GetDateTime(3),
                completedAt = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                title = reader.GetString(5),
                completedPositionCount = reader.GetInt64(6),
                positionCount = reader.GetInt64(7),
                department = reader.IsDBNull(8) ? null : reader.GetString(8),
                excelUrl = $"/api/admin/inventory/batches/{reader.GetInt64(0)}/excel"
            });
        }
        return batches;
    }
}
