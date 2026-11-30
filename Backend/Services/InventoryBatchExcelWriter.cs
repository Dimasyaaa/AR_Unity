using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Backend.Data;

namespace Backend.Services;

/// <summary>Заполняет исходный бланк описи результатами общей инвентаризации.</summary>
public static class InventoryBatchExcelWriter
{
    private const string TemplateResourceName = "Backend.InventoryOpisTemplate.xlsx";
    private const string Sheet2RelationshipsPath = "xl/worksheets/_rels/sheet2.xml.rels";
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string PackageRelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string OfficeRelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const int FirstItemRow = 11;
    private const int LastTemplateItemRow = 118;
    private const int TemplateItemRowCount = LastTemplateItemRow - FirstItemRow + 1;
    private const int FirstFooterRow = LastTemplateItemRow + 2;
    private const int ExcelMaximumRow = 1_048_576;

    private static readonly XNamespace SheetNamespace = SpreadsheetNamespace;
    private static readonly XNamespace PackageRelationships = PackageRelationshipsNamespace;
    private static readonly XNamespace OfficeRelationships = OfficeRelationshipsNamespace;
    private static readonly Regex CellReferencePattern = new(@"(?<column>\$?[A-Z]{1,3})(?<row>\$?\d+)", RegexOptions.Compiled);
    private static readonly Regex RangeReferencePattern = new(
        @"\$?[A-Z]{1,3}\$?\d+(?::\$?[A-Z]{1,3}\$?\d+)?", RegexOptions.Compiled);

    private sealed record SheetHyperlink(string CellReference, string RelationshipId);

    /// <summary>Заполняет два листа исходной описи и добавляет ссылки на фотофиксацию.</summary>
    public static byte[] Create(IReadOnlyList<InventoryBatchExportRow> rows, byte[]? workbookTemplate,
        string serverBaseUrl)
    {
        if (rows.Count == 0)
            throw new ArgumentException("Нельзя сформировать опись без строк инвентаризации.", nameof(rows));

        DateTime inventoryDate = rows.Max(row => row.CompletedAt).ToLocalTime().Date;
        List<string> divisions = GetDistinctValues(rows.Select(row => row.StructuralDivision));
        List<string> molNames = GetDistinctValues(rows.Select(row => row.Mol));

        using Stream template = OpenTemplate(workbookTemplate);
        using var sourceArchive = new ZipArchive(template, ZipArchiveMode.Read, leaveOpen: true);
        List<string> sharedStrings = ReadSharedStrings(sourceArchive);
        Dictionary<string, string> photoTargets = BuildPhotoTargets(rows, serverBaseUrl);
        XDocument? sheet2Relationships = null;
        List<SheetHyperlink> sheetHyperlinks = new();

        if (photoTargets.Count > 0)
        {
            sheet2Relationships = ReadWorksheetRelationships(sourceArchive);
            sheetHyperlinks = AddPhotoRelationships(sheet2Relationships, photoTargets);
        }

        using var output = new MemoryStream();
        bool wroteSheet2Relationships = false;
        using (var resultArchive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (ZipArchiveEntry entry in sourceArchive.Entries)
            {
                ZipArchiveEntry destination = resultArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using Stream source = entry.Open();
                using Stream target = destination.Open();

                if (entry.FullName == "xl/worksheets/sheet1.xml")
                {
                    XDocument sheet = XDocument.Load(source, LoadOptions.PreserveWhitespace);
                    FillReceiptSheet(sheet, inventoryDate, divisions, molNames, sharedStrings);
                    sheet.Save(target, SaveOptions.DisableFormatting);
                }
                else if (entry.FullName == "xl/worksheets/sheet2.xml")
                {
                    XDocument sheet = XDocument.Load(source, LoadOptions.PreserveWhitespace);
                    FillCountSheet(sheet, rows, inventoryDate, molNames, photoTargets);
                    AddSheetHyperlinks(sheet, sheetHyperlinks);
                    sheet.Save(target, SaveOptions.DisableFormatting);
                }
                else if (entry.FullName == Sheet2RelationshipsPath && sheet2Relationships is not null)
                {
                    sheet2Relationships.Save(target, SaveOptions.DisableFormatting);
                    wroteSheet2Relationships = true;
                }
                else
                {
                    source.CopyTo(target);
                }
            }

            // Некоторые загруженные книги не содержат отдельного файла связей второго листа.
            if (sheet2Relationships is not null && sheetHyperlinks.Count > 0 && !wroteSheet2Relationships)
            {
                ZipArchiveEntry relationshipsEntry = resultArchive.CreateEntry(
                    Sheet2RelationshipsPath, CompressionLevel.Optimal);
                using Stream relationshipsStream = relationshipsEntry.Open();
                sheet2Relationships.Save(relationshipsStream, SaveOptions.DisableFormatting);
            }
        }

        return output.ToArray();
    }

