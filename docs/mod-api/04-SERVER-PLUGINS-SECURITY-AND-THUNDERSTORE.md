# 04. Плагины .NET-сервера, квоты, изоляция сбоев и Thunderstore

[Обзор архитектуры](README.md) · [Протокол `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Авторитет и хранилище](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md)

Документ задаёт архитектуру опциональных серверных плагинов `ISailwindServerPlugin` для выделенного `.NET 10`-демона (`SailwindCoop.Server`), систему квот и rate-limiting против DoS-спама и дюпа, а также строгое обоснование соответствия правилам модерации **Thunderstore** и сканеру [Tools/scan-strings.ps1](../../Tools/scan-strings.ps1).

---

## 1. Архитектура серверных плагинов `ISailwindServerPlugin`

### 1.1. Изоляция от клиентского плагина
Весь код загрузки сторонних серверных сборок находится **исключительно** в [Server/SailwindCoop.Server.csproj](../../Server/SailwindCoop.Server.csproj) (`HEADLESS_SERVER`, `.NET 10`). Каталог `Server/` исключён из [SailwindCoop.csproj](../../SailwindCoop.csproj) (`<Compile Remove="Server\**\*.cs" />`).

Следствие: в клиентском `SailwindCoop.dll` (и в `Full`, и в `Thunderstore`) **физически нет** `Assembly.Load*`, `AssemblyLoadContext` или динамического исполнения внешних DLL. В `WorldServer/` объявляются только чистые интерфейсы контрактов без загрузчика.

### 1.2. Настройки в `server.config.json` (выключено по умолчанию)
В [ServerConfig.cs](../../WorldServer/Core/ServerConfig.cs) добавлены верхнеуровневые поля конфигурации:
- `"EnableServerPlugins": false` — по умолчанию плагины отключены;
- `"ServerPluginsDirectory": "server_plugins"` — путь к папке с серверными `.dll` рядом с корнем конфигурации/мира `SailwindCoop.Server` (проверяется на выход за корень, UNC-пути и reparse-точки/симлинки);
- `"ModApiMaxBytesPerMod"` / `"ModApiMaxTotalBytes"` — верхние пределы памяти (по умолчанию `2 МБ` на мод и `15 МБ` всего в `ModStateStore`, ограничены сверху `DefaultMaxTotalBytes`).

Каждый плагин загружается в собственный `AssemblyLoadContext` (с выводом версии API и перехватом исключений вокруг каждого хука). При ошибке инициализации одного плагина сервер логирует ошибку, отключает проблемный плагин или (если включён строгий режим) завершает старт с понятным сообщением.

### 1.3. Контракты `ISailwindServerPlugin` и `ISailwindServerContext`

```csharp
namespace SailwindCoop.WorldServer
{
    public enum ModHookDecision : byte
    {
        Allow = 0,
        DenySilent = 1,
        DenyWithNotice = 2,
    }

    public readonly struct ModHookVerdict
    {
        public readonly ModHookDecision Decision;
        public readonly string Reason;
        public static ModHookVerdict Allow() => default;
        public static ModHookVerdict Deny(string reason, bool notifyPlayer = true)
            => new ModHookVerdict(notifyPlayer ? ModHookDecision.DenyWithNotice : ModHookDecision.DenySilent, reason ?? "Action denied");
        // конструктор...
    }

    public interface ISailwindServerPlugin
    {
        int TargetServerPluginApiVersion { get; } // 1
        string PluginGuid { get; }
        string DisplayName { get; }
        string Version { get; }

        void Initialize(ISailwindServerContext context);
        void Shutdown();
        void OnServerTick(long serverTick, double deltaSeconds);

        // Сессия и модерация
        ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth);
        void OnPeerJoined(PeerSessionSnapshot peer);
        void OnPeerLeft(PeerSessionSnapshot peer, string reason);
        bool OnConsoleOrAdminCommand(AdminCommandContext cmd);

        // Анти-гриф / серверная авторитетная валидация
        ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op);
        ModHookVerdict OnBeforeItemOp(ItemOpHookContext op);
        ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write);
        ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet);
    }
}
```

Через `ISailwindServerContext` серверный плагин получает:
1. **`RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler)`** — регистрирует серверный обработчик пакетов `ToWorldServer` (`ModPacketReliable`/`Unreliable`), тем самым позволяя стороннему моду держать чистую серверную бизнес-логику на `.NET 10`.
2. **`State` (`IServerModStateAccessor`):** чтение (`TryGetGlobal`, `TryGetVessel`, `TryGetItem`, `TryGetPlayer`, `TryGetScene`) и запись/удаление (`TryWriteState`) с правами `ServerPluginOnly` и автоматической рассылкой `FromServerPlugin`-дельт.
3. **Модерация и телеметрия:** `KickPeer`, `BanPlayer`, `SendModPacketToPeer`, `BroadcastModPacket`, `GetOnlinePeers`, `TryGetPeerByNetId`, `TryGetVesselOwnerCrew`, `IsPlayerInVesselCrew`, `LogInfo`, `LogWarning`.

> **Важно для защиты от читов:** если владельцы публичного сервера хотят поставить анти-гриф / эвристический античит (лимит покупок в секунду, лог краж из трюмов чужих экипажей, блокировка аномальных телепортов, авто-приваты лодок на уровне `OnBeforeItemOp` и `OnBeforeEconomyOp`), всё это пишется внешним серверным плагином поверх `ISailwindServerPlugin` и не затрагивает кооператив с друзьями.

---

## 2. Квоты 24/7 сервера, защита от DoS и изоляция сбоев

Поскольку сервер принимает произвольные пакеты и блобы от клиентов в круглосуточном режиме, `RelayRouter` и `ModApiStore` вводят жёсткие, предсказуемые лимиты:

| Ресурс | Жёсткий предел по умолчанию | Поведение при превышении |
|---|---|---|
| Регистраций сторонних модов на пира | `64` (общее окно `HelloExt.MaxCapabilities = 128`) | Отказ рукопожатия (`RejectReason.ModVersionMismatch`) |
| `ModPacketReliable` (`223`) размер payload | `16 384 B` | Ошибка чтения / отброс пакета на `RelayRouter` |
| `ModPacketReliable` частота на `(Peer, ModId)` | `30 pkt/s` и `128 КБ/с` (burst `60` пакетов) | Троттлинг + аудит-предупреждение; при хроническом флуде кик |
| `ModPacketUnreliable` (`224`) размер payload | `900 B` (запрет апгрейда в `ReliableOrdered`) | Отброс до отправки и при десериализации |
| `ModPacketUnreliable` частота на `(Peer, ModId)` | `60 pkt/s` и `36 КБ/с` (общий лимит пира `180 pkt/s`) | Молчаливый drop лишних дейтаграмм (без забивания канала `0`) |
| `ModStateWrite` (`225`) размер одного значения | `8 192 B` (`MaxOpsPerWrite = 16`) | Отклонение с `OperationReceiptStatus.Rejected` |
| `ModStateWrite` частота записи на пира | `20 write/s` (`StateWritesPerSecPerPeer`, общий токен-бакет на `ModStateWrite`) | Отказ / троттлинг |
| Ключей в `ModStateStore` на `(ModId, Entity)` | `64` ключа | Отказ при создании нового ключа |
| Суммарный объём на один `ModId` в мире | `2 097 152 B` (`2 МБ`) | Отказ записи сверх квоты без влияния на другие моды |
| Суммарный контейнер `Sidecars["modapi:v1"]` | `16 777 216 B` (`16 МБ`, потолок `WorldDatabase`) | Жёсткий лимит БД мира (не ломает `LoadWorldState`) |
| `ModStreamChunk` (`228`) длина одного блоба | `1 048 576 B` (`1 МБ`), чанк `<= 8 192 B` | Мгновенный `Abort` потока |
| Параллельных `ModStreamChunk` на пира | `2` входящих потока на пира (`MaxInboundStreamsPerPeer`, 512 B инспекция до пересылки + streaming `140 frames/s`, `540 КБ/с`) | Отказ запуска третьего потока / `Abort` до таймаута (`30 с`) |

---

## 3. Соответствие политике **Thunderstore** и проверкам `Tools/pack.ps1`

По итогам публикации версии `0.13.0` на Thunderstore все последующие релизы проходят ручную и автоматическую проверку модераторами. Архитектура `SailwindCoop.ModApi` спроектирована так, чтобы издание `Thunderstore` было **на 100% функционально идентичным** `Full` по сетевому API мододелов и при этом не создавало ни одного повода для отказа:

1. **Никакого автоматического распространения кода модов:**
   - API передает **только состояние и события** между уже установленными у игроков модами.
   - Если у гостя отсутствует обязательный `SessionSymmetric` или `WorldCritical` мод, клиент `Thunderstore` выводит явный список отсутствующих модов с названием и версией для установки через менеджер модов — без попыток передачи DLL/архивов.
2. **Структурная блокировка исполняемых файлов в `ModStreamChunk` (`228`):**
   - `SailwindCoop.ModApi` не имеет API записи в `BepInEx/plugins` или на диск от имени другого мода: входящий поток `ModStreamChunk` отдаётся в память (`byte[]`) зарегистрированному обработчику, а его первые байты на этапе `Begin` проходят обязательную сигнатурную проверку:
     - заголовки Windows PE (`MZ`), Linux `ELF`, Mach-O, а также контейнерные форматы архивов (`PK\x03\x04`, `Rar!`, `7z`, `GZip`) **безусловно отвергаются** и отправляющей, и серверной, и принимающей сторонами;
     - разрешённые типы (`Png`, `Jpeg`, `Webp`, `OggVorbis`, `Utf8Json`) дополнительно проверяются по реальному заголовку медиаформата.
3. **Отсутствие запрещённых лексем для [Tools/scan-strings.ps1](../../Tools/scan-strings.ps1):**
   - Регулярное выражение сканера `#US`-кучи в `SailwindCoop.dll` проверяет наличие запрещённых слов и фраз вроде `download`, `upload`, `mod chunk`, `mod file`, `shared mods`, `not shared`, `coop-installed` и т.п.
   - При реализации `SailwindCoop.ModApi` **запрещено** использовать слова `Download`, `Upload`, `ModFile`, `ModChunk` (а также любые фразы из шаблона `scan-strings.ps1`) в пространствах имён, именах классов, методов, enum-полях и строковых литералах клиентского кода:
     - правильно: `ModStream`, `ModStreamChunkMsg`, `SendMediaStream`, `PublishState`, `FetchTemplate`, `SyncPolicy`;
     - все строковые константы и идентификаторы проходят автоматический гейт `Tools/scan-strings.ps1 bin\Thunderstore\SailwindCoop.dll` и инспекцию через Mono.Cecil в `RuntimeSmoke`.
4. **Одинаковые типы и `MsgType` в `Full` и `Thunderstore`:**
   - Ни один `MsgType 223..228` и ни один класс `SailwindCoop.ModApi` не закрывается `#if !THUNDERSTORE`: автор стороннего мода компилируется один раз и работает с обеими редакциями `SailwindCoop`.
   - Запрещённые для клиента `Thunderstore` классы (`ModSync.Download.cs`, `ModTransfer.cs`, `MsgType 109..111`, загрузчик `ServerPluginLoader`) остаются строго изолированы от клиентской сборки.
