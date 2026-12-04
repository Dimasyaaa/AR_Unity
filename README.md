# AR Инвентаризация · КГМК

> Мобильное AR-приложение для проведения инвентаризации материально-технических ресурсов (МТР) на предприятии. Сотрудник входит в систему по отделу, сканирует QR-код МТР, проверяет содержимое в дополненной реальности с голосовым управлением, работает офлайн и синхронизирует результаты с сервером.

<p>
  <img src="https://img.shields.io/badge/Unity-C%23-000000?style=flat-square&logo=unity" alt="Unity" />
  <img src="https://img.shields.io/badge/Android-APK-3DDC84?style=flat-square&logo=android" alt="Android" />
  <img src="https://img.shields.io/badge/API-ASP.NET_Core-512BD4?style=flat-square&logo=dotnet" alt="ASP.NET Core" />
  <img src="https://img.shields.io/badge/DB-PostgreSQL_%2F_SQLite-336791?style=flat-square&logo=postgresql" alt="DB" />
  <img src="https://img.shields.io/badge/AR-ARCore-4285F4?style=flat-square" alt="ARCore" />
</p>

## Содержание

1. [О проекте](#1-о-проекте)
2. [Ключевые возможности](#2-ключевые-возможности)
3. [Экраны приложения](#3-экраны-приложения)
4. [Архитектура](#4-архитектура)
5. [Технологический стек](#5-технологический-стек)
6. [Структура репозитория](#6-структура-репозитория)
7. [Сервер и данные](#7-сервер-и-данные)
8. [Быстрый старт](#8-быстрый-старт)

---

## 1. О проекте

Приложение разработано для проведения инвентаризации материально-технических ресурсов (МТР) на предприятии АО «Кольская ГМК». Администратор загружает инвентаризационную опись из Excel, система автоматически создаёт QR-коды для позиций с заполненными реквизитами (ЕНС/СКК и учётное количество) и формирует задание для отдела (склад или офисное помещение). Сотрудник выбирает назначение, сканирует QR-код МТР и открывает в дополненной реальности панели: фотографии содержимого, чек-лист предметов, 3D-модель и калькулятор. После проверки выполняется фотофиксация позиции и отчёт отправляется администратору; голосовой комментарий можно добавить для фиксации несоответствий в поле примечания.

Приложение использует локальную базу SQLite для справочников и работы без сети. Сервер ASP.NET Core предоставляет REST API и административную веб-панель, а PostgreSQL хранит серверные данные, описи, историю инвентаризаций и журнал действий пользователя.

---

## 2. Ключевые возможности

| Модуль | Что умеет |
|---|---|
| Авторизация | Вход по отделу и паролю. После первого входа доступна проверка пароля без сети |
| Импорт описи | Загрузка Excel-файла с реквизитами МТР. Автоматическое создание QR-кодов в формате `ЕНС#количество`. Строки без реквизитов остаются на ручную настройку администратора |
| QR-сканирование | Считывает текстовый QR-код на Android; в Unity Editor поддерживается эмуляция сканирования |
| AR-сцена | Пять панелей: калькулятор, фото МТР, чек-лист, 3D-модель и фотофиксация позиции МТР |
| Размещение карточек | Показ поверх экрана (оверлей) или размещение в AR на горизонтальной либо вертикальной поверхности; XR-перемещение, поворот и масштабирование |
| Фиксация карточки | Кнопка «Закрепить» фиксирует панель на месте; повторное нажатие «Переместить» снова разрешает захват |
| Чек-лист | Отметки «Есть» / «Нет» с фактическим количеством, кнопки прокрутки вверх и вниз, голосовое управление основными действиями |
| Отчёт | Несколько фотографий текущей сцены; голосовой комментарий необязателен; просмотр вложений в административной панели |
| Голосовое управление | Контекстные команды и подсказки на основных экранах и в AR-сцене |
| Данные | Локальная SQLite-база и очередь; синхронизация действий и отчётов по Wi-Fi или USB |
| Администрирование | Управление пользователями, QR-кодами, МТР и назначениями; импорт описей из Excel; просмотр инвентаризаций, вложений и журнала; экспорт результатов в Excel с сохранением шаблона |
| API | REST API, проверка состояния сервера и интерактивная Swagger-документация |

QR-код содержит обычный текст. Для позиций с реквизитами он формируется как `ЕНС#количество`. Значение должно точно совпадать с активным кодом, сохранённым в базе и привязанным к карточке МТР.

---

## 3. Экраны приложения

### Авторизация и голосовая помощь

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/1-auth.png" width="300" alt="Вход в систему" /><br />
      <sub>Вход по отделу и паролю</sub>
    </td>
    <td align="center">
      <img src="docs/screenshots/report_kursach/2-auth-help.png" width="300" alt="Голосовая подсказка при входе" /><br />
      <sub>Голосовая подсказка на экране входа</sub>
    </td>
  </tr>
</table>

### Главное меню и инструкция

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/3-main.png" width="240" alt="Главное меню" /><br />
      <sub>Главное меню</sub>
    </td>
    <td align="center">
      <img src="docs/screenshots/report_kursach/4-main-help.png" width="240" alt="Голосовая подсказка в меню" /><br />
      <sub>Голосовая подсказка в меню</sub>
    </td>
    <td align="center">
      <img src="docs/screenshots/report_kursach/5-instruction.png" width="240" alt="Инструкция" /><br />
      <sub>Инструкция по использованию</sub>
    </td>
  </tr>
</table>

### Назначенные инвентаризации

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/6-appointment.png" width="320" alt="Просмотр назначений" /><br />
      <sub>Список назначенных инвентаризаций</sub>
    </td>
    <td align="center">
      <img src="docs/screenshots/report_kursach/7-appointment-help.png" width="320" alt="Голосовая подсказка" /><br />
      <sub>Голосовая подсказка на экране назначений</sub>
    </td>
  </tr>
</table>

### Сканирование QR-кода МТР

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/8-scanQr.jpg" width="320" alt="Сканирование QR-кода" /><br />
      <sub>Сцена сканирования QR-кода МТР</sub>
    </td>
  </tr>
</table>

### AR-сцена и панели

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/9-arScene.jpg" width="320" alt="AR-сцена" /><br />
      <sub>AR-сцена с панелями</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/14-calculator.jpg" width="320" alt="Калькулятор" /><br />
      <sub>3D-калькулятор для подсчёта МТР</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/13-calculator.jpg" width="320" alt="Панель с позицией МТР" /><br />
      <sub>3D-панель с позицией МТР</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/12-model-mtr.jpg" width="320" alt="Модель МТР" /><br />
      <sub>3D-модель МТР</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/11-photo-mtr.jpg" width="320" alt="Фото МТР" /><br />
      <sub>3D-панель с изображением МТР</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/10-review.jpg" width="320" alt="Отчёт" /><br />
      <sub>Отчёт по одной позиции МТР</sub>
    </td>
  </tr>
</table>

### Завершение инвентаризации

<table>
  <tr>
    <td align="center">
      <img src="docs/screenshots/report_kursach/15-itog.jpg" width="320" alt="Итог" /><br />
      <sub>Отчёт о прохождении инвентаризации со статистикой</sub>
    </td>
  </tr>
</table>

---


## 4. Архитектура

```mermaid
flowchart TB
    subgraph Client[Клиент Unity на Android]
        Login[LoginScene — вход по отделу]
        Menu[StartScene — меню, назначения и QR]
        AR[SampleScene — AR-сцена]
        Cards[5 AR-панелей и отчёт]
        Voice[Голосовые команды]
        SQLite[(Локальная SQLite)]
        Login --> Menu --> AR --> Cards
        Voice --> Login
        Voice --> Menu
        Voice --> AR
        Cards <--> SQLite
    end

    subgraph Backend[Сервер ASP.NET Core]
        API[REST API и Swagger]
        Admin[Веб-панель администратора]
        Import[Импорт описи из Excel]
        Export[Экспорт результатов в Excel]
        Sync[Синхронизация инвентаризаций]
        API --- Admin
        Admin --- Import
        Admin --- Export
        API --- Sync
    end

    PostgreSQL[(PostgreSQL)]
    Templates[(Шаблон описи .xlsx)]
    SQLite <-->|Синхронизация| API
    Cards <-->|Данные МТР и отчёт| API
    Import --> PostgreSQL
    Export --> PostgreSQL
    Export --> Templates
    API <--> PostgreSQL
```

### Клиент Unity

- `Assets/App/Scenes` содержит сцены входа, главного меню, выбора инвентаризации и AR-сцену.
- `Assets/App/Content/Cards` содержит четыре AR-префаба: калькулятор, фотографии содержимого коробки, чек-лист и 3D-модели.
- Внешний вид карточек и постоянных элементов UI настраивается в сценах и префабах. Скрипты подключают кнопки, обрабатывают голосовые команды и загружают меняющиеся данные.
- `ARCardButtonHook` связывает кнопку меню с префабом. `ARCardModeSelector` предлагает режим оверлея или размещение в AR. `ARCardSpawnGuard` подготавливает размещённую панель для XR-взаимодействия и не допускает повторные экземпляры одного типа.
- Кнопка `ARPanelLockButton` временно отключает XR-захват карточки. Кнопки чек-листа прокручивают список, а состояние каждой строки меняется через «Есть» и «Нет».
- Форма отчёта и окно голосовой помощи — готовые префабы в `Assets/App/Content/UI/Prefabs`.
- Список чек-листа создаётся из оформленного шаблона в префабе, потому что число предметов зависит от выбранной коробки.

### Сервер и хранение

- `Backend/Program.cs` запускает API, Swagger и раздачу административной страницы.
- `Backend/Endpoints` содержит маршруты коробок, назначений, инвентаризаций и медиа отчёта.
- PostgreSQL хранит справочники и историю, SQLite — локальную копию справочных данных и накопленные действия для синхронизации.
- Вложения отчёта хранятся в `inventory_run_attachments`: фотографии обязательны для нового отчёта, голосовая запись добавляется по желанию.
- `Assets/App/DatabaseTools/Editor` содержит инструмент экспорта PostgreSQL в стартовую SQLite-базу для сборки.
- База PostgreSQL разворачивается из полного дампа с актуальной схемой МТР.

---

## 5. Технологический стек

| Слой | Технологии |
|---|---|
| Движок | Unity 6.5, XR Interaction Toolkit, AR Foundation |
| AR | ARCore для Android |
| Клиент | C# |
| Android-интеграция | Kotlin (QR-сканер) |
| Сервер | ASP.NET Core Web API (Minimal APIs), Swagger |
| Архитектура сервера | Clean Architecture: Endpoints / Services / Data / Contracts / Helpers |
| Глобальная БД | PostgreSQL (+ pgcrypto для хешей паролей) |
| Локальная БД | SQLite |
| Excel | Собственный парсер XLSX на ZipArchive и LINQ to XML; заполнение шаблона без внешних библиотек |
| Медиа | JPEG-валидация фото, PCM WAV 16 кГц для голосовых комментариев, Base64 в JSON |
| Голос | Android SpeechRecognizer |
| Админ-панель | HTML/CSS/JavaScript, модульная разбивка |
| Целевая платформа | Android |

---

## 6. Структура репозитория

```text
AR_Unity/
├── Assets/
│   ├── App/                         # Собственные материалы и код приложения
│   │   ├── Content/                 # Карточки, UI-префабы, иконки и Branding
│   │   ├── DatabaseTools/Editor/    # Экспорт PostgreSQL → SQLite
│   │   ├── Scenes/                  # LoginScene, StartScene, SampleScene
│   │   └── Scripts/                 # AR, Local, Managers, Network, QR, Voice
│   ├── Plugins/Android/             # Android QR-модуль и настройки
│   ├── StreamingAssets/             # Стартовая SQLite-база для приложения
│   ├── Settings/                    # Активные настройки URP
│   ├── MobileARTemplateAssets/      # Используемые ресурсы AR-шаблона
│   ├── Samples/                     # Примеры XR Interaction Toolkit
│   ├── Packages/                    # .NET-зависимости NuGet for Unity
│   └── TextMesh Pro/, XR/ и XRI/    # Ресурсы и настройки Unity-пакетов
├── Backend/                         # ASP.NET Core API и админ-панель
├── Packages/                        # UPM-манифест и lock-файл Unity
├── ProjectSettings/                 # Настройки Unity и платформ
├── docs/                            # Документация и скриншоты
└── AR_Unity.slnx                    # IDE-решение
```

Подробные правила размещения ресурсов и добавления карточек описаны в [карте структуры проекта](docs/PROJECT_STRUCTURE.md), [руководстве по скриптам](Assets/App/Scripts/README.md) и [руководстве по материалам](Assets/App/Content/README.md).

---

## 7. Сервер и данные

- **PostgreSQL** хранит отделы, QR-коды, карточки МТР, описи, результаты инвентаризаций и журнал действий.
- **ASP.NET Core Web API** предоставляет данные клиенту и административной панели; интерактивная документация доступна через Swagger.
- **SQLite** поставляет офлайн-справочник в сборке и хранит локальные действия и отчёты до синхронизации.
- **Синхронизация** отправляет на сервер сканирования, расчёты и завершённые отчёты по Wi-Fi или USB.
- Назначения связывают опись с отделом из `departments`. Склад и офис могут одновременно вести по одной активной описи. Прежние сотрудники хранятся в архиве. Таблицы описаны в [документации модуля инвентаризации](docs/INVENTORY_MODULE.md#структура-postgresql).
- В PostgreSQL карточки хранятся в `materials`, учётные реквизиты в `material_items`, изображения в `material_photos`. Необязательная GLB хранится в карточке. Экспортёр формирует SQLite в формате, совместимом с уже установленными данными.
- Для проверки печатайте QR с содержимым `ЕНС#количество`, сформированным для позиции в админке.

Инструмент обновления офлайн-справочника доступен в Unity Editor: **Tools → Database → Export PostgreSQL to SQLite**. Он записывает `Assets/StreamingAssets/InventoryDatabase/inventory.db`; приложение при запуске копирует этот файл в своё постоянное хранилище.

### Панель администратора и API

- Админ-панель: `http://localhost:8000/admin`
- Swagger: `http://localhost:8000/swagger`
- Проверка доступности API: `http://localhost:8000/api/health`

Для телефона вместо `localhost` используйте сетевой адрес компьютера-сервера. Адреса соединений клиента настраиваются в `Assets/App/Scripts/Local/SyncManager.cs`.

---

## 8. Быстрый старт

### Готовый APK
1. Скачайте APK из [Releases](https://github.com/Dimasyaaa/AR_Unity/releases).
2. Разрешите установку из неизвестных источников.
3. Предоставьте доступ к камере и микрофону.

### Сборка клиента (Unity)
Откройте проект версией Unity, указанной в `ProjectSettings/ProjectVersion.txt`, и выберите Android в Build Profiles/Build Settings. Для работы дополненной реальности устройству необходима поддерживаемая ARCore-среда.

### Запуск сервера
Для сервера нужна доступная PostgreSQL-база и настроенная строка подключения. Перед запуском задайте `AR_INVENTORY_DB_CONNECTION` в окружении либо добавьте строку `ConnectionStrings:DefaultConnection` в локальный `Backend/appsettings.Development.json`. Не сохраняйте пароль в публичном репозитории.

```powershell
cd Backend
dotnet run
```

Для развёртывания восстановите полный дамп `ar_inventory` с актуальной схемой МТР. При первом запуске сервер при необходимости добавляет поля для хешей паролей и реквизитов строк описей. Для отделов без заданного хеша устанавливается тестовый пароль `123456`.

---

## Документы проекта

- [Структура каталогов](docs/PROJECT_STRUCTURE.md)
- [Модуль инвентаризации и API](docs/INVENTORY_MODULE.md)
- [Скрипты приложения](Assets/App/Scripts/README.md)
- [Материалы и AR-карточки](Assets/App/Content/README.md)