    /// <summary>Открывает шаблон, включённый в сборку, чтобы серверу не нужен был отдельный файл рядом.</summary>
    private static Stream OpenTemplate(byte[]? workbookTemplate)
    {
        if (workbookTemplate is { Length: > 0 })
            return new MemoryStream(workbookTemplate, writable: false);

        return typeof(InventoryBatchExcelWriter).Assembly.GetManifestResourceStream(TemplateResourceName)
            ?? throw new InvalidOperationException("В сборку не включён шаблон инвентаризационной описи.");
    }

    /// <summary>Считывает общие текстовые значения исходной книги для замены текста в её ячейках.</summary>
    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        ZipArchiveEntry? entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return new List<string>();
        using Stream stream = entry.Open();
        XDocument document = XDocument.Load(stream);
        return document.Root?.Elements(SheetNamespace + "si")
            .Select(item => string.Concat(item.Descendants(SheetNamespace + "t").Select(text => text.Value)))
            .ToList() ?? new List<string>();
    }

    /// <summary>Заполняет дату, подразделение и известное имя МОЛ на листе-расписке.</summary>
    private static void FillReceiptSheet(XDocument sheet, DateTime date, IReadOnlyList<string> divisions,
        IReadOnlyList<string> molNames, IReadOnlyList<string> sharedStrings)
    {
        SetText(sheet, "B6", string.Join(", ", divisions));
        SetText(sheet, "A15", $"«{date.Day:00}»");
        SetText(sheet, "E15", GetMonthName(date.Month));
        SetText(sheet, "H15", $"{date.Year} г.");

        string declaration = GetText(sheet, "A20", sharedStrings);
        SetText(sheet, "A20", declaration.Replace("за ______ год", $"за {date.Year} год", StringComparison.Ordinal));

        // Имя МОЛ вписываем только тогда, когда оно однозначно для всей проверки.
        if (molNames.Count == 1)
            SetText(sheet, "G25", molNames[0]);
    }

    /// <summary>Заполняет реквизиты и одиннадцать столбцов бланка подсчёта.</summary>
    private static void FillCountSheet(XDocument sheet, IReadOnlyList<InventoryBatchExportRow> rows,
        DateTime date, IReadOnlyList<string> molNames, IReadOnlyDictionary<string, string> photoTargets)
    {
        SetNumber(sheet, "D7", ToExcelDate(date));

        int extraRows = Math.Max(0, rows.Count - TemplateItemRowCount);
        EnsureItemRows(sheet, rows.Count);

        for (int index = 0; index < rows.Count; index++)
        {
            InventoryBatchExportRow row = rows[index];
            int rowNumber = FirstItemRow + index;
            SetText(sheet, $"A{rowNumber}", row.StructuralDivision);
            SetText(sheet, $"B{rowNumber}", row.Warehouse);
            SetText(sheet, $"C{rowNumber}", row.ItemName);
            SetText(sheet, $"D{rowNumber}", row.EnsCode);
            SetText(sheet, $"E{rowNumber}", row.AccountCode);
            SetText(sheet, $"F{rowNumber}", row.Mol);
            SetText(sheet, $"G{rowNumber}", row.StorageLocation);
            SetText(sheet, $"H{rowNumber}", row.Unit);
            SetNumber(sheet, $"I{rowNumber}", row.ActualQuantity);
            SetText(sheet, $"J{rowNumber}", row.Comment);

            string photoCell = $"K{rowNumber}";
            SetText(sheet, photoCell,
                photoTargets.ContainsKey(photoCell) ? "Открыть фото" : "Нет фото",
                $"J{rowNumber}");
        }

        // Расширяем форму отдельным столбцом, не меняя исходный файл-шаблон.
        SetText(sheet, "K9", "Фотофиксация", "J9");
        SetNumber(sheet, "K10", 11, "J10");
        EnsurePhotoColumn(sheet);

        // В нижней строке бланка оставляем имя МОЛ; подпись и должность сотрудник заполнит сам.
        if (molNames.Count == 1)
            SetText(sheet, $"H{129 + extraRows}", molNames[0]);
    }

    /// <summary>Добавляет строки таблицы перед подписью комиссии, если данных больше вместимости бланка.</summary>
    private static void EnsureItemRows(XDocument sheet, int itemCount)
    {
        int extraRows = itemCount - TemplateItemRowCount;
        if (extraRows <= 0) return;
        if (extraRows > ExcelMaximumRow - FirstFooterRow)
            throw new InvalidOperationException("Количество позиций превышает допустимый размер листа Excel.");

        XElement root = sheet.Root ?? throw new InvalidDataException("Лист Excel не содержит корневого элемента.");
        XElement sheetData = root.Element(SheetNamespace + "sheetData")
            ?? throw new InvalidDataException("В шаблоне не найден блок строк листа.");

        // Сдвигаем нижнюю часть листа, освобождая место перед последней строкой таблицы.
        foreach (XElement row in sheetData.Elements(SheetNamespace + "row").ToList())
        {
            int currentRow = GetRowNumber(row);
            if (currentRow >= LastTemplateItemRow)
                SetRowNumber(row, currentRow + extraRows);
        }

        XElement bodyRow = sheetData.Elements(SheetNamespace + "row")
            .FirstOrDefault(row => GetRowNumber(row) == LastTemplateItemRow - 2)
            ?? throw new InvalidDataException("В шаблоне не найдена строка для продолжения таблицы.");

        for (int index = 0; index < extraRows; index++)
        {
            int insertedRowNumber = LastTemplateItemRow + index;
            XElement insertedRow = new(bodyRow);
            SetRowNumber(insertedRow, insertedRowNumber);
            XElement beforeRow = sheetData.Elements(SheetNamespace + "row")
                .First(row => GetRowNumber(row) == LastTemplateItemRow + extraRows);
            beforeRow.AddBeforeSelf(insertedRow);
        }

        ShiftWorksheetReferences(root, LastTemplateItemRow, extraRows);
    }

    /// <summary>Обновляет ссылки на строки после расширения бланка.</summary>
    private static void ShiftWorksheetReferences(XElement root, int firstShiftedRow, int offset)
    {
        foreach (XAttribute attribute in root.DescendantsAndSelf().Attributes().ToList())
        {
            if (attribute.Name.LocalName is not ("ref" or "sqref")) continue;
            attribute.Value = RangeReferencePattern.Replace(attribute.Value,
                range => ShiftRange(range.Value, firstShiftedRow, offset));
        }

        foreach (XElement breakRow in root.Descendants(SheetNamespace + "brk"))
        {
            XAttribute? id = breakRow.Attribute("id");
            if (id is not null && int.TryParse(id.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int row)
                && row >= firstShiftedRow)
                id.Value = (row + offset).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string ShiftRange(string reference, int firstShiftedRow, int offset) =>
        CellReferencePattern.Replace(reference, match =>
        {
            string rowText = match.Groups["row"].Value;
            bool absolute = rowText.StartsWith('$');
            string digits = absolute ? rowText[1..] : rowText;
            if (!int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int row) || row < firstShiftedRow)
                return match.Value;

            string shiftedRow = (row + offset).ToString(CultureInfo.InvariantCulture);
            return match.Groups["column"].Value + (absolute ? "$" : string.Empty) + shiftedRow;
        });

    private static int GetRowNumber(XElement row) =>
        int.Parse((string?)row.Attribute("r") ?? "0", CultureInfo.InvariantCulture);

    private static void SetRowNumber(XElement row, int rowNumber)
    {
        row.SetAttributeValue("r", rowNumber.ToString(CultureInfo.InvariantCulture));
        foreach (XElement cell in row.Elements(SheetNamespace + "c"))
        {
            XAttribute? reference = cell.Attribute("r");
            if (reference is not null)
                reference.Value = ShiftRange(reference.Value, 0, rowNumber - GetCellRow(reference.Value));
        }
    }

    private static int GetCellRow(string reference)
    {
        Match match = CellReferencePattern.Match(reference);
        return match.Success
            ? int.Parse(match.Groups["row"].Value.TrimStart('$'), CultureInfo.InvariantCulture)
            : 0;
    }

    /// <summary>Возвращает текст ячейки, в том числе если исходный файл хранит его в общем списке строк.</summary>
    private static string GetText(XDocument sheet, string reference, IReadOnlyList<string> sharedStrings)
    {
        XElement cell = FindCell(sheet, reference);
        XElement? inlineText = cell.Element(SheetNamespace + "is");
        if (inlineText is not null)
            return string.Concat(inlineText.Descendants(SheetNamespace + "t").Select(text => text.Value));

        string value = cell.Element(SheetNamespace + "v")?.Value ?? string.Empty;
        if ((string?)cell.Attribute("t") == "s" &&
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) &&
            index >= 0 && index < sharedStrings.Count)
            return sharedStrings[index];

        return value;
    }

    private static void SetText(XDocument sheet, string reference, string? value)
        => SetText(sheet, reference, value, null);

    /// <summary>Записывает текст и при необходимости копирует оформление соседней ячейки.</summary>
    private static void SetText(XDocument sheet, string reference, string? value, string? styleSource)
    {
        XElement cell = FindOrCreateCell(sheet, reference, styleSource);
        cell.SetAttributeValue("t", "inlineStr");
        cell.RemoveNodes();
        cell.Add(new XElement(SheetNamespace + "is",
            new XElement(SheetNamespace + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value ?? string.Empty)));
    }

    private static void SetNumber(XDocument sheet, string reference, int value) =>
        SetNumber(sheet, reference, value.ToString(CultureInfo.InvariantCulture), null);

    private static void SetNumber(XDocument sheet, string reference, int value, string? styleSource) =>
        SetNumber(sheet, reference, value.ToString(CultureInfo.InvariantCulture), styleSource);

    private static void SetNumber(XDocument sheet, string reference, double value) =>
        SetNumber(sheet, reference, value.ToString("R", CultureInfo.InvariantCulture), null);

    private static void SetNumber(XDocument sheet, string reference, string value, string? styleSource)
    {
        XElement cell = FindOrCreateCell(sheet, reference, styleSource);
        cell.Attribute("t")?.Remove();
        cell.RemoveNodes();
        cell.Add(new XElement(SheetNamespace + "v", value));
    }

    /// <summary>Создаёт абсолютные ссылки на первые фотографии каждой проверки QR-кода.</summary>
    private static Dictionary<string, string> BuildPhotoTargets(
        IReadOnlyList<InventoryBatchExportRow> rows, string serverBaseUrl)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!rows.Any(row => row.PhotoIndex is >= 0))
            return targets;

        if (!Uri.TryCreate(serverBaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out Uri? baseUri))
            throw new ArgumentException("Не удалось определить адрес сервера для ссылок на фото.", nameof(serverBaseUrl));

        for (int index = 0; index < rows.Count; index++)
        {
            InventoryBatchExportRow row = rows[index];
            if (row.PhotoIndex is not int photoIndex || photoIndex < 0)
                continue;

            string relativePath = $"api/admin/inventory/runs/{row.InventoryRunId}/media/photo/{photoIndex}";
            targets[$"K{FirstItemRow + index}"] = new Uri(baseUri, relativePath).AbsoluteUri;
        }

        return targets;
    }

    /// <summary>Добавляет в книгу внешние отношения, на которые будут ссылаться ячейки фото.</summary>
    private static List<SheetHyperlink> AddPhotoRelationships(
        XDocument relationshipsDocument, IReadOnlyDictionary<string, string> photoTargets)
    {
        XElement root = relationshipsDocument.Root
            ?? throw new InvalidDataException("Файл связей листа Excel не содержит корневого элемента.");
        XNamespace relationshipNamespace = root.Name.Namespace;

        int nextId = root.Elements(relationshipNamespace + "Relationship")
            .Select(relationship => (string?)relationship.Attribute("Id"))
            .Select(id => id is not null && id.StartsWith("rId", StringComparison.Ordinal) &&
                          int.TryParse(id.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                ? value
                : 0)
            .DefaultIfEmpty(0)
            .Max();

        var hyperlinks = new List<SheetHyperlink>(photoTargets.Count);
        foreach ((string cellReference, string url) in photoTargets)
        {
            string relationshipId;
            do
            {
                relationshipId = $"rId{++nextId}";
            }
            while (root.Elements(relationshipNamespace + "Relationship")
                .Any(relationship => (string?)relationship.Attribute("Id") == relationshipId));

            root.Add(new XElement(relationshipNamespace + "Relationship",
                new XAttribute("Id", relationshipId),
                new XAttribute("Type", OfficeRelationshipsNamespace + "/hyperlink"),
                new XAttribute("Target", url),
                new XAttribute("TargetMode", "External")));
            hyperlinks.Add(new SheetHyperlink(cellReference, relationshipId));
        }

        return hyperlinks;
    }

    /// <summary>Связывает ячейки столбца «Фотофиксация» с URL, сохранёнными в отношениях листа.</summary>
    private static void AddSheetHyperlinks(XDocument sheet, IReadOnlyList<SheetHyperlink> hyperlinks)
    {
        XElement root = sheet.Root
            ?? throw new InvalidDataException("Лист Excel не содержит корневого элемента.");
        XElement? existing = root.Element(SheetNamespace + "hyperlinks");
        if (existing is not null)
        {
            foreach (XElement oldLink in existing.Elements(SheetNamespace + "hyperlink")
                         .Where(link => ((string?)link.Attribute("ref"))?.StartsWith("K", StringComparison.Ordinal) == true)
                         .ToList())
                oldLink.Remove();

            if (!existing.Elements().Any())
            {
                existing.Remove();
                existing = null;
            }
        }

        if (hyperlinks.Count == 0)
            return;

        XElement linkContainer = existing ?? new XElement(SheetNamespace + "hyperlinks");
        foreach (SheetHyperlink hyperlink in hyperlinks)
        {
            linkContainer.Add(new XElement(SheetNamespace + "hyperlink",
                new XAttribute("ref", hyperlink.CellReference),
                new XAttribute(OfficeRelationships + "id", hyperlink.RelationshipId)));
        }

        if (existing is not null)
            return;

        XElement? pageMargins = root.Element(SheetNamespace + "pageMargins");
        if (pageMargins is not null)
            pageMargins.AddBeforeSelf(linkContainer);
        else
            root.Add(linkContainer);
    }

    /// <summary>Добавляет столбец K в размер листа и задаёт для него читаемую ширину.</summary>
    private static void EnsurePhotoColumn(XDocument sheet)
    {
        XElement root = sheet.Root
            ?? throw new InvalidDataException("Лист Excel не содержит корневого элемента.");
        XElement? columns = root.Element(SheetNamespace + "cols");
        if (columns is null)
        {
            columns = new XElement(SheetNamespace + "cols");
            XElement? sheetData = root.Element(SheetNamespace + "sheetData");
            if (sheetData is null)
                throw new InvalidDataException("В шаблоне не найден блок строк листа.");
            sheetData.AddBeforeSelf(columns);
        }

        XElement? photoColumn = columns.Elements(SheetNamespace + "col")
            .FirstOrDefault(column => (string?)column.Attribute("min") == "11");
        if (photoColumn is null)
        {
            photoColumn = new XElement(SheetNamespace + "col",
                new XAttribute("min", "11"), new XAttribute("max", "11"));
            XElement? nextColumn = columns.Elements(SheetNamespace + "col")
                .FirstOrDefault(column => int.TryParse((string?)column.Attribute("min"), out int min) && min > 11);
            if (nextColumn is null)
                columns.Add(photoColumn);
            else
                nextColumn.AddBeforeSelf(photoColumn);
        }

        photoColumn.SetAttributeValue("width", "20");
        photoColumn.SetAttributeValue("customWidth", "1");

        foreach (XElement row in root.Element(SheetNamespace + "sheetData")?.Elements(SheetNamespace + "row")
                     ?? Enumerable.Empty<XElement>())
            row.SetAttributeValue("spans", "1:11");

        XElement? dimension = root.Element(SheetNamespace + "dimension");
        XElement? sheetDataRoot = root.Element(SheetNamespace + "sheetData");
        int lastRow = sheetDataRoot?.Elements(SheetNamespace + "row")
            .Select(GetRowNumber).DefaultIfEmpty(FirstItemRow).Max() ?? FirstItemRow;
        dimension?.SetAttributeValue("ref", $"A1:K{lastRow}");
    }

    /// <summary>Читает текущие связи листа или создаёт пустой документ для новых ссылок.</summary>
    private static XDocument ReadWorksheetRelationships(ZipArchive archive)
    {
        ZipArchiveEntry? entry = archive.GetEntry(Sheet2RelationshipsPath);
        if (entry is null)
            return new XDocument(new XElement(PackageRelationships + "Relationships"));

        using Stream stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static XElement FindCell(XDocument sheet, string reference) =>
        sheet.Root?.Descendants(SheetNamespace + "c")
            .FirstOrDefault(cell => (string?)cell.Attribute("r") == reference)
        ?? throw new InvalidDataException($"В шаблоне не найдена ячейка {reference}.");

    /// <summary>Возвращает ячейку или создаёт её рядом с существующими, копируя заданный стиль.</summary>
    private static XElement FindOrCreateCell(XDocument sheet, string reference, string? styleSource)
    {
        XElement? existing = sheet.Root?.Descendants(SheetNamespace + "c")
            .FirstOrDefault(cell => (string?)cell.Attribute("r") == reference);
        if (existing is not null)
            return existing;

        XElement root = sheet.Root
            ?? throw new InvalidDataException("Лист Excel не содержит корневого элемента.");
        XElement sheetData = root.Element(SheetNamespace + "sheetData")
            ?? throw new InvalidDataException("В шаблоне не найден блок строк листа.");
        int rowNumber = GetCellRow(reference);
        XElement row = sheetData.Elements(SheetNamespace + "row")
            .FirstOrDefault(item => GetRowNumber(item) == rowNumber)
            ?? throw new InvalidDataException($"В шаблоне не найдена строка {rowNumber}.");

        var cell = new XElement(SheetNamespace + "c", new XAttribute("r", reference));
        if (!string.IsNullOrWhiteSpace(styleSource))
        {
            XAttribute? style = FindCell(sheet, styleSource).Attribute("s");
            if (style is not null)
                cell.SetAttributeValue("s", style.Value);
        }

        row.Add(cell);
        return cell;
    }

    private static double ToExcelDate(DateTime date) =>
        (date.Date - new DateTime(1899, 12, 30)).TotalDays;

    private static string GetMonthName(int month) => month switch
    {
        1 => "января", 2 => "февраля", 3 => "марта", 4 => "апреля",
        5 => "мая", 6 => "июня", 7 => "июля", 8 => "августа",
        9 => "сентября", 10 => "октября", 11 => "ноября", 12 => "декабря",
        _ => throw new ArgumentOutOfRangeException(nameof(month))
    };

    private static List<string> GetDistinctValues(IEnumerable<string> values) => values
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}
