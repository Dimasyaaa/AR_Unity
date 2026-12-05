using Npgsql;

namespace Backend.Data;

internal static class InventorySchema
{
    /// <summary>Проверяет наличие таблиц МТР перед запуском API.</summary>
    public static async Task ValidateAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(@"
            SELECT string_agg(table_name, ', ' ORDER BY table_name)
            FROM unnest(@requiredTables) AS required(table_name)
            WHERE to_regclass(table_name) IS NULL");
        command.Parameters.AddWithValue("requiredTables", new[]
        {
            "public.departments", "public.qr_codes",
            "public.materials", "public.material_items", "public.material_photos",
            "public.inventory_batches", "public.inventory_batch_materials",
            "public.inventory_runs", "public.inventory_run_items", "public.inventory_run_attachments",
            "public.inventory_sessions", "inventory_archive.users"
        });

        if (await command.ExecuteScalarAsync() is string missingTables)
        {
            throw new InvalidOperationException(
                $"В PostgreSQL отсутствуют таблицы: {missingTables}. " +
                "Проверьте строку подключения и восстановите полный дамп с актуальной схемой МТР.");
        }
    }

    /// <summary>Добавляет поля для паролей и реквизитов строки описи в существующие таблицы.</summary>
    public static async Task EnsureDepartmentFieldsAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(@"
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_attribute WHERE attrelid = 'public.departments'::regclass
                    AND attname = 'password_hash' AND NOT attisdropped
                ) THEN
                    ALTER TABLE public.departments ADD COLUMN IF NOT EXISTS password_hash TEXT;
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM pg_attribute WHERE attrelid = 'public.inventory_batch_materials'::regclass
                    AND attname = 'position_data' AND NOT attisdropped
                ) THEN
                    ALTER TABLE public.inventory_batch_materials ADD COLUMN IF NOT EXISTS position_data JSONB;
                END IF;
                IF NOT EXISTS (
                    SELECT 1 FROM pg_attribute WHERE attrelid = 'public.inventory_runs'::regclass
                    AND attname = 'scanned_qr' AND NOT attisdropped
                ) THEN
                    ALTER TABLE public.inventory_runs ADD COLUMN IF NOT EXISTS scanned_qr TEXT;
                END IF;
            END; $$;");
        await command.ExecuteNonQueryAsync();
    }
}
