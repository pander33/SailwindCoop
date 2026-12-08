# 04. Экономика, верфь, WAL-журнал и сохранения

[Карта проекта](README.md) · [Сессия](01-SESSION.md) · [Игроки и предметы](03-PLAYERS-AND-ITEMS.md) · [Моды](05-COMPATIBILITY.md)

## Независимая от Unity серверная модель

Вся экономика, миссии, верфь, профили и сохранения исполняются на чистом `.NET`-сервере **без `UnityEngine`, без `SaveLoadManager.DoSaveGame` и без подмены глобальных синглтонов** (`PlayerGold`, `PlayerMissions`, `GameState.currentShipyard`). Клиент лишь перехватывает пользовательские действия и отображает полученные с сервера таблицы своего `PlayerId` / `CrewId` / `PortId` / `VesselId` в локальном интерфейсе Sailwind. Локальный `coop_profile.dat` в режиме подключения к серверу не авторитетен и не перезаписывает серверный профиль.

| Сущность на сервере | Постоянный ключ | Область владения |
|---|---|---|
| Игрок (`PlayerRecord`) | `WorldId, PlayerId` | Личные валюты `Currencies[4]`, текущая валюта, репутация `Reputation[]`, потребности, пояс `Belt[5]`, известные цены, журнал квитанций, последняя опора |
| Экипаж и флот (`CrewRecord`, `VesselRecord`) | `CrewId, VesselId` | Общая казна экипажа, список прав доступа, активные контракты экипажа (до 5 в UI), принадлежность судов и их `Generation` |
| Порт, лавка и причалы (`PortMarketRecord`, `ShopShelfState`, `BoatListingRecord`) | `PortId, MerchantKey, SlotKey / BerthKey` | Единый спрос/предложение порта (`Goods`), локальные остатки полок продавцов (`Shelves`), выставленные на продажу суда (`BoatListings`), ревизия порта `PortRevision` |
| Договор (`ContractRecord`) | `ContractId, ItemId[]` | Откуда/куда, тип груза, награда, срок, целевой счёт (личный или казна экипажа), точные привязанные `ItemId` ящиков |
| Верфь (`VesselRecord`) | `PortId, VesselId, ActiveYardVisitId, Generation` | Поле `VesselRecord.ActiveYardVisitId` блокирует одновременный `Refit` одного судна двумя игроками и поднимает `Generation`; не мешает одновременной перестройке двух разных судов |
| Квитанция (`OperationReceiptRecord`) | `WorldId, PlayerId, ClientRequestGuid` | Идемпотентный ответ с `OperationId` и `DomainRevision`; защищает от двойной оплаты и двойной награды |

## Серверные обработчики экономики

1. **Деньги и казна (`WalletSync`):** сервер поддерживает как личные кошельки (по умолчанию), так и выбранную общую казну экипажа (`CrewTreasury`). Передача денег из рук в руки (`MoneyTransfer` / `MoneyOffer`) переносит средства с `PlayerId_A` на `PlayerId_B` в одной WAL-транзакции (если получатель оффлайн — отказ с сохранением баланса отправителя).
2. **Лавки (`ShopSync`):** клиент шлёт запрос с `PortId`, `MerchantKey`, `SlotKey`, `ClientRequestGuid`. Сервер проверяет, что полка не выкуплена и денег достаточно, списывает валюту, помечает полку проданной (рассылая `ShopTaken` только пузырю этого порта), аллоцирует новый `ItemId` и шлёт `OperationReceipt` + `SpawnObject` в пузырь.
3. **Рынки и удалённая книга цен (`MarketSync`):** при смене календарного дня на сервере один раз обновляются спрос, курсы обмена и ценовые события всех портов. Подписчики портового пузыря получают `EconomyState`/`EconomyDelta` своего порта автоматически, а открытие книги рынков по удалённому региону запрашивает данные адресно через **`MarketQuery` (`219`) → `MarketSnapshot` (`220`)** по каналу `MarketChannel = 1` без загрузки сцен чужого порта.
4. **Оптовый груз (`CargoStorageUI` / `TradeSale` / `TradePurchase`):** при продаже пачкой сервер сверяет `ItemId[]` (все предметы действительно находятся в зоне/руках покупателя и не в `Tombstone`), начисляет выручку и переводит проданные `ItemId` в `Tombstone` за одну атомарную запись WAL.
5. **Миссии и сдача (`MissionSync`):** доска доступных миссий порта генерируется детерминированно от `(WorldId, PortId, GameDay)` и хранится на сервере. При `MissionAccept` сервер создаёт `ContractId` и рождает конкретные миссионные ящики (`ItemId`), которые спавнятся у причала пузыря. При `MissionDeliver` сервер проверяет `ContractId` + `ItemId`, гасит груз и начисляет выплату/репутацию ровно один раз (даже если два экипажа в двух портах одновременно сдают одинаковые по префабу ящики).
6. **Покупка лодки и `Refit` верфи (`ShipyardSync` / `ShipyardRefitSync`):** покупка выставленного судна берёт короткий доменный замок на `(PortId, BerthKey)` и переводит `VesselId` в собственность экипажа (второй одновременный покупатель получает отказ с сохранением денег). Предпросмотр деталей верфи выполняется чисто локально на клиенте заказчика без захвата `GameState.currentShipyard` для остальных игроков; подтверждение заказа атомарно списывает оплату, пишет новую компоновку в `VesselRecord` с `Generation + 1` и рассылает `RefitState` участникам активного пузыря.

