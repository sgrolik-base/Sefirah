# Compass: volání přímo z Compassu a zápis výsledku zpět (větev `feat/compass-writeback`)

**Stav ověření (3. 12. 2026):** kód je ověřený jen proti falešné HTTP vrstvě (`tests/Sefirah.LogicChecks/CompassWritebackChecks.cs`). Proti skutečnému Compassu se **nikdo nepřihlásil a nic se nezapsalo**. Veřejná OAuth metadata Compassu byla jen přečtena (neautentizovaný GET). Zda Compass přihlášení aplikace „Sefirah“ vůbec přijme, je **neověřené** (viz oddíl 3).

> **Před prvním Připojit:** nápověda Compassu (v1.31.0) výslovně říká, že připojit se smí jen aplikace Claude a jiné Compass odmítne. Stisk **Připojit** by tedy vědomě zkoušel omezení, které provozovatel Compassu stanovil. Dokud autor Compassu Sefirah písemně nepovolí (oddíl 4), nechte zápis do Compassu **vypnutý** a **Připojit** nestiskejte; používejte `tel:` + Kopírovat text.

## 1. Volání: doporučená cesta je `tel:` odkaz

Volání z Compassu už funguje bez úprav:

1. V Chromu je nainstalované rozšíření třetí strany **Telephone Number Detection**. Viditelná čísla na stránce Compassu převede na odkazy `tel:`.
2. Klik na takový odkaz → Chrome se zeptá, čím odkaz otevřít → **Sefirah** (je registrovaná jako obsluha `tel:`, mod 0002; ve Windows musí být Sefirah nastavená jako výchozí aplikace pro TEL).
3. Sefirah předvyplní dialer, nebo rovnou vytočí (volba *Dial phone links immediately*).

To je **doporučená cesta**. Omezení: `tel:` nese jen číslo. Sefirah neví, ke kterému klientovi hovor patří (žádné `company_id`), proto se klient při zápisu vybírá ručně (oddíl 2).

### Naše rozšíření na Compassu nic nepřidává

Rozšíření Sefirah (`extension/`) dřív přidávalo tlačítko „Volat přes Sefirah“ ke každému `a[href^="tel:"]` i v Compassu. Na Compassu tyto odkazy vytváří právě Telephone Number Detection, takže by u každého čísla byly dvě akce vedle sebe. Od verze rozšíření 0.2.1 (na samostatné větvi `feat/compass-writeback` 0.1.1) proto:

- `manifest.json` nemá pro `compass.basetools.cz` žádný content script ani host permission (hlídá to `extension/tests/manifest.test.js`);
- adaptér `extension/src/adapters/compass.js` zůstal jen kvůli testům validace `sefirah:dial` a pro případné vrácení;
- v HubSpotu se nic nemění.

Kdo by chtěl tlačítko v Compassu vrátit (např. bez Telephone Number Detection), vrátí do `manifest.json` blok `content_scripts` pro `https://compass.basetools.cz/*` a odpovídající `host_permissions`, a **vypne** Telephone Number Detection pro compass.basetools.cz (Chrome → Rozšíření → Podrobnosti → Přístup k webům). Obě najednou nepoužívat.

## 2. Zápis výsledku hovoru do Compassu

### Jak to vypadá

1. Hovory → u hovoru tlačítko zápisu → dialog „Výsledek hovoru“ (HubSpot). Když je zápis do Compassu zapnutý, druhé tlačítko je **Zapsat do Compassu…** (jinak zůstává původní **Kopírovat pro Compass**).
2. Otevře se návrh pro Compass:
   - **Klient:**
     - hovor přišel přes `sefirah:dial` s klientem Compassu (rozšíření od 0.2.1 takový odkaz netvoří, mohl by ho tedy podstrčit libovolný web) → klient se jen **nabídne** v seznamu jako „z odkazu (neověřeno)“, **nikdy není předvybraný**; uživatel ho musí sám vybrat, nebo vyhledat jiného;
     - hovor přes `tel:` (běžný případ) → klient prázdný. Uživatel napíše název, doménu nebo IČO, klikne **Hledat** (read-only nástroj `search_clients`) a **sám vybere** klienta. Sefirah nevybere nikoho sama, ani když je výsledek jediný.
   - **Výsledek** (číselník Compassu): Nedovoláno, Mluvili jsme, Zájem, Bez zájmu, Schůzka domluvena, Vyhráno. Nikdy se nepředvyplňuje.
   - **Poznámka**, volitelně **další krok** (text ≤ 200 znaků, termín dnes nebo později, na tahu já / klient).
   - Náhled **přesného textu**, který Compass uloží (kanál = hovor), např.:
     ```
     Výsledek: Mluvili jsme
     Hovor odchozí, délka 1 min 5 s (zapsáno ze Sefirah)
     Poslat ceník
     ```
