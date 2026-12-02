// Загрузка описи, проверка распознанных строк и запуск общей проверки в AR-приложении.
let selectedInventoryFile = null;
let inventoryPreviewRows = [];
let activeInventories = null;
let activeInventoryRequest = 0;
let inventoryImportInProgress = false;
let inventoryDepartmentCode = '';
let inventoryToAssignId = null;

// Показывает, какие отделы могут принять новую опись.
async function loadCurrentInventory() {
  const list = document.getElementById('current-inventory-list');
  const startButton = document.getElementById('open-inventory-import');
  const request = ++activeInventoryRequest;

  try {
    const response = await fetch(`${API}/api/admin/inventory/current`, { cache: 'no-store' });
    const data = await response.json();
    if (!response.ok) throw new Error(data.message || 'Сервер не вернул состояние описи.');

    if (request !== activeInventoryRequest) return;
    activeInventories = data.active;
    updateDepartmentOptions();
    startButton.disabled = !availableDepartments().length;
    startButton.textContent = startButton.disabled ? 'Оба отдела уже проводят инвентаризацию' : 'Начать инвентаризацию';

    const activeByDepartment = new Map(activeInventories.map(batch => [batch.departmentCode, batch]));
    const cards = departmentOptions().map(option =>
      renderCurrentInventory(option.textContent, activeByDepartment.get(option.value)));
    activeInventories.filter(batch => !batch.departmentCode)
      .forEach(batch => cards.push(renderCurrentInventory('Отдел не указан', batch)));
    list.innerHTML = cards.join('');
  } catch (error) {
    if (request !== activeInventoryRequest) return;
    activeInventories = null;
    updateDepartmentOptions();
    list.innerHTML = `<p class="hint">Не удалось загрузить описи: ${escapeHtml(error.message)}</p>`;
    startButton.disabled = true;
  }
}

function departmentOptions() {
  return Array.from(document.getElementById('inventory-department').options).filter(option => option.value);
}

function isDepartmentAvailable(code) {
  return Boolean(activeInventories && code && !activeInventories.some(batch => batch.departmentCode === code));
}

function availableDepartments() {
  return departmentOptions().filter(option => isDepartmentAvailable(option.value));
}

function updateDepartmentOptions() {
  const select = document.getElementById('inventory-department');
  departmentOptions().forEach(option => { option.disabled = !isDepartmentAvailable(option.value); });
  if (select.selectedOptions[0]?.disabled) select.value = '';
  document.getElementById('inventory-department-next').disabled = !availableDepartments().length;
}

function renderCurrentInventory(department, batch) {
  const canAssign = batch && !batch.departmentCode && availableDepartments().length;
  const done = Number(batch?.completedPositionCount) || 0;
  const total = Number(batch?.expectedPositionCount) || 0;
  return `<article class="current-inventory-card">
    <div>
      <span class="eyebrow">${escapeHtml(department)}</span>
      <h3>${escapeHtml(batch?.title || 'Активной описи нет')}</h3>
      <p class="hint">${batch ? `Проверено ${done} из ${total} позиций` : 'Можно назначить новую опись.'}</p>
    </div>
    ${canAssign ? `<button class="btn btn-secondary" type="button" onclick="showInventoryImport(${Number(batch.id)})">Указать отдел</button>` : ''}
  </article>`;
}

// Для новой описи отдел выбирается до файла. Старой описи можно указать отдел отдельно.
function showInventoryImport(batchId = null) {
  if (inventoryImportInProgress) return;
  if (!availableDepartments().length) {
    toast('Сейчас нет свободного отдела для новой описи.', 'error');
    return;
  }

  inventoryToAssignId = batchId;
  inventoryDepartmentCode = '';
  clearInventoryFile();
  document.getElementById('inventory-department').value = '';
  document.getElementById('inventory-import-heading').textContent = 'Выберите отдел';
  document.getElementById('inventory-department-next').textContent = inventoryToAssignId ? 'Назначить отдел' : 'Продолжить';
  document.getElementById('inventory-department-step').hidden = false;
  document.getElementById('inventory-file-step').hidden = true;
  const workflow = document.getElementById('inventory-import-workflow');
  if (workflow) {
    workflow.hidden = false;
    workflow.scrollIntoView({ behavior: 'smooth', block: 'start' });
    document.getElementById('inventory-department').focus({ preventScroll: true });
  }
}

