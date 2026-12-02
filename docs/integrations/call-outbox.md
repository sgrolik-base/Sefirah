# Call outbox, retence exportu a CI (F09, F15, F05)

Task 5 PR A. Připravuje spolehlivý podklad pro pozdější CRM zápis (PR B), ale sám **nic nikam neposílá**: v aplikaci není registrovaný žádný `ICallEventSink`, outbox se zatím neplní a žádné externí API se nevolá.

> Aktualizace PR B: registrovaný sink je `HubSpotCallSink` a do outboxu se dostanou jen hovory, jejichž zápis uživatel výslovně potvrdil (viz [hubspot-call-writeback.md](hubspot-call-writeback.md)). Bez uloženého tokenu se nic neodesílá.

## Identita události (`Data/Models/CallEvent.cs`)

- Trvalý klíč: `deviceId:callLogId` (stejný formát jako `CallLogEntity.GetKey`). Dvě zařízení se stejným call ID jsou dvě různé události.
- `EventVersion` začíná na 1 a zvýší se, když stejný klíč přijde s jiným obsahem (např. dopočítaná délka). Opakovaný import se stejným obsahem nic nemění.
- Pole: normalizované číslo (`PhoneNumberUtils.CleanDialInput`), směr, začátek v UTC, délka v sekundách, `TechnicalState` (typ z Android call logu, např. `Outgoing`, `Missed`), volitelný `CrmContextRef` (neprůhledný odkaz, nikdy jméno ani číslo).
- **Obchodní výsledek hovoru v události není** a z délky se neodvozuje; zadá ho člověk v kroku CRM zápisu. Stav `Submitted` z vytáčení není `Connected`.

Mapování z existujícího lifecycle: `CallLogInfo`/`CallLogEntity` → `CallEvent.Create(deviceId, CallLogId, PhoneNumber, CallType == Outgoing, CallType.ToString(), TimestampMillis, DurationSeconds)`. Napojení na `CallLogRepository.CallLogUpdated` přijde až s prvním povoleným sinkem.

## Stavy (`Services/Integrations/CallOutbox.cs`)

```
Pending --send--> InFlight --Delivered--> Done
                          \--Rejected--> Failed      (automaticky se neopakuje)
                          \--Deferred--> Pending     (sink potvrdil, že nic nezapsal: 429, 401, nenakonfigurováno)
                          \--timeout/výjimka/Unknown--> Unknown
Unknown --reconcile--> Done (Delivered) | Pending (NotFound, odešle se až v dalším průchodu) | Unknown
                    \--Delivered, ale lokální verze > SentVersion--> Pending (nová verze se pošle jednou jako idempotentní update)
restart: InFlight na disku -> Unknown (nikdy slepé znovuodeslání)
nová verze: Done/Failed -> Pending; InFlight/Unknown si stav ponechají (nejdřív reconciliation)
```

- `SentVersion` u položky = nejvyšší verze předaná sinku (nastaví se při přechodu do InFlight). Reconciliation je podle klíče, takže `Delivered` potvrzuje jen odeslanou verzi; novější verze se nikdy neoznačí jako Done bez odeslání.

- Soubor: `LocalState\Integrations\call-outbox.json`. Každá změna stavu se zapíše atomicky (`.tmp` + nahrazení) **před** dalším krokem, takže pád během odeslání po restartu skončí jako `Unknown`.
- Poškozený soubor: zachová se kopie `call-outbox.json.<UTC čas>.bad`, outbox začne prázdný, `CorruptBackupPath` ukazuje na kopii a do logu aplikace se zapíše varování (jen cesta). Od té chvíle (i po restartu, příznak `ReconcileNewEntries` v souboru) začíná každá nová položka jako `Unknown`, takže se nejdřív reconciluje a nikdy se neposílá naslepo; `Delivered` u takové položky (`SentVersion` 0) = Done bez odeslání.
- Soubor, který nejde otevřít (zamčený, bez přístupu): konstruktor nespadne, nastaví `LoadError`, soubor se nepřepisuje a každá operace nejdřív zkusí načtení znovu (do té doby vyhodí `IOException`).
- `LastError` obsahuje jen název typu výjimky nebo výsledku, ne text odpovědi API (může obsahovat osobní údaje).
- Sink musí být idempotentní podle klíče a `ReconcileAsync` nesmí nic vytvářet.