3. Nic se neodešle, dokud uživatel nestiskne **Zapsat do Compassu**. Text nad 2000 znaků se neořízne, potvrzení je zablokované (Compass by ho odmítl taky).
4. **Kopírovat text** = záložní cesta: text do schránky, zápis v Compassu ručně přes Zapsat kontakt. Starý `CompassNoteFormatter` zůstává pro vypnutý stav. Když soubor `compass-writes.json` nejde přečíst, dialog to napíše a nabídne jen Kopírovat text (nic se neuloží ani neodešle).

### Co se posílá

MCP server `https://compass.basetools.cz/api/mcp`, JSON-RPC `tools/call` → `log_client_contact`:

| Pole | Hodnota |
|---|---|
| `company_id` | vybraný klient (HubSpot company id podle výsledku `search_clients`) |
| `channel` | `call` |
| `text` | náhled výše, ≤ 2000 znaků |
| `occurred_at` | začátek hovoru v UTC |
| `idempotency_key` | `sefirah-call-<40 hex SHA-256 z deviceId:callLogId>-r<revize>`; žádné telefonní číslo |
| `next_step` | jen když ho uživatel vyplnil |

### Odolnost (outbox)

- Vlastní soubory `LocalState/Integrations/compass-outbox.json` a `compass-writes.json` (stejný hovor může jít i do HubSpotu).
- Potvrzení se uloží dřív, než se cokoli pošle. Každé opakování jednoho potvrzení nese **stejný klíč**; Compass opakování se stejným klíčem do 24 h nezapíše podruhé.
- **Na pozadí se nic neposílá.** Frontu zpracuje jen stisk **Zapsat do Compassu** v dialogu hovoru. Čekající nebo nejistý zápis se tedy znovu pošle, až uživatel otevře ten hovor a stiskne Zapsat znovu. Jeden stisk zpracuje **celou frontu**: odejdou i dříve potvrzené, dosud neodeslané zápisy jiných hovorů (nic nepotvrzeného nikdy).
- Timeout, výpadek sítě, 5xx, JSON-RPC chyba serveru (např. `-32603 Internal error`, i po možném uložení zápisu) → stav Unknown. Compass nemá dotaz „existuje zápis s tímto klíčem?“, takže reconcile neumí hledat: další stisk Zapsat do **23 h** od prvního pokusu pošle zápis znovu se stejným klíčem (bezpečné díky idempotenci), potom zůstane Unknown a člověk zkontroluje historii klienta v Compassu.
- 401 → jednou obnovit token a zopakovat stejný požadavek; když obnovení selže, zápis čeká ve frontě a Nastavení ukáže „připojte znovu“. Po novém Připojit je potřeba hovor otevřít a stisknout Zapsat.
- Výpadek token endpointu při obnově tokenu (timeout, síť, 5xx, 429) → `log_client_contact` neodešel, zápis zůstává čekající (ne Unknown) a 23h okno se nespustí; další stisk Zapsat ho pošle.
- 429 → do uplynutí `Retry-After` (jinak 30 s) se nic nepošle, zápis zůstává ve frontě; po uplynutí ho odešle další stisk Zapsat.
- Termín dalšího kroku Compass kontroluje při příjmu („dnes nebo později“). Krok s dnešním termínem, který odejde až další den (čekání na přihlášení nebo 429), Compass odmítne → Failed, opravit termín a potvrdit znovu.
- Chyba nástroje (`isError`, validace, klient nenalezen, bez práv) nebo JSON-RPC chyba „požadavek se neprovedl“ (`-32700`, `-32600`, `-32601`, `-32602`) → Failed, automaticky se neopakuje. Uživatel může návrh opravit a potvrdit znovu: to je nová revize a **nový** klíč (pro případ, že Compass pod klíčem uložil i chybovou odpověď).
- Zápis v Compassu nejde upravit: když se hovor později znovu importuje (jiná délka), do Compassu se znovu nepíše.
- Retence (F15) platí i pro Compass: po lhůtě zmizí číslo, jméno a text; u zapsaných hovorů zůstane jen záznam proti duplicitě.

### Přihlášení (OAuth)

Nastavení → Obecné → **Compass – zápis výsledku hovoru (přímo)** (výchozí **vypnuto**) a **Compass účet → Připojit**:

1. dynamická registrace klienta (`POST /oauth/register`, `client_name` = **Sefirah**, veřejný klient, `token_endpoint_auth_method=none`, redirect `http://127.0.0.1:<náhodný port>/`);
2. prohlížeč: `/oauth/authorize` s PKCE S256, `scope=kompas.read kompas.write offline_access`, `resource=https://compass.basetools.cz/api/mcp`; přihlášení Googlem a souhlas v Compassu;
3. kontrola `state` a `iss` (Compass `iss` podporuje, proto odpověď bez `iss` je odmítnutá jako `MISSING_ISS`, RFC 9207 §2.4), výměna kódu na `/oauth/token`.