async function confirmInventoryDepartment() {
  if (inventoryImportInProgress) return;
  const select = document.getElementById('inventory-department');
  if (!select.reportValidity()) return;
  if (!isDepartmentAvailable(select.value)) {
    toast('Этот отдел уже проводит инвентаризацию.', 'error');
    return;
  }

  inventoryDepartmentCode = select.value;
  if (!inventoryToAssignId) {
    document.getElementById('inventory-file-department').textContent = select.selectedOptions[0].textContent;
    document.getElementById('inventory-import-heading').textContent = 'Прикрепите Excel-опись';
    document.getElementById('inventory-department-step').hidden = true;
    document.getElementById('inventory-file-step').hidden = false;
    return;
  }

  inventoryImportInProgress = true;
  try {
    const response = await fetch(`${API}/api/admin/inventory/batches/${inventoryToAssignId}/department`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ departmentCode: inventoryDepartmentCode })
    });
    const data = await response.json();
    if (!response.ok) throw new Error(data.message || 'Не удалось назначить отдел.');

    document.getElementById('inventory-import-workflow').hidden = true;
    toast('Опись назначена выбранному отделу.');
    await loadCurrentInventory();
  } catch (error) {
    toast(error.message, 'error');
  } finally {
    inventoryImportInProgress = false;
  }
}

// Скрывает выбор описи без изменений в базе данных.
function hideInventoryImport() {
  if (inventoryImportInProgress) return;
  const workflow = document.getElementById('inventory-import-workflow');
  if (workflow) workflow.hidden = true;
  clearInventoryFile();
  inventoryDepartmentCode = '';
  inventoryToAssignId = null;
}

// Отправляет файл на предварительную проверку и показывает распознанные строки.
async function previewInventoryFile(file) {
  if (!file || !inventoryDepartmentCode || inventoryImportInProgress) return;
  if (!file.name.toLowerCase().endsWith('.xlsx')) {
    toast('Выберите опись Excel в формате .xlsx.', 'error');
    clearInventoryFile();
    return;
  }
  if (file.size > 20 * 1024 * 1024) {
    toast('Размер файла не должен превышать 20 МБ.', 'error');
    clearInventoryFile();
    return;
  }

  selectedInventoryFile = file;
  inventoryPreviewRows = [];
  const status = document.getElementById('inventory-import-status');
  const preview = document.getElementById('inventory-import-preview');
  if (status) status.textContent = 'Проверяем файл и читаем позиции…';
  if (preview) preview.hidden = true;

  const form = new FormData();
  form.append('file', file);
  try {
    const response = await fetch(`${API}/api/admin/inventory/import/preview`, { method: 'POST', body: form });
    const data = await response.json();
    if (selectedInventoryFile !== file) return;
    if (!response.ok) throw new Error(data.message || 'Не удалось прочитать Excel-файл.');

    inventoryPreviewRows = Array.isArray(data.rows) ? data.rows : [];
    document.getElementById('inventory-import-file-name').textContent = data.sourceFileName || file.name;
    document.getElementById('inventory-import-position-count').textContent = `Найдено строк МТР: ${inventoryPreviewRows.length}`;
    renderInventoryImportRows();
    if (preview) preview.hidden = false;
    if (updateInventoryImportValidation()) {
      if (status) status.textContent = 'Опись проверена. Передаём её в AR-приложение…';
      await startInventoryFromFile();
    }
  } catch (error) {
    if (selectedInventoryFile !== file) return;
    if (status) status.textContent = error.message;
    toast('Не удалось загрузить опись: ' + error.message, 'error');
  }
}

// Рисует таблицу для проверки: строки остаются такими, как они были в Excel.
function renderInventoryImportRows() {
  const tbody = document.getElementById('inventory-import-rows');
  if (!tbody) return;

  tbody.innerHTML = inventoryPreviewRows.map(row => {
    const quantity = row.accountingQuantity;
    const hasQuantity = Number.isInteger(quantity) && quantity > 0 && quantity <= 100000;
    const hasEns = String(row.ensCode || '').trim().length > 0;
    const qrPayload = hasEns && hasQuantity ? `${row.ensCode}#${quantity}` : 'Нужны ЕНС и количество';
    return `<tr data-import-row="${Number(row.sourceRowNumber)}">
      <td>${Number(row.sourceRowNumber)}</td>
      <td>${escapeHtml(row.structuralDivision)}</td>
      <td>${escapeHtml(row.warehouse)}</td>
      <td><strong>${escapeHtml(row.itemName)}</strong></td>
      <td><code>${escapeHtml(row.ensCode)}</code></td>
      <td>${escapeHtml(row.accountCode)}</td>
      <td>${escapeHtml(row.mol)}</td>
      <td>${escapeHtml(row.storageLocation)}</td>
      <td>${escapeHtml(row.unit)}</td>
      <td class="import-quantity-cell ${hasQuantity ? '' : 'is-invalid'}">${hasQuantity ? quantity : 'Не указано'}</td>
      <td><code class="import-qr-value ${hasEns && hasQuantity ? '' : 'is-invalid'}">${escapeHtml(qrPayload)}</code></td>
    </tr>`;
  }).join('');
}