## Retence (F15)

- Nastavení → General → **Call history export retention**: Keep (no purge) / 30 / 90 / 365 dní. Uloženo jako `CallLogRetentionDays`.
- **Rozhodnutí o výchozí hodnotě:** dosavadní chování export nikdy nemazalo (soubory zůstávají navždy, databáze aplikace drží 200 záznamů na zařízení). Výchozí je proto `0 = Keep`, aby se nic nezměnilo bez rozhodnutí uživatele; purge je dostupný výběrem počtu dní.
- Hodnota mimo 0/30/90/365 (ručně upravený soubor nastavení) se bere jako 0 = Keep.
- Retence se uplatní při další aktualizaci historie hovorů (ne okamžitě při změně nastavení).
- Z outboxu se po retenci mažou položky `Done` a `Failed` (definitivně odmítnuté). `Pending`, `InFlight` a `Unknown` zůstávají, dokud se neodešlou nebo neověří.
- Po poškození souboru začínají nové položky jako `Unknown` (nejdřív ověření). Když ověření vrátí `NotFound`, `CallWriteService.ConfirmAndSendAsync` v tomtéž potvrzení odešle (druhý průchod), takže uživatel nemusí klikat dvakrát.
- Při nenulové retenci: každý nový export vynechá hovory starší než limit. Mažou se pouze soubory `call-log.json`, `call-log.csv` a jejich `.tmp` v `Documents\Sefirah`: při **vypnutém** exportu všechny (jsou to jen zastaralá data), při zapnutém ty, které nebyly přepsány během limitu. Zamčený soubor (např. otevřený v Excelu) se přeskočí, chyba se zaloguje a export proběhne i tak.
- Z outboxu se mažou jen `Done` položky, u kterých hovor začal i poslední změna proběhla před limitem, a kopie `call-outbox.json.*.bad` starší než limit. Hranice limitu se pamatuje (`PurgedBeforeUtc`): nový klíč hovoru, který začal před ní, vrátí `Expired` a znovu se nepošle (ochrana proti duplicitnímu CRM zápisu po opakovaném importu). Hranice: přesně na limitu se ponechává.
- Nikdy se nemaže databáze aplikace ani historie v telefonu; vypnutí exportu historii nemaže.

## Soukromí

- CSV: buňky se jménem kontaktu začínající `=`, `+`, `-`, `@`, tabulátorem nebo CR dostanou úvodní apostrof (ochrana proti formula injection), pak standardní CSV escapování. Číslo je už vyčištěné na číslice/`*`/`#`/úvodní `+`.
- Outbox obsahuje telefonní čísla, proto zůstává v LocalState aplikace, ne v Dokumentech ani v repozitáři. Totéž platí pro kopie `call-outbox.json.<UTC čas>.bad` v `LocalState\Integrations`; při retenci 0 = Keep zůstávají, dokud je uživatel ručně nesmaže. Testy používají jen syntetická čísla `+420 000 000 xxx`.
- Žádná integrace není ve výchozím stavu zapnutá; každý CRM zápis musí být v PR B uživateli ukázán jako konkrétní návrh a potvrzen.

## CI (F05)

`.github/workflows/checks.yml`: `windows-latest`, `actions/setup-dotnet` 10.0.x, spouští `tests/Sefirah.LogicChecks` a `tests/Sefirah.WatcherChecks`; desktop build jen ručně přes `workflow_dispatch` s volbou `desktop_build`. Lokálně ověřena pouze syntaxe YAML; běh na GitHubu zatím neproběhl.

## Testy

`tests/Sefirah.LogicChecks/CallOutboxChecks.cs` a `RetentionChecks.cs`: opakovaný import, dvě zařízení se stejným call ID, restart během zpracování, aktualizovaná délka, poškozený soubor, hranice retence a CSV injection.
