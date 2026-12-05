using Backend.Helpers;
using ArInventory.Local;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Backend.Services;

/// <summary>Импортирует опись в общую инвентаризацию и связывает каждую строку с QR-кодом.</summary>
public sealed class InventoryImportService
{
    private const int MaximumWorkbookSize = 20 * 1024 * 1024;
    private const long InventoryLockId = 746231885412501;
    private static readonly JsonSerializerOptions PositionJson = new(JsonSerializerDefaults.Web);
    private readonly NpgsqlDataSource _dataSource;

    public InventoryImportService(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    /// <summary>Читает книгу и возвращает строки для предварительного просмотра в админке.</summary>
    public List<InventoryOpisRow> Preview(byte[] workbookBytes) => InventoryOpisExcelReader.Read(workbookBytes);

    /// <summary>Создаёт опись для отдела и связывает её строки с QR-кодами.</summary>
    public async Task<(long batchId, Guid clientBatchId, int positionCount)> StartAsync(
        byte[] workbookBytes,
        string fileName,
        string departmentCode)
    {
        if (!InventoryDepartments.IsValid(departmentCode))
            throw new InvalidDataException("Выберите отдел: склад или офисное помещение.");

        if (workbookBytes.Length == 0 || workbookBytes.Length > MaximumWorkbookSize)
            throw new InvalidDataException("Размер Excel-файла должен быть от 1 байта до 20 МБ.");

        List<InventoryOpisRow> rows = InventoryOpisExcelReader.Read(workbookBytes);
        ValidateRows(rows);
        var payloads = rows.Select(row => row.AccountingQuantity is int quantity
            ? QrHelper.CreateInventoryPayload(row.EnsCode, quantity)
            : InventoryQr.PendingCode(row.EnsCode)).ToList();
        string? duplicateEns = rows.Select(row => row.EnsCode.Trim()).GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateEns is not null)
            throw new InvalidDataException($"В описи повторяется код МТР «{duplicateEns}».");

        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await LockAvailableDepartmentAsync(connection, transaction, departmentCode);

        Guid clientBatchId = Guid.NewGuid();
        string safeFileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeFileName)) safeFileName = "Инвентаризационная_опись.xlsx";

        long batchId;
        await using (var batchCommand = new NpgsqlCommand(@"
            INSERT INTO inventory_batches
                (client_batch_id, expected_material_count, status, started_at,
                 inventory_title, source_file_name, source_file_data, department_code)
            VALUES (@clientBatchId, @positionCount, 'assigned', NOW(),
                    @title, @fileName, @fileData, @departmentCode)
            RETURNING id", connection, transaction))
        {
            batchCommand.Parameters.AddWithValue("clientBatchId", clientBatchId);
            batchCommand.Parameters.AddWithValue("positionCount", rows.Count);
            batchCommand.Parameters.AddWithValue("title", Path.GetFileNameWithoutExtension(safeFileName));
            batchCommand.Parameters.AddWithValue("fileName", safeFileName);
            batchCommand.Parameters.Add("fileData", NpgsqlDbType.Bytea).Value = workbookBytes;
            batchCommand.Parameters.AddWithValue("departmentCode", departmentCode);
            batchId = (long)(await batchCommand.ExecuteScalarAsync())!;
        }

        for (int index = 0; index < rows.Count; index++)
        {
            InventoryOpisRow row = rows[index];
            string qrPayload = payloads[index];
            long qrCodeId = await UpsertQrAsync(connection, transaction, qrPayload, row.ItemName);
            long boxId = await UpsertBoxAsync(connection, transaction, qrCodeId, row.ItemName);
            long itemId = await GetOrCreateMaterialItemAsync(connection, transaction, boxId, row);
            await AddBatchQrAsync(connection, transaction, batchId, qrCodeId, index + 1, itemId, row);
        }

        await transaction.CommitAsync();
        return (batchId, clientBatchId, rows.Count);
    }

    /// <summary>Возвращает активные описи для главного экрана.</summary>
    public async Task<List<object>> GetCurrentAsync()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(@"
            SELECT batch.id, batch.inventory_title, batch.source_file_name, batch.expected_material_count,
                   batch.status, batch.started_at, COUNT(DISTINCT run.id)::INT AS completed_count,
                   batch.department_code, department.name
            FROM inventory_batches batch
            LEFT JOIN departments department ON department.code = batch.department_code
            LEFT JOIN inventory_runs run ON run.batch_id = batch.id
            WHERE (batch.source_file_data IS NOT NULL OR batch.department_code IS NOT NULL)
              AND batch.status IN ('assigned', 'in_progress')
            GROUP BY batch.id, department.name
            ORDER BY batch.started_at DESC, batch.id DESC", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var current = new List<object>();
        while (await reader.ReadAsync())
        {
            current.Add(new
            {
                id = reader.GetInt64(0),
                title = reader.IsDBNull(1) ? $"Опись №{reader.GetInt64(0)}" : reader.GetString(1),
                fileName = reader.IsDBNull(2) ? null : reader.GetString(2),
                expectedPositionCount = reader.GetInt32(3),
                status = reader.GetString(4),
                startedAt = reader.GetDateTime(5),
                completedPositionCount = reader.GetInt32(6),
                departmentCode = reader.IsDBNull(7) ? null : reader.GetString(7),
                department = reader.IsDBNull(8) ? null : reader.GetString(8)
            });
        }
        return current;
    }

    /// <summary>Назначает отдел старой активной описи, сохраняя исходный файл и уже отправленные результаты.</summary>
    public async Task<bool> AssignCurrentDepartmentAsync(long batchId, string departmentCode)
    {
        if (!InventoryDepartments.IsValid(departmentCode))
            throw new InvalidDataException("Выберите отдел: склад или офисное помещение.");

        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await LockAvailableDepartmentAsync(connection, transaction, departmentCode);
        await using var command = new NpgsqlCommand(@"
            UPDATE inventory_batches
            SET department_code = @departmentCode, updated_at = NOW()
            WHERE id = @batchId AND department_code IS NULL AND source_file_data IS NOT NULL
              AND status IN ('assigned', 'in_progress')", connection, transaction);
        command.Parameters.AddWithValue("batchId", batchId);
        command.Parameters.AddWithValue("departmentCode", departmentCode);
        bool assigned = await command.ExecuteNonQueryAsync() == 1;
        await transaction.CommitAsync();
        return assigned;
    }

    private static async Task LockAvailableDepartmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string departmentCode)
    {
        // Между проверкой и назначением другой запрос не сможет занять тот же отдел.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@lockId)", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("lockId", InventoryLockId);
            await lockCommand.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(@"
            SELECT EXISTS (
                SELECT 1 FROM inventory_batches
                WHERE department_code = @departmentCode AND status IN ('assigned', 'in_progress')
            )", connection, transaction);
        command.Parameters.AddWithValue("departmentCode", departmentCode);
        if (await command.ExecuteScalarAsync() is true)
            throw new InvalidOperationException("Для этого отдела уже есть активная опись. Сначала завершите её.");
    }

    /// <summary>Скачивает исходную книгу, чтобы итоговый экспорт сохранил её оформление.</summary>
    public async Task<(byte[] workbook, string fileName)?> GetSourceWorkbookAsync(long batchId)
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(@"
            SELECT source_file_data, source_file_name
            FROM inventory_batches
            WHERE id = @batchId AND source_file_data IS NOT NULL", connection);
        command.Parameters.AddWithValue("batchId", batchId);
        await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        if (!await reader.ReadAsync()) return null;
        return ((byte[])reader[0], reader.GetString(1));
    }

    /// <summary>Создаёт или повторно активирует QR для стабильной пары ЕНС и учётного количества.</summary>
    private static async Task<long> UpsertQrAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string payload, string itemName)
    {
        await using var find = new NpgsqlCommand(
            "SELECT id FROM qr_codes WHERE code = @code FOR UPDATE", connection, transaction);
        find.Parameters.AddWithValue("code", payload);
        object? existing = await find.ExecuteScalarAsync();
        if (existing is long existingId)
        {
            await using var update = new NpgsqlCommand(@"
                UPDATE qr_codes SET is_active = TRUE WHERE id = @id", connection, transaction);
            update.Parameters.AddWithValue("id", existingId);
            await update.ExecuteNonQueryAsync();
            return existingId;
        }

        await using var insert = new NpgsqlCommand(@"
            INSERT INTO qr_codes (code, object_name, is_active)
            VALUES (@code, @name, TRUE)
            RETURNING id", connection, transaction);
        insert.Parameters.AddWithValue("code", payload);
        insert.Parameters.AddWithValue("name", itemName);
        return (long)(await insert.ExecuteScalarAsync())!;
    }

    /// <summary>Связывает QR с карточкой, используя текущую модель карточки и не трогая её вложения.</summary>
    private static async Task<long> UpsertBoxAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long qrCodeId, string itemName)
    {
        await using var command = new NpgsqlCommand(@"
            INSERT INTO materials (qr_code_id, title, is_active)
            VALUES (@qrCodeId, @title, TRUE)
            ON CONFLICT (qr_code_id) DO UPDATE SET
                is_active = TRUE, updated_at = NOW()
            RETURNING id", connection, transaction);
        command.Parameters.AddWithValue("qrCodeId", qrCodeId);
        command.Parameters.AddWithValue("title", itemName);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Переиспользует каталог МТР, сохраняя реквизиты новой описи отдельно.</summary>
    private static async Task<long> GetOrCreateMaterialItemAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long boxId, InventoryOpisRow row)
    {
        var ids = new List<long>();
        await using (var find = new NpgsqlCommand(@"
            SELECT id FROM material_items WHERE material_id = @boxId AND is_active = TRUE ORDER BY id FOR UPDATE", connection, transaction))
        {
            find.Parameters.AddWithValue("boxId", boxId);
            await using var reader = await find.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        }

        if (ids.Count > 1)
            throw new InvalidOperationException($"QR «{row.EnsCode}» уже связан с несколькими позициями. Проверьте его в разделе МТР перед повторным импортом.");
        if (ids.Count == 1)
            return ids[0];

        await using var command = new NpgsqlCommand(@"
                INSERT INTO material_items
                    (material_id, name, description, sort_order, is_active, expected_quantity, model_type,
                     structural_division, warehouse, ens_code, account_code, mol, storage_location, unit)
                VALUES (@boxId, @name, '', 10, TRUE, @quantity, 'cube',
                        @division, @warehouse, @ens, @account, @mol, @location, @unit)
                RETURNING id", connection, transaction);

        command.Parameters.AddWithValue("boxId", boxId);
        command.Parameters.AddWithValue("name", row.ItemName);
        // Справочник требует положительное значение. Для строки описи без количества
        // фактическое учётное значение берётся из этикетки, а в position_data остаётся null.
        command.Parameters.AddWithValue("quantity", row.AccountingQuantity ?? 1);
        AddTextParameter(command, "division", row.StructuralDivision);
        AddTextParameter(command, "warehouse", row.Warehouse);
        AddTextParameter(command, "ens", row.EnsCode);
        AddTextParameter(command, "account", row.AccountCode);
        AddTextParameter(command, "mol", row.Mol);
        AddTextParameter(command, "location", row.StorageLocation);
        AddTextParameter(command, "unit", row.Unit);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Добавляет QR в перечень общей проверки, не создавая повторную связь.</summary>
    private static async Task AddBatchQrAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long batchId, long qrCodeId, int sortOrder, long itemId, InventoryOpisRow row)
    {
        await using var command = new NpgsqlCommand(@"
            INSERT INTO inventory_batch_materials (inventory_batch_id, qr_code_id, sort_order, position_data)
            VALUES (@batchId, @qrCodeId, @sortOrder, jsonb_build_object('itemId', @itemId) || @positionData)
            ON CONFLICT DO NOTHING", connection, transaction);
        command.Parameters.AddWithValue("batchId", batchId);
        command.Parameters.AddWithValue("qrCodeId", qrCodeId);
        command.Parameters.AddWithValue("sortOrder", sortOrder * 10);
        command.Parameters.AddWithValue("itemId", itemId);
        command.Parameters.Add("positionData", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(row, PositionJson);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Проверяет обязательные поля и ограничения до открытия транзакции записи.</summary>
    private static void ValidateRows(IReadOnlyList<InventoryOpisRow> rows)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            InventoryOpisRow row = rows[index];
            if (string.IsNullOrWhiteSpace(row.ItemName))
                throw new InvalidDataException($"В строке {row.SourceRowNumber} не заполнено наименование МТР.");
            if (string.IsNullOrWhiteSpace(row.EnsCode) || row.EnsCode.Length > 100 || row.EnsCode.Contains('#')
                || row.EnsCode.Contains('\r') || row.EnsCode.Contains('\n'))
                throw new InvalidDataException($"В строке {row.SourceRowNumber} некорректный ЕНС/СКК — он используется в QR.");
            if (row.AccountingQuantity is < 1 or > 100000)
                throw new InvalidDataException($"В строке {row.SourceRowNumber} укажите учётное количество от 1 до 100000.");
            if (new[] { row.StructuralDivision, row.Warehouse, row.AccountCode, row.Mol, row.StorageLocation, row.Unit }
                .Any(value => value.Length > 200))
                throw new InvalidDataException($"В строке {row.SourceRowNumber} одно из полей длиннее 200 символов.");
        }
    }

    /// <summary>Пишет пустые реквизиты как NULL, сохраняя SQL-тип параметра.</summary>
    private static void AddTextParameter(NpgsqlCommand command, string name, string value)
    {
        command.Parameters.Add(name, NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(value)
            ? DBNull.Value
            : value.Trim();
    }
}
