# Sefirah – vlastní mody (fork sgrolik-base/Sefirah)

Tento fork je moje vlastní aplikace postavená na [shrimqy/Sefirah](https://github.com/shrimqy/Sefirah).
Každá vlastní funkce je **mod** = jeden commit na `master` od `mods/BASE`. Záložní kopie každého
modu je patch v `mods/patches/`. Po vydání nového Sefirah se mody znovu nasadí jedním kliknutím
(skript je přehraje na novou verzi přes `git rebase`).

- **Základ (upstream commit):** viz `mods/BASE` (nyní `6db524a`, Sefirah 3.2.0).
- **Změny dělat vždy jako PR** do tohoto forku (větev `feat/...` → `master`), nikdy rovnou na master.

## Jedním kliknutím

| Soubor | Co udělá |
|---|---|
| `mods/Update-From-Upstream.cmd` | Stáhne nejnovější oficiální Sefirah, vypíše co se tam změnilo a které soubory kolidují s mody, vytvoří větev `update/upstream-<sha>` a nasadí na ni všechny mody. Master nemění. Při konfliktu zastaví a řekne, který mod. |
| `mods/Build-Install.cmd` | Sestaví aktuální větev (Release x64) a nainstaluje ji místo běžícího Sefirah (sideload, zachová párování a data, sám zvedne číslo verze). |
| `mods/export-mods.ps1` | Po merge nového modu obnoví záložní patche v `mods/patches/`. |

### Postup, když vyjde nový Sefirah

1. Dvojklik `mods/Update-From-Upstream.cmd`. Vypíše mody, novinky v upstreamu a soubory, které mění obojí (tam hrozí konflikt).
2. Konflikt? Skript zastaví u konkrétního modu. Oprav soubory, `git add …`, `git rebase --continue`. Po dokončení celého rebase ručně spusť vypsané příkazy pro zápis a commit nového `mods/BASE`; samotné continue tento krok neprovede.
3. Bez konfliktu skript zapíše nový `mods/BASE` sám. V obou případech ověř, že odpovídá zvolenému upstream SHA.
4. Projdi diff, kontroly a build bez instalace, pushni update větev a otevři PR do vlastního `master`. Otestuj mody podle plánu před přijetím releasu.
5. Po review a merge nejdřív vytvoř a ověř zálohu aplikace i LocalState (Build-Install ji sám nedělá). Až poté použij `mods/Build-Install.cmd`. Obnov patche přes `mods/export-mods.ps1` a dej je jako PR. Podrobnosti: `docs/FORK-UPDATES.md`.

Mody se nasazují v pořadí commitů. Pozdější mody stavějí na dřívějších (hlavně `CallsPage.xaml(.cs)` a `CallsPageViewModel.cs`), takže je nevynechávej jednotlivě. Chování se vypíná v **Nastavení → General**, ne odebráním patche.

## Seznam modů

### 0001 – Pole pro číslo v dialeru + čištění formátu
- **Co:** editovatelné pole nad avatarem v dialeru. Vložení `+420 (739) 017 476`, `+420   739017 476` a podobných zápisů se vyčistí na `+420739017476` (číslice, `*`, `#`, `+` jen na začátku, zahodí `(0)`). Čistí se i před vytočením a u čísla z vyhledávání kontaktů.
- **Soubory:** `Utils/PhoneNumberUtils.cs` (`CleanDialInput`), `Views/CallsPage.xaml(.cs)`, `ViewModels/CallsPageViewModel.cs`.
- **Upstream místa, kde hledat při konfliktu:** blok dialeru ve `CallsPage.xaml` (TextBlocky s `ViewModel.PhoneNumber`), `Window_KeyDown` v `CallsPage.xaml.cs`, `DialAsync` ve VM.
- **Test:** vlož `+420 (739) 017 476` → v poli `+420739017476`.

### 0002 – Odkazy tel: a sms:
- **Co:** Sefirah se registruje jako obsluha `tel:` a `sms:`. Odkaz předvyplní dialer nebo nový SMS koncept (příjemci + `body=`), přepne obrazovku i v úzkém okně, funguje i při studeném startu. `sefirah://` (scrcpy) zůstává beze změny.
- **Soubory:** `Utils/ExternalLinkParser.cs` (nový), `App.xaml.cs` (`HandleProtocolActivationArgs`, `TryApplyPendingExternalLink`), `Package.appxmanifest` (protokoly `tel`, `sms`), `Views/MainPage.xaml.cs`, `Views/CallsPage.xaml.cs`, `Views/MessagesPage.xaml.cs`, `ViewModels/CallsPageViewModel.cs`, `ViewModels/MessagesViewModel.cs`. Navíc oprava pádu `OnPhoneNumberChanged` bez aktivního zařízení.
- **Po instalaci jednou ručně:** Nastavení Windows → Výchozí aplikace → Sefirah → TEL a SMS.
- **Test:** Win+R `sms:+420…?body=Ahoj%20%C5%A0t%C4%9Bp%C3%A1ne` → Zprávy, příjemce + „Ahoj Štěpáne“.

### 0003 – Úvodní obrazovka, okamžité vytočení tel:, nápověda pole
- **Co:** Nastavení → General → **Start screen** (Last used / Calls – dialer / Calls – history / Messages / Apps) a přepínač **Dial phone links immediately** (výchozí ON; při studeném startu čeká až 60 s na Bluetooth linku a vytočí jen nezměněné číslo).
- **Soubory:** `Data/Enums/Preferences.cs` (`StartScreen`), `Data/Contracts/IGeneralSettingsService.cs`, `Services/Settings/GeneralSettingsService.cs`, `ViewModels/Settings/GeneralViewModel.cs`, `Views/Settings/GeneralPage.xaml`, `Views/MainPage.xaml.cs` (`MainNavigationView_Loaded`), `ViewModels/CallsPageViewModel.cs` (`PrepareExternalDial`, `TryRunPendingAutoDial`), `App.xaml.cs`.
- **Test:** Start screen = Calls – dialer → zavřít a otevřít Sefirah → dialer.

### 0004 – Kontakty v dialeru
- **Co:** klik na avatar otevře prohledávatelný seznam všech kontaktů z telefonu. Pole čísla je AutoSuggestBox: jméno nebo část čísla v libovolném formátu nabídne kontakty.
- **Soubory:** `Data/AppDatabase/Repository/ContactRepository.cs` (`GetAllContacts`, hledání podle číslic), `ViewModels/CallsPageViewModel.cs`, `Views/CallsPage.xaml(.cs)`.
- **Test:** klik na avatar → seznam; napiš jméno → návrhy.

### 0005 – Barevné stavy hovorů, export historie, rychlý výběr kontaktu
- **Co:** v historii ikona telefonu + šipka (↗ odchozí, ↙ příchozí) a barva podle výsledku: zelená = spojeno (délka > 0), červená = nespojeno / zmeškáno / odmítnuto, jantarová = hlasová schránka, šedá = blokováno. Export do `Documents\Sefirah\call-log.json` a `.csv` (outcome, connected, délka, číslo, kontakt) 2 s po změně. Pole: nápověda „Num or search“, Enter/Tab vezme zvýrazněný nebo první kontakt, šipky vyberou kontakt.
- **Soubory:** `Data/Models/CallLog.cs` (`Outcome`, `IsConnected`, `CallOutcome`), `Helpers/CallStatusHelper.cs` (nový), `Utils/CallLogExporter.cs` (nový), `ViewModels/CallsPageViewModel.cs` (`ScheduleCallLogExport`), `Views/CallsPage.xaml(.cs)`.
- **Test:** historie barevně; `Documents\Sefirah\call-log.json` obsahuje `connected_calls`.

### 0006 – Vypínač exportu, vycentrovaná nápověda
- **Co:** Nastavení → General → **Export call history** (výchozí ON). Nápověda „Num or search“ je vlastní vycentrovaný popisek (vestavěný placeholder AutoSuggestBoxu ignoruje centrování).
- **Soubory:** settings (jako 0003), `ViewModels/CallsPageViewModel.cs`, `Views/CallsPage.xaml(.cs)`.
- **Test:** vypnout export → soubory se přestanou aktualizovat.

### 0007 – Bezpečné externí vytáčení a stav požadavku
- **Co:** striktní validace telefonních cílů, viditelný stav a zrušení čekání na zařízení; výsledek rozlišuje předání transportu od chyby. Existující volba okamžitého vytáčení zůstává zachována.
- **Soubory a hranice testů:** viz `docs/task2/README.md`. Záložní patch: `0007-feat-validate-external-dialing-…`.
- **Test bez telefonu:** spusť kontroly v `tests/Sefirah.LogicChecks`; nevytáčej skutečné číslo bez samostatného povolení.

## Připravené, zatím neimplementované

- **Auto-ukládání volaných lidí do Google Contacts** (HubSpot / Lusha / Apollo přes nové Chrome rozšíření, skupina „base.com klienti“). Specifikace: `Claude Done Work\Automatizace a Nastroje\2026-11-10 Sefirah Dialer Paste\SPEC-Sefirah-auto-contacts.md`. Uložení po potvrzení je implementováno jako mod 0010 níže; kontext z vytáčení (F08) se předává, pokud odkaz nese jméno (rozšíření ho záměrně neposílá), viz `docs/integrations/README.md`.

## Build a instalace (co dělá Build-Install.cmd)

- .NET 10 SDK per-user v `%LOCALAPPDATA%\Microsoft\dotnet` (bez admina).
- `mrmsupport.dll` z NuGet balíčku `microsoft.windows.sdk.buildtools` (Windows SDK není potřeba).
- Výstup se kopíruje do `C:\Users\s.grolik\Apps\Sefirah` a registruje přes `Add-AppxPackage -Register` (Developer Mode musí být zapnutý). Identita zůstává `shrimqy.Seki-PhoneLink`, takže párování a data zůstanou. Windows nepřeinstaluje stejnou verzi, proto skript zvedá poslední číslo verze v kopii manifestu.
- Jen build bez instalace (nic nezavře, nekopíruje ani neregistruje): `.\mods\build-install.ps1 -BuildOnly`.
- Návrat na oficiální verzi: `Get-AppxPackage shrimqy.Seki-PhoneLink | Remove-AppxPackage`, pak Sefirah z Microsoft Store (párování se ztratí).

Poznámka k Task 2 (logický mod 0007): implementace a review opravy tvoří více navazujících commitů. Updater je přehraje v pořadí historie. Záložní patche jsou po jednom na mod (feature větev = jeden patch); číslo patche = číslo modu níže.

### Export z větve s merge commity
`git format-patch` merge commity vynechá, takže větev, kde se slučovaly feature větve, které obě měnily `src` (např. `feat/sales-integrations-2`), nejde exportovat přímo. `export-mods.ps1` to pozná a zastaví se. Postup (historie větve se nepřepisuje):
1. Dočasná lineární větev: pro každý first-parent krok od `master` vytvoř commit se stejným stromem, `git commit-tree <krok>^{tree} -p <předchozí> -m "<mod>"`, poslední `git branch export/mods-<datum> <sha>`. Ověř `git diff --stat export/mods-<datum> <větev>` = prázdné.
2. `.\mods\export-mods.ps1 -Ref export/mods-<datum>`. Řádek `Subject: [PATCH n/m]` se u starých patchů změní jen počtem; obsah je stejný, staré patche vrať, ať zůstanou byte-identické.
3. Ověření: dočasný worktree na `mods/BASE`, `git am --keep-cr mods/patches/*.patch`, pak `git diff --stat <přehráno> <větev> -- src` musí být prázdné.
4. Dočasnou větev smaž (`git branch -D export/mods-<datum>`) a dočasný worktree odeber (`git worktree remove <cesta>`).

Takto vznikly patche 0007–0015 z `feat/sales-integrations-2` (892ff6f, 4. 12. 2026): přehrání na `mods/BASE` dává strom `src` shodný s větví (`7864456`). Patch 0015 byl týž den obnoven po opravách finálního review (lineární commit se stromem větve nad 0014, ostatní patche byte-identické); přehrání 0001–0015 na `mods/BASE` dává strom `src` `570c3d7`, shodný s větví.

Patche 0016 (call events) a 0017 (záložka Sales) vznikly 4. 12. 2026 stejně, jen bez dočasné větve: `git commit-tree ae2b61f^{tree} -p d042327` a `git commit-tree 0c1f55f^{tree} -p <0016>`, pak `git format-patch d042327..<0017> --start-number 16 -- src`. Patche 0001–0015 zůstaly byte-identické; přehrání 0001–0017 na `mods/BASE` dává strom `src` `a8a2552`, shodný s `master` 0c1f55f. Pozor: `export-mods.ps1` přímo z `master` by linku B (na master dva souhrnné commity b2717a1 + d042327) slil do dvou patchů a přečísloval 0009+; proto ne.

Dočasné větve `export/mods-20261203` a `wip/patches-20261203` zůstaly (mazání větví agentem blokuje hook); smazat ručně: `git branch -D export/mods-20261203 wip/patches-20261203`.

### 0008 – Ochrana konceptů, fronta aktivací a obnova linky (Task 3)
- Co: nový SMS odkaz vyžádá rozhodnutí před nahrazením textu/příloh; aktivace se neztrácejí v singleton slotu. Nebezpečné nebo neotevřené požadavky jsou viditelně odmítnuty.
- Telefonní linka: omezená obnova PhoneLineWatcher, ochrana proti starým callbackům; žádné automatické opakování vytáčení. PLT watcher a skutečné audio jsou samostatné omezení.
- Testy a přejímka: docs/task3/README.md, tests/Sefirah.LogicChecks a tests/Sefirah.WatcherChecks. Nový kód není součástí dříve instalované verze3.2.0.7.

### 0009 – Volání z HubSpotu a Compassu přes sefirah:dial (Task 4, F06–F08)
- Co: odkaz `sefirah:dial` (DialRequest v1 s ID, expirací a kontextem kontaktu) předvyplní dialer a ukáže kontext jako neověřený; opakovaný požadavek se stejným ID nic nezmění ani znovu nevytočí. Nastavení → General → **Volání z CRM (sefirah:dial)** (výchozí vypnuto). Chrome rozšíření MV3 v `extension/`.
- Podrobnosti: docs/integrations/hubspot-compass-calling.md.

### 0010 – Uložení klienta do Google Contacts (Task 4, F12)
- Co: návrh kontaktu a uložení až po potvrzení, undo jen vlastního kontaktu, nejistý výsledek se dohledá místo nového POST. Nastavení → General → **Ukládat klienty do Google Contacts** + **Google účet (OAuth)** (výchozí vypnuto). Tlačítko se ukáže po vytočení přes odkaz z 0009, který nese jméno a CRM zdroj (z rozšíření zatím ne, to jméno neposílá).
- Podrobnosti: docs/integrations/google-contacts.md; rozcestník integrací: docs/integrations/README.md.

### 0011 – Outbox hovorů, retence exportu, CSV ochrana a CI (Task 5 PR A)
- Co: trvalá identita hovoru deviceId:callLogId + verze, JSON outbox se stavy Pending/InFlight/Done/Failed/Unknown (zatím bez sinku, nic se neodesílá). Nastavení → General → **Call history export retention** (výchozí Keep = dosavadní chování). Jména kontaktů v CSV jsou chráněná proti formula injection. GitHub Actions checks.yml spouští kontroly.
- Podrobnosti: docs/integrations/call-outbox.md.

### 0012 – Potvrzený zápis výsledku hovoru do HubSpotu a text pro Compass (Task 5 PR B, F10/F11)
- Co: u vybraného hovoru tlačítko **Zapsat výsledek hovoru** otevře návrh (záznam, směr, délka, technický stav, výsledek zvolený člověkem, poznámka). Do HubSpotu (CRM Calls API v3 + asociace) se zapíše až po potvrzení; vypnuto, dokud uživatel v Nastavení → General neuloží Portal ID a token. **Kopírovat pro Compass** jen zkopíruje text a otevře Compass.
- Podrobnosti: docs/integrations/hubspot-call-writeback.md.

### 0013 – Propojení kontextu z vytáčení se zápisem a kontakty, review opravy (Task 5)
- Co: kontext z `sefirah:dial` (0009) se předá návrhu Google kontaktu (0010) a zápisu do HubSpotu (0012); záznam z odkazu se nabídne až po read-only ověření v nastaveném portálu („z odkazu (neověřeno)“). Poškozený `google-contacts-ledger.json` se zachová (`.bad`) a nic se nevytvoří ani nevrátí. Retence outboxu maže i Failed. CI spouští i testy rozšíření.
- Soubory: `Services/Integrations/DialContextAdapter.cs` a `GoogleContacts/JsonContactLedgerFile.cs` (nové), `HubSpot/HubSpotContactLookup.cs`, `Dialogs/CallWriteDialog.cs`, `ViewModels/CallsPageViewModel*.cs`, `Services/ContactContextStore.cs`.

### 0014 – Apollo/Lusha jako zdroj kontextu stránky v DialRequest v1 (F14)
- Co: požadavky ze stránek Apollo/Lusha nesou jen číslo a jméno ze stránky; parser u nich odmítne CRM identitu i návratovou URL, dialer je označí „Apollo/Lusha (stránka)“ pod „Podle odkazu (neověřeno)“ a nemapují se do návrhu Google kontaktu. Stále za vypínačem **Volání z CRM** (výchozí vypnuto); rozšíření nedělá žádná placená dohledání (Lusha/Apollo kredity).
- Podrobnosti: docs/integrations/lusha-apollo-context.md.

### 0015 – Zápis výsledku hovoru přímo do Compassu (Compass MCP)
- Co: když je zapnuto Nastavení → General → **Compass – zápis výsledku hovoru (přímo)** (výchozí vypnuto), nahradí **Zapsat do Compassu…** tlačítko Kopírovat pro Compass z 0012 (rozhoduje jen tento přepínač; bez připojeného účtu přes **Compass účet (OAuth, neověřeno) → Připojit**, OAuth PKCE, loopback `127.0.0.1`, nabídne další dialog jen **Kopírovat text** a Compass neotevře). Klienta vybere vždy člověk (read-only `search_clients`; klient z odkazu `sefirah:dial` se jen nabídne jako neověřená volba, nikdy předvybraný), výsledek z číselníku Compassu se nikdy nepředvyplňuje; `log_client_contact` se zavolá až po potvrzení, s idempotentním klíčem bez telefonního čísla a vlastním outboxem. Zahrnuje review opravy (pravdivý text při opakování, nové potvrzení v dialogu, kontrola `iss`, chyby RPC).
- Soubory: `Services/Integrations/Compass/*` (nové), `Dialogs/CompassCallDialog.cs` (nový), `Services/Settings/GeneralSettingsService.Compass.cs`, `ViewModels/Settings/GeneralViewModel.Compass.cs`, `Views/Settings/GeneralPage.xaml`, `Dialogs/CallWriteDialog.cs`, `DialContextAdapter.cs`, `AppLifecycleHelper.cs`.
- Stav: ověřeno jen proti falešné HTTP vrstvě (`tests/Sefirah.LogicChecks/CompassWritebackChecks.cs`); proti skutečnému Compassu se nikdo nepřihlásil ani nic nezapsal. Podrobnosti: docs/integrations/compass-direct.md.

Bez patche (mění jen `extension/` a `docs/`, ne `src`): **HubSpot embedded calling (F13)**, widget s Calling Extensions SDK, viz docs/integrations/hubspot-embedded-calling.md. Rozšíření od verze 0.2.1 nepřidává na Compassu tlačítko Volat přes Sefirah (volá se přes `tel:` odkazy z Telephone Number Detection), viz docs/integrations/compass-direct.md.

### 0016 – Call events for Call Cockpit
- **Co:** Sefirah posílá události hovoru `dial` / `ringing` / `active` / `ended` (stabilní `call_id`, směr, vyčištěné číslo, jméno kontaktu nebo `null`) jako JSON `POST` na lokální Call Cockpit (kontrakt v1, `Claude Done Work\Automatizace a Nastroje\2026-12-02 Sefirah Call Copilot\PHASE1-CONTRACT.md`). Odesílá se na pozadí z jedné fronty přesně v pořadí, v jakém byly stavy zachyceny (nejdřív zápis do jsonl, pak `POST`), s timeoutem 1,5 s, bez přesměrování a bez proxy; chyby se jen zalogují, hovor ani UI nikdy nečeká. Každý typ jde za hovor nejvýš jednou. Každá událost se navíc připíše jako řádek do `Documents\Sefirah\call-events.jsonl`; když soubor přesáhne 5 MB, přejmenuje se na `call-events.1.jsonl` (starší `.1` se přepíše) a začne nový. Nastavení → General: **Send call events to Call Cockpit** (výchozí ON, tedy po instalaci se události zapisují a odesílají bez dalšího nastavení) a **Call Cockpit URL** (výchozí `http://127.0.0.1:8787/api/call-event`; jiná adresa než `http://127.0.0.1` / `http://localhost` se nepoužije).
- **Odkud:** Bluetooth linka (`IPhoneLineService.CallStateChanged` v `CallFeature`: Dialing → `dial`, Incoming → `ringing`, Talking → `active`, Ended/Lost → `ended`; vyzvánějící hovor se sleduje do konce, aby i zmeškaný/odmítnutý poslal `ended`; konec relace hovoru v `OnSessionEnded`) a oznámení z telefonní aplikace bez Bluetooth (`HandleCallInfoAsync`: Ringing / InProgress / MissedCall, `call_id` se generuje podle zařízení + čísla: události stejného čísla do 60 s od sebe patří k jednomu hovoru, nový `call_id` začne až po `ended` nebo po delší pauze). **Omezení cesty přes oznámení:** telefon tu hlásí jen vyzvánění, probíhající hovor a zmeškaný hovor, takže `ended` vznikne jen u zmeškaného hovoru; přijatý hovor `ended` nedostane.
- **Soubory:** `Services/CallEventTracker.cs` (nový, čistá logika: payload, de-dup, allow-list URL), `Services/CallEventPublisher.cs` (nový, HTTP + jsonl), `Services/CallEventQueue.cs` (nový, FIFO fronta a rotace jsonl), `Features/CallFeature.cs`, `Helpers/AppLifecycleHelper.cs` (registrace), settings (jako 0003: `IGeneralSettingsService.cs`, `GeneralSettingsService.cs`, `GeneralViewModel.cs`, `GeneralPage.xaml`), `tests/Sefirah.LogicChecks/CallEventChecks.cs`.
- **Test bez telefonu:** spusť kontroly v `tests/Sefirah.LogicChecks` (payload, čištění čísla, `null` jméno, de-dup, směr, okno 60 s pro `call_id`, limit otevřených klíčů, pořadí fronty, rotace jsonl, allow-list URL). **S telefonem (autorizované testovací číslo):** spusť Call Cockpit server, zavolej → v `Documents\Sefirah\call-events.jsonl` a na serveru `dial`, `active`, `ended` se stejným `call_id`.

### 0017 – Záložka Sales (vložený Call Cockpit)
- **Co:** nová záložka **Sales** v horní navigaci vedle Calls / Zprávy / Aplikace (ikona aktovky, popisek v resw en / en-US / cs-CZ; viditelná i bez připojeného telefonu). Obsah je lokální Call Cockpit ve WebView2: adresa = origin z nastavení **Call Cockpit URL** (mod 0016) + `/cockpit`, povolené jen `http://127.0.0.1` / `http://localhost` (stejný allow-list jako 0016). Stránka se cachuje (`NavigationCacheMode=Required`), takže při přepínání záložek běží dál. Když se nenačte: hláška „Call Cockpit neběží“, tlačítko **Zkusit znovu**, cesta `Klientska_DB\START_COCKPIT.bat` a **Otevřít složku** (Explorer přes Launcher, .bat se nespouští).
- **Odkazy:** `tel:` / `sms:` / `smsto:` jdou do vlastního zpracování Sefirah (`App.OpenExternalLink` → stejná cesta jako odkaz z Windows: dialer / koncept SMS, platí volba *Dial phone links immediately*). Ostatní `http(s)` mimo origin cockpitu a každé nové okno (`target=_blank`) se otevřou ve výchozím prohlížeči; ve WebView se navigace zruší. Jiná schémata (`javascript:`, `file:`, `mailto:` …) se zablokují.
- **Auto-přepnutí:** když hovor začne vyzvánět (příchozí) nebo vytáčet (odchozí), Sefirah přepne na Sales, jednou za hovor. Bluetooth linka přes `IPhoneLineService.CallStateChanged` (vlastní odběr vedle `CallFeature`), telefonní aplikace bez Bluetooth přes `MessageHandler` (`CallInfo` Ringing). Nastavení → General: **Switch to Sales on calls** (výchozí ON). Start screen má novou volbu **Sales**.
- **Soubory:** `Utils/SalesCockpit.cs` (nový, čistá logika: adresa, směrování odkazů, jednou za hovor), `Services/SalesTabSwitcher.cs` (nový), `Views/SalesPage.xaml(.cs)` (nový; WebView2 jen pro Windows, net10.0-desktop ukáže tlačítko *Otevřít v prohlížeči*), `Views/MainPage.xaml(.cs)`, `App.xaml.cs` (`OpenExternalLink`), `Services/MessageHandler.cs`, `Helpers/AppLifecycleHelper.cs` (registrace), `Strings/{en,en-US,cs-CZ}/Resources.resw`, settings (jako 0003 + `StartScreen.Sales`), `tests/Sefirah.LogicChecks/SalesCockpitChecks.cs`. `CallFeature.cs`, `CallEventPublisher.cs` ani `CallEventTracker.cs` se nemění.
- **Test bez telefonu:** spusť kontroly v `tests/Sefirah.LogicChecks` (adresa cockpitu, allow-list, směrování odkazů, jednou za hovor). Ručně: bez běžícího serveru → Sales ukáže hlášku; spusť `START_COCKPIT.bat` → **Zkusit znovu** → cockpit; odkaz HubSpot/Gmail → prohlížeč; „Napsat SMS“ → Zprávy s předvyplněným číslem. **S telefonem (autorizované testovací číslo):** příchozí/odchozí hovor → Sefirah přepne na Sales.