**Připojit** jde stisknout jen se zapnutým zápisem (vypnuto = Sefirah Compass nekontaktuje vůbec). Když registrace selže, loopback port se hned zavře. **Odpojit** funguje vždy (smaže lokální přihlášení a požádá Compass o zneplatnění).

Client id a refresh token jsou ve Windows Credential Locker (stejně jako Google), access token jen v paměti, nic se neloguje. Odpojit = smazání lokálně + `POST /oauth/revoke`. Compass sám odpojí aplikaci po 30 dnech nepoužívání; odvolat ji jde i v Compassu → Moje tokeny → Připojené aplikace.

## 3. Co je ověřené a co ne

**Ověřeno (veřejná metadata, GET bez přihlášení, 3. 12. 2026):**

- `/.well-known/oauth-protected-resource` → resource `…/api/mcp`, autorizační server `https://compass.basetools.cz`, scopes `kompas.read`, `kompas.write`.
- `/.well-known/oauth-authorization-server` → `authorize`, `token`, `revoke`, **`registration_endpoint`** (dynamická registrace), jen `code` + PKCE **S256**, `token_endpoint_auth_methods_supported: ["none"]` (veřejný klient), `refresh_token`, `client_id_metadata_document_supported: true`, `authorization_response_iss_parameter_supported: true`, scope `offline_access`.
- `POST /api/mcp` bez tokenu → 401 s `WWW-Authenticate: Bearer resource_metadata=…`.
- Schéma nástrojů `log_client_contact` a `search_clients` (z již připojeného Claude Code, jen schéma, bez volání).
- Nepřímo: Codex CLI (aplikace, která není Claude) se 13. 11. 2026 dostal přes registraci až na stránku přihlášení s loopback adresou `127.0.0.1:65099`; přihlášení pak vypršelo, takže výsledek souhlasu neznáme.

**Neověřeno:**

- **Zda Compass aplikaci „Sefirah“ přihlásí.** Nápověda Compassu (v1.31.0, „Claude a MCP“) říká: *„Připojit jde jen Claude (claude.ai, Claude Desktop, Claude Code); jiné aplikace Compass odmítne.“* Sefirah se za Claude nevydává a vydávat nebude. Pokud Compass jiné aplikace skutečně odmítá, Připojit skončí chybou (`REGISTER_4xx`, `AUTHORIZE_…` nebo `TOKEN_4xx`) a zbývá Kopírovat text.
- Zda registrace přijme libovolný loopback port (proto se registruje při každém Připojit znovu).
- Tvar výsledku `search_clients` (parser zkouší `company_id`/`id` a `nazev`/`name`); tvar výsledku `log_client_contact` (`zapis_id`).
- Zda id klienta v URL Compassu (`/clients/<id>`) je HubSpot company id; proto se klient z odkazu jen nabízí jako neověřená volba a není předvybraný.
- Zda Compass ukládá pod klíčem idempotence i chybové odpovědi (ošetřeno novou revizí klíče).
- Limity: 60 požadavků/min a 60 zápisů/h na člověka (podle nápovědy); jeden zápis = `initialize` + notifikace + `tools/call`.

## 4. Co by musel povolit autor Compassu

Kdyby Compass aplikaci Sefirah odmítl, stačí jedno z:

1. Povolit veřejného nativního klienta **„Sefirah“** přes dynamickou registraci (nebo mu vydat pevné `client_id`) s redirectem `http://127.0.0.1` na libovolném portu (RFC 8252 §7.3), PKCE S256, scope `kompas.write` a `offline_access` — a pustit pro něj nástroje `search_clients` a `log_client_contact`.
2. Nebo zveřejnit Client ID Metadata Document pro Sefirah na allowlistu (Compass CIMD podporuje), pokud allowlist řídí právě to.

Užitečné navíc (ne nutné): čtecí nástroj „najdi zápis podle `idempotency_key`“, aby šlo nejistý zápis dohledat i po 24 h.

Do té doby: doporučená cesta je `tel:` + **Kopírovat text** do Zapsat kontakt, nebo zápis přes Claude (Claude Code / claude.ai mají Compass MCP oficiálně).

## 5. Soubory

`src/Sefirah/Services/Integrations/Compass/*` (`CompassOAuthClient`, `CompassMcpClient`, `CompassCallDraft`, `CompassWriteStore`, `CompassCallSink`, `CompassCallService`, `HttpClientCompassHttp`, `CompassContracts`), `Services/Settings/GeneralSettingsService.Compass.cs`, `DialContextAdapter.CompassClientFor`, `Dialogs/CompassCallDialog.cs`, úpravy `CallWriteDialog.cs`, `CallsPage.xaml.cs`, `GeneralViewModel.Compass.cs`, `GeneralPage.xaml`, `AppLifecycleHelper.cs`, `CallsPageViewModel.cs`; loopback přijímač předává `iss`. Rozšíření: `extension/manifest.json`, `extension/tests/manifest.test.js`.