## Точный бинарный формат WAL-журнала (`operations/*.journal`)

Все устойчивые операции (деньги, покупки, продажи, крафт/рубка, сдача миссий, покупка и рефит лодок, рождение/удаление `ItemId`) проходят через однопоточный диспетчер домена на `.NET`-сервере и перед применением к состоянию в памяти записываются в упреждающий журнал (Write-Ahead Log):

```text
Requested ──▶ Validated & Reserved ──▶ Flush WAL (0x53574F50 + CRC32) ──▶ Apply In-Memory ──▶ Receipt & Broadcast
                  │ ошибка: отказ без следа       │ сбой питания после Flush: идемпотентный replay на старте
```

Формат каждой записи в файле `operations/<segment:D6>.journal` (Little-Endian, бинарное чтение `BinaryReader`):

| Смещение / Поле | Тип | Размер | Назначение |
|---|---|---|---|
| `Magic` | `uint32` | 4 Б | Сигнатура `0x53574F50` (`"SWOP"`) для распознавания границы записи при сканировании |
| `PayloadLen` | `uint32` | 4 Б | Полная длина тела записи (от `OperationId` до конца `Receipt`) |
| `Crc32` | `uint32` | 4 Б | Контрольная сумма `CRC-32` от `PayloadLen` байт тела записи |
| `OperationId` | `uint64` | 8 Б | Строго монотонный глобальный номер операции (`1, 2, 3, ...`) |
| `OpKind` | `ushort` | 2 Б | Код операции (`WalOpKind` `1..18` в [WorldModels.cs](../../WorldServer/Storage/WorldModels.cs): `WalletTransfer=1`, `ShopBuy=2`, `TradeSale=3`, `TradePurchase=4`, `MissionAccept=5`, `MissionDeliver=6`, `CompoundItemOp=7`, `BoatPurchase=8`, `ShipyardRefit=9`, `DiceSettle=10`, `ItemCreate=11`, `ItemPick=12`, `ItemPlace=13`, `ItemDelete=14`, `WorldAdmin=15`, `MissionAbandon=16`, `PlayerCreate=17`, `ModStateTransaction=18`) |
| `PlayerId` | `byte[16]` | 16 Б | Постоянный `Guid` инициатора операции |
| `ClientRequestGuid` | `byte[16]` | 16 Б | Идемпотентный ключ клиентского запроса (для дедупликации повторов) |
| `UtcMs` | `int64` | 8 Б | Временная метка сервера (`UnixTimeMilliseconds`) |
| `FactsLen` + `Facts` | `uint32` + `byte[]` | перем. | Детерминированные факты результата (итоговые балансы, выданные `ItemId`, `ContractId`, изменения `Generation` — без повторного вызова RNG!) |
| `ReceiptLen` + `Receipt` | `uint32` + `byte[]` | перем. | Готовый сериализованный `OperationReceipt` для мгновенной повторной выдачи клиенту |

- **Безопасность диска и сброс буферов:** запись открывается с `FileOptions.WriteThrough` и после батча/операции сбрасывается через `FileStream.Flush(flushToDisk: true)` (`FlushFileBuffers` на Windows / `fsync` на Linux).
- **Восстановление после обрыва питания:** на старте после загрузки последнего валидного поколения чекпоинта сервер читает WAL по `Magic` и `Crc32`. Если самая последняя запись в хвосте сегмента оборвана на полуслове или не сошлась по `CRC32`, хвост обрезается до последней валидной границы, а все валидные записи с `OperationId > manifest.LastOperationId` идемпотентно доигрываются в память.
- **Хранение квитанций (`ReceiptCache`):** сервер держит в памяти и в чекпоинте индекс квитанций по `(PlayerId, ClientRequestGuid)` минимум на последние `16 384` операций / `24` часа, чтобы даже после рестарта сервера задержанный повтор от клиента получал прежнюю квитанцию без повторного списания.

## Файловая структура корня сервера и каталога `world/`, ротация и `WorldPackExporter`