// Не запускает опись, если по строке нельзя однозначно собрать содержимое QR.
function updateInventoryImportValidation() {
  const status = document.getElementById('inventory-import-status');

  const payloads = inventoryPreviewRows.map(row => {
    const quantity = row.accountingQuantity;
    return String(row.ensCode || '').trim() && Number.isInteger(quantity) && quantity > 0 && quantity <= 100000
      ? `${String(row.ensCode).trim()}#${quantity}`
      : null;
  });
  const counts = new Map();
  payloads.filter(Boolean).forEach(payload => counts.set(payload, (counts.get(payload) || 0) + 1));
  const duplicatePayloads = new Set([...counts].filter(([, count]) => count > 1).map(([payload]) => payload));

  let invalidRows = 0;
  inventoryPreviewRows.forEach((row, index) => {
    const payload = payloads[index];
    const isDuplicate = payload && duplicatePayloads.has(payload);
    const rowElement = document.querySelector(`[data-import-row="${Number(row.sourceRowNumber)}"]`);
    const qrElement = rowElement?.querySelector('.import-qr-value');
    if (isDuplicate) {
      invalidRows++;
      if (qrElement) {
        qrElement.textContent = 'Повтор QR в описи';
        qrElement.classList.add('is-invalid');
      }
    } else if (!payload) {
      invalidRows++;
    }
  });

  const isValid = inventoryPreviewRows.length > 0 && invalidRows === 0 &&
    isDepartmentAvailable(inventoryDepartmentCode) && !inventoryImportInProgress;
  if (invalidRows > 0 && status)
    status.textContent = `Исправьте опись: обязательные данные отсутствуют или QR повторяется в ${invalidRows} строках.`;
  else if (inventoryPreviewRows.length > 0 && !inventoryImportInProgress &&
    !isDepartmentAvailable(inventoryDepartmentCode) && status)
    status.textContent = 'Отдел недоступен. Выберите другой отдел или обновите страницу.';
  return isValid;
}

// Создаёт общую инвентаризацию и передаёт её список QR-кодов приложению.
async function startInventoryFromFile() {
  if (!selectedInventoryFile || !inventoryDepartmentCode || inventoryImportInProgress) return;
  if (!updateInventoryImportValidation()) return;

  inventoryImportInProgress = true;
  const status = document.getElementById('inventory-import-status');
  if (status) status.textContent = 'Передаём опись в AR-приложение…';
  const form = new FormData();
  form.append('file', selectedInventoryFile);
  form.append('departmentCode', inventoryDepartmentCode);
  try {
    const response = await fetch(`${API}/api/admin/inventory/import/start`, { method: 'POST', body: form });
    const data = await response.json();
    if (!response.ok) {
      if (response.status === 409) await loadCurrentInventory();
      throw new Error(data.message || 'Сервер не смог запустить инвентаризацию.');
    }

    toast(data.message || 'Инвентаризация передана в AR-приложение.');
    const workflow = document.getElementById('inventory-import-workflow');
    if (workflow) workflow.hidden = true;
    clearInventoryFile();
    await loadCurrentInventory();
  } catch (error) {
    if (status) status.textContent = error.message;
    toast('Не удалось запустить инвентаризацию: ' + error.message, 'error');
  } finally {
    inventoryImportInProgress = false;
    updateInventoryImportValidation();
  }
}

// Сбрасывает выбранный файл и его предварительный просмотр.
function clearInventoryFile() {
  selectedInventoryFile = null;
  inventoryPreviewRows = [];
  const input = document.getElementById('inventory-excel-file');
  const preview = document.getElementById('inventory-import-preview');
  const status = document.getElementById('inventory-import-status');
  if (input) input.value = '';
  if (preview) preview.hidden = true;
  if (status) status.textContent = 'Опись ещё не выбрана.';
}

// Обработчики, вызываемые кнопками и полем выбора в HTML.
window.loadCurrentInventory = loadCurrentInventory;
window.showInventoryImport = showInventoryImport;
window.confirmInventoryDepartment = confirmInventoryDepartment;
window.hideInventoryImport = hideInventoryImport;
window.previewInventoryFile = previewInventoryFile;
window.startInventoryFromFile = startInventoryFromFile;
window.clearInventoryFile = clearInventoryFile;
