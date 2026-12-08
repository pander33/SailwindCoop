# 06. Дорожная карта реализации и матрица проверок

[Обзор архитектуры](README.md) · [Протокол `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Плагины сервера и Thunderstore](04-SERVER-PLUGINS-SECURITY-AND-THUNDERSTORE.md)

Документ переводит спецификации [01](01-REGISTRATION-AND-WIRE-PROTOCOL.md)–[05](05-MODDER-COOKBOOK-AND-COMPAT-MAPPING.md) в конкретную структуру исходных файлов и 5 инкрементальных этапов реализации `M1`–`M5` на базе ветки `feat/dedicated-server`.

---

## 1. Целевая структура новых и изменяемых файлов

```text
SailwindCoop/
  Net/
    Messages/
      Messages.cs                      # MsgType 223..228 (250 остаётся неназначенным; 173..199 резерв main)
      ModApiMessages.cs                # ModRegistrationRecord + DTO 223..228 + PayloadWriter/Reader
      BubbleMessages.cs                # Расширение HelloExtMsg / HelloExtAckMsg
    MessageDirection.cs                # Accept / AcceptOnWorldServer для 223..228
    Protocol.cs                        # Version 134, ReadBody / WriteShared / ChannelForSend (без апгрейда 224)

  WorldServer/                         # Общий чистый .NET-код (net46 + net10.0)
    Storage/
      WorldModels.cs                   # WalOpKind.ModStateTransaction = 18
      WalJournal.cs                    # Проигрывание Facts/Receipt для OpKind = 18
    Mods/
      ModApiStore.cs                   # 5 областей, контейнер Sidecars["modapi:v1"] ("SMA1"), 24/7 GC
      ModApiRouter.cs                  # Перезапись SenderNetId, проверка BubbleEpoch, проксимити-фильтр, квоты
      ServerPluginContracts.cs         # ISailwindServerPlugin, ISailwindServerContext, ModHookVerdict (без Loader!)
      ServerModCompatCoordinator.cs    # Интеграция рукопожатия SMC3 и пиннинг WorldCritical
    Core/
      ServerConfig.cs                  # EnableServerPlugins, ServerPluginsDirectory, ModApiMaxBytesPerMod, ModApiMaxTotalBytes
      WorldServerHost.cs               # Маршрутизация 223..228, BubbleAssign -> Baseline, Prune, VesselElapsed

  Server/                              # Только net10.0 консольный сервер (исключён из SailwindCoop.csproj)
    Plugins/
      ServerPluginLoader.cs            # Изолированный AssemblyLoadContext, безопасный вызов хуков
    Program.cs                         # Команды modapi status / modapi prune <ModGuid> / plugins list

  ModApi/                              # Клиентский публичный SDK (net46, Full и Thunderstore идентичны)
    ModApiContracts.cs                 # CoopModApi, ICoopModHandle, ModRegistrationSpec, интерфейсы сервисов
    ModApiRuntime.cs                   # Реестр, диспетчер в Update/LateUpdate, кеш StateStore, потоки Channel 3
    ModApiEntityAdapter.cs             # Обёртки CoordSpace, NetTransform, ShipItem-прокси, CustomPrefabs
    ModApiBubbleAdapter.cs             # Аренда жёстких связей ModBubbleLinkLease с автопродлением
    ModApiBridgeEntry.cs               # Стабильный вход для делегатов без ссылки на DLL (BridgeApiVersion = 1)
    ModFaultTracker.cs                 # Изоляция исключений + circuit breaker (50 ошибок / 5 с)

  Runtime/
    CoopBehaviour.cs                   # SyncStep("ModApi.Tick") на слоте [active *Compat] + LateUpdate

  Tools/
    ModApiSdk/
      CoopModBridge.cs                 # Однофайловый drop-in мост для авторов сторонних модов
      README-MOD-API.md                # Быстрый старт и правила (английский язык)
    ProtocolSmoke/                     # Тесты round-trip, границ и truncated 223..228 (250 всё ещё unknown)
    WorldServerSmoke/                  # Тесты ModStateStore, SMA1, WAL OpKind 18, квот, ISailwindServerPlugin
    RuntimeSmoke/                      # Тесты Mono.Cecil (Full == Thunderstore), scan-strings, ModFaultTracker
```

---

## 2. Пять инкрементальных этапов реализации (`M1`–`M5`)

| Этап | Содержание работ | Критерий перехода к следующему этапу |
|---|---|---|
| **M1. Протокол `223..228` и реестр рукопожатия** | Добавить `ModApiMessages.cs`, `MsgType 223..228`, правила `MessageDirection`, `Protocol.Version = 134`, расширить `HelloExt`/`HelloExtAck` и `SMC3` (`CompatPinnedCaps`), проверку коллизий `uint ModId`. На этом этапе игровые обработчики ещё пусты. | `ProtocolSmoke` проверяет round-trip, truncation, bounds, `MessageDirection`, запрет апгрейда `224` в `ReliableOrdered`, а `MsgType 250` остаётся неизвестным. `scan-strings.ps1` возвращает `0` на `Thunderstore`. |
| **M2. Серверное ядро `ModApiStore`, WAL `18` и `ModApiRouter`** | Реализовать 5 областей `ModStateStore`, формат `Sidecars["modapi:v1"]` (`"SMA1"`), `WalOpKind.ModStateTransaction = 18` с `ReceiptCache`, расчёт `ElapsedGameHours` при пробуждении `Parked`, порядок `BubbleAssign -> ModStateBaseline`, токен-бакеты, перезапись `SenderNetId`, бинарный инспектор `ModStreamChunk` (блокировка `MZ`/`ELF`/`PK`) и 24/7 GC мёртвых предметов. | `WorldServerSmoke` проходит краш-тест WAL на `OpKind 18`, гонку CAS (`Conflict` vs `Applied`), сохранение/восстановление `SMA1`, проксимити-фильтр `224`, квоты флуда и блокировку `MZ`/`PK`. |
| **M3. Клиентский `SailwindCoop.ModApi` и `CoopModBridge.cs`** | Реализовать `CoopModApi`, `ModApiRuntime`, `ModApiEntityAdapter` (`CoordSpace`, `NetTransform`, `ShipItem`, префабы), `ModApiBubbleAdapter` (`ModBubbleLinkLease`), `ModFaultTracker`, встроить тик в `CoopBehaviour`, написать однофайловый `Tools/ModApiSdk/CoopModBridge.cs`. | `RuntimeSmoke` (на `Debug`, `Full`, `Thunderstore`) подтверждает паритет `Full`/`Thunderstore`, circuit breaker `ModFaultTracker`, `CoopModBridge` без ссылки на DLL и `0` нарушений `Tools/scan-strings.ps1`. |
| **M4. Загрузчик серверных плагинов `.NET 10`** | Вынести контракты `ISailwindServerPlugin` в `WorldServer/`, реализовать `ServerPluginLoader` только в `Server/` (`HEADLESS_SERVER`), подключить хуки `OnBeforeEconomyOp` / `OnBeforeItemOp` / `OnBeforeModStateWrite`, консольные команды и эталонный пример анти-гриф плагина. | В `SailwindCoop.dll` (Mono.Cecil check в `RuntimeSmoke`) отсутствует любая ссылка на `ServerPluginLoader` / `AssemblyLoadContext`; `WorldServerSmoke` тестирует загрузку и отклонение транзакции хуком. |
| **M5. Документация, дымовые тесты и ручная приёмка** | Английский гайд `docs/MOD_API_GUIDE.md`, quick-start `Tools/ModApiSdk/README-MOD-API.md`, обновление `docs/RUNTIME_REFERENCE.md`, автотесты `WorldServerSmoke` и `RuntimeSmoke` (`Full`/`Debug`/`Thunderstore` + `CSharpCodeProvider` для `CoopModBridge.cs`); живая многоклиентская приёмка в Unity (`Tools/start-copies.ps1` + `DevConsole/devrun.ps1`) остаётся за рамками headless-сборки. | Все headless-сборки, `scan-strings.ps1`, `ProtocolSmoke`, `WorldServerSmoke`, `RuntimeSmoke`, `CompatSmoke.ps1` и `DevConsole/run-coop-smoke.ps1` зелёные; многоклиентские сценарии §3.2 проверяются в живой игре отдельно. |

---

## 3. Матрица обязательных проверок при разработке

### 3.1. Headless и сборочные проверки (запуск на каждом PR)
1. **Сборка всех конфигураций (изолированно или через [Tools/verify-all.ps1](../../Tools/verify-all.ps1)):**
   - `SailwindCoop.csproj` в `Debug`, `Full` и `Thunderstore`;
   - `DevConsole/SailwindCoopDevConsole.csproj`;
   - `Server/SailwindCoop.Server.csproj` (`.NET 10`).
2. **Политика Thunderstore:**
   - `pwsh Tools/scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll` -> строго `0 matching string(s)`;
   - проверка в `RuntimeSmoke` (через Mono.Cecil), что публичный набор типов/методов `SailwindCoop.ModApi` в `bin\Full\SailwindCoop.dll` и `bin\Thunderstore\SailwindCoop.dll` идентичен, а `ServerPluginLoader` и `ModTransfer` не попали в `Thunderstore`.
3. **`ProtocolSmoke`:**
   - все сообщения `MsgType 223..228` проходят round-trip с заполненными полями и отсекают усечённые/битые пакеты;
   - `224` (`ModPacketUnreliable`) ни при каких обстоятельствах не апгрейдится в `ReliableOrdered`;
   - `250` по-прежнему не назначен.
4. **`WorldServerSmoke`:**
   - сериализация/восстановление `Sidecars["modapi:v1"]` (`SMA1`) и совместимость с мирами без него;
   - WAL `OpKind = 18`: запись, намеренный обрыв хвоста, идемпотентный повтор с тем же `ClientRequestGuid`, CAS-конфликт при конкуренции;
   - квоты (`900 B`, `8192 B`, rate-limit пакетов, потолок `2 МБ` на мод) и 24/7 GC после перехода `ItemRecord` в `Tombstone`;
   - отказ инспектора `ModStreamChunk` на заголовках `MZ`, `ELF`, `PK\x03\x04`.
5. **`CompatSmoke.ps1` и `Tools/pack.ps1 -Edition All`:** подтверждение целостности архивов `Full`, `Thunderstore` и `Server`.

### 3.2. Живая многоклиентская приёмка в Unity / Mono
Запуск через `Tools/start-copies.ps1 -Copies 3` + `SailwindCoop.Server` + запросы состояния через `Tools/DevConsole/devrun.ps1`:
1. **Рукопожатие и отказы:** клиент без обязательного `SessionSymmetric` или `WorldCritical` мода получает понятный отказ с точным именем мода; клиент с тем же `ClientOptional` модом подключается к игроку без него — пакеты идут только совместимым пирам.
2. **Сближение пузырей (`2400 м` -> `900 м` -> `1350 м`):** судно с кастомным `VesselScope`-состоянием появляется на горизонте на `2400 м` уже с применённым состоянием из `ModStateBaseline(BubblePrewarm)`; при удержании `ModBubbleLinkLease` суда не разделяются за `1350 м` до вызова `Dispose()`.
3. **Передача владения и `Leader Failover`:** при `VesselHandover` и при принудительном завершении лидера (`kill`) новый лидер подхватывает ключи и `NetTransform`-интерполяцию объекта без рывка и дублей.
4. **Пробуждение из `Parked`:** экипаж уплывает, возвращается через N игровых часов — `VesselSimulationAcquired` получает точный `ElapsedGameHours` и догоняет состояние.
5. **Отказоустойчивость:** тестовый плагин со специально вставленным `throw` на каждом тике отключается `ModFaultTracker`-ом без падения игры и сбоя ванильных подсистем.