```text
<AppContext.BaseDirectory>/         # корень выделенного сервера (рядом с SailwindCoop.Server)
  server.config.json                # настройки порта, WorldDirectory, StartRegion, Passcode, Plugin-опции
  logs/
    server.log                      # текущий лог запуска
    server.prev.log                 # предыдущий лог запуска
    server.status.json              # периодический атомарный JSON-снимок для панели (--status-file)
  server_plugins/                   # опциональные .NET 10 ISailwindServerPlugin DLL (если EnableServerPlugins=true)
  world/                            # путь из "WorldDirectory" (или --world /world в Docker, где config внутри)
    world.lock                      # эксклюзивный на запись замок с FileShare.Read (PID + UTC-метка)
    template.save                   # неизменяемый базовый слот / импортированный .save (или SW_NEUTRAL_TEMPLATE_V1) + SHA-256
    current.manifest                # атомарный указатель (через AtomicSaveFile) на актуальное поколение
    previous.manifest               # резервный указатель предыдущего полностью валидного поколения
    generations/
      000042/
        world-state.bin             # WorldId, SchemaVersion, часы, VesselRecord[], ItemRecord[], Sidecars
        profiles.bin                # PlayerRecord[], CrewRecord[], активные ReceiptCache
        markets.bin                 # PortMarketRecord[], BoatListings, ShopShelfState[]
        sidecars/
          sidecars.pack             # общий пакет бинарных sidecar-модулей (compat:* и modapi:v1)
          <sanitized_key>.bin       # отдельные дампы sidecar-ключей (для диагностики и бэкапов)
        manifest.json               # WorldId, SchemaVersion, ServerTick, LastOperationId, SHA-256 файлов
    operations/
      000001.journal                # сегменты WAL-журнала (ротация при достижении 16 МБ)
```

- **Чекпоинт без пауз и 24/7 ротация ([CheckpointWriter.cs](../../WorldServer/Storage/CheckpointWriter.cs), [WalJournal.cs](../../WorldServer/Storage/WalJournal.cs)):** через `CheckpointIntervalSeconds` (`60 с` по умолчанию) на главном цикле сервера `CheckpointWriter.WriteCheckpoint` синхронно пишет очередное поколение с `FileOptions.WriteThrough` + `Flush(true)` (без пауз у игроков в пузырях) и атомарно переключает `current.manifest` ([AtomicSaveFile.cs](../../Sync/Save/AtomicSaveFile.cs)). После этого `PruneOldGenerations(CheckpointKeepGenerations = 10)` оставляет защищённые манифестами (`current`/`previous` + `.bak`) и минимум `3` (по умолчанию `10`) последних поколений, а `WalJournal.PruneCoveredSegments` удаляет закрытые сегменты `operations/*.journal` ниже минимального удержанного `LastOperationId`.
- **Импорт и создание стартового мира:** при первом запуске без готовых чекпоинтов чистый `.NET` MS-NRBF парсер [VanillaSaveImporter.cs](../../WorldServer/Storage/VanillaSaveImporter.cs) (без `UnityEngine` и `BinaryFormatter.Deserialize`) импортирует `slot*.save`, подложенный по `--import-save`, `"ImportSave"` или рядом с конфигом/в папку мира; при его отсутствии `WorldDatabase.CreateStarterWorld` разворачивает стартовый мир выбранного архипелага (`alankh`/`emerald`/`aestrin`).
- **Мост `WorldPackExporter` ([WorldPackExporter.cs](../../Sync/Save/WorldPackExporter.cs)), `Host multi-ship world` и `Sync world to save`:**
  1. Кнопка **«Export World Pack»** в настройках F8 (`CoopMenuUI.Settings.cs`) берёт текущее сохранение `SaveContainer`, формирует нейтральный `template.save` и выгружает готовый каталог мира для переноса на `Dedicated` VPS.
  2. Запуск **`Host Bubble World (Multi-Ship)`** (`EmbeddedHostController`) разворачивает активный слот `slot0..5.save` в `embedded-worlds/slot-<N>/` прямо на ходу без перезагрузки сцены у владельца, а кнопка **`Sync world to save`** (в `Esc -> Co-op` и F8 `Sync World to Save`) переносит накопленное состояние судов и грузов из `WorldDatabase` обратно в исходный `slot<N>.save`.

## Матрица аварийной приёмки

| Точка отказа | Ожидаемое состояние после перезапуска |
|---|---|
| Сбой до `Flush(true)` в WAL | Баланс кошелька, полка лавки, инвентарь и договоры остаются в прежнем состоянии; клиент при повторе получает чистый новый расчёт |
| Сбой сразу после `Flush(true)` в WAL, до отправки `OperationReceipt` | Сервер при запуске доигрывает операцию из WAL один раз; клиент на реконнекте шлёт тот же `ClientRequestGuid` и получает сохранённую квитанцию |
| Отключение электричества посередине записи `generations/000043/` | Папка `000043` не проходит проверку `manifest` и отбрасывается; сервер поднимается с `current.manifest` (`000042`) и накатывает весь WAL |
| Падение клиента-лидера пузыря `Alt+F4` | Живой пузырь переходит второму игроку за `<= 1,5 с` по `BubbleCheckpoint`; если никого не осталось — судно паркуется в `Parked` с потерей не более интервала чекпоинта (`<= 1,5 с` хода), а все торговые и предметные транзакции сохранены на 100% |
| Битый байтовый хвост в `000001.journal` из-за обесточивания | Сканер обрезает недописанную последнюю запись с неверным `CRC32`, сохраняя все предыдущие подтверждённые операции |
