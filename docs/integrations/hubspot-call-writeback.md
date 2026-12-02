# Potvrzený zápis výsledku hovoru do HubSpotu, text pro Compass (F10, F11) a poznámka k F13

Task 5 PR B. Staví na outboxu z PR A ([call-outbox.md](call-outbox.md)). Jediný vlastník CRM zápisu hovoru je **HubSpot Calls API**; Compass dostane jen text ke zkopírování (uživatel zapisuje sám), takže nevznikne Note + Call duplicita automaticky.

**Stav ověření:** všechno níže je ověřeno jen proti fake HTTP vrstvě (`tests/Sefirah.LogicChecks/HubSpotWritebackChecks.cs`). Žádné volání skutečného HubSpot API ani Compassu neproběhlo. Před ostrým použitím je nutný test v sandbox portálu (viz „Otevřené body“).

## Výchozí stav: vypnuto

- Bez uloženého tokenu `HubSpotCallSink.State == NotConfigured`: dialog nehledá kontakty a tlačítko **Zapsat do HubSpotu** je neaktivní. Nic se neodesílá.
- Nastavení → General → **HubSpot – zápis výsledku hovoru**: token soukromé aplikace (+ nepovinně Portal ID) → **Uložit**; **Odpojit** token smaže.
- **Portal ID se bere z HubSpotu, ne ze vstupu:** Uložit nejdřív zavolá read-only `GET /account-info/v3/details` s tokenem (`HubSpotAccountVerifier`) a uloží `portalId` z odpovědi. Vyplněné Portal ID musí s ním souhlasit, jinak se nic neuloží; stejně tak při 401/403, chybě sítě nebo odpovědi bez `portalId`. (Endpoint a potřebný scope ověřit v sandbox portálu.)
- Token se ukládá jen do Windows Credential Locker (`PasswordVault`, resource `Sefirah.HubSpot`, UserName = Portal ID). Neukládá se do nastavení, outboxu ani `call-writes.json`, neloguje se (`HubSpotCredential.ToString()` ho skrývá, chyby logují jen typ výjimky). Desktop (Skia) build úložiště nemá → funkce je tam nedostupná.
- Potřebné scopes private app nejsou ověřené: čtení kontaktů pro vyhledání a zápis/čtení calls; přesné názvy scopes ověřit v aktuální dokumentaci Calls API a v sandbox portálu.

## Tok po hovoru (potvrzení před zápisem)

1. V historii hovorů vybrat hovor → tlačítko s tužkou **Zapsat výsledek hovoru** (`CallsPage.xaml`, `Dialogs/CallWriteDialog.cs`).
2. Dialog ukáže konkrétní návrh: směr a číslo, začátek, délku, technický stav telefonu (read-only), **záznam v HubSpotu (asociace)**, **výsledek hovoru**, **poznámku**.
   - Kandidáti: explicitní CRM kontext z vytáčení (F08, až bude existovat – zatím žádný zdroj) a jinak read-only `POST /crm/v3/objects/contacts/search` podle čísla (`phone`/`mobilephone` EQ).
   - Jedna shoda → předvybrána (uživatel ji vidí a potvrzuje). **Více kontaktů se stejným číslem → nic předvybrané, potvrzení je zablokované, dokud uživatel nevybere.** Žádná shoda → nelze zapsat (jen Compass text).
   - **Výsledek není nikdy předvyplněný** a neodvozuje se z délky ani typu hovoru: Nedovoláno / Mluvili jsme / Domluvena schůzka / Bez zájmu / Jiný výsledek.
3. Teprve **Zapsat do HubSpotu** uloží potvrzení (`CallWriteConfirmation`) do `LocalState\Integrations\call-writes.json`, zařadí hovor do outboxu a provede jeden průchod. Potvrzený návrh se už nedá přepsat (dialog ho pak ukáže read-only se stavem); tlačítko jen dokončí/reconciluje čekající zápis.
   - **Výjimka – HubSpot zápis definitivně odmítl** (outbox `Failed`, žádné `RemoteCallId`, tj. nic nevzniklo; např. 403 chybějící scope, 400, 404 smazaný kontakt, jiný portál): dialog návrh znovu odemkne (předvyplní výsledek a poznámku, znovu vyhledá kontakty). Nové potvrzení nahradí uložené a položka se vrátí do `Pending` (`CallOutbox.RequeueFailedAsync`) → právě jeden nový POST.
   - **Hovor starší než retence:** pokud už proběhla retenční čistka a hovor začal před jejím cutoffem, outbox ho nezařadí (`Expired`, mohl být dříve zapsán a smazán). Potvrzení se pak neuloží a dialog řekne „Hovor je starší než nastavená retence historie, do HubSpotu se nezapíše.“ Hovor, který už zapsán byl (`RemoteCallId`), se ukáže jako zapsaný.
   - Nečitelný `call-writes.json` (poškozený/zamčený): dialog to oznámí, nic neodešle a soubor nepřepíše. Chyby v dialogu i otevírání dialogu se zachytí (žádný pád aplikace); během vyhledávání kontaktu je tlačítko neaktivní, aby se neotevřely dva dialogy.
   - Hledání kontaktu, které selže, se ukáže jako chyba (ne jako „žádný záznam“); 401 při hledání přepne stav na `NeedsReconnect`.
4. Neověřený/nepotvrzený hovor sink odmítne bez jediného HTTP požadavku (`Rejected` → `Failed`).

## Co se zapíše (`HubSpotCallSink.BuildProperties`)

`POST /crm/v3/objects/calls` s inline asociací (`HUBSPOT_DEFINED`, typ 194 call→contact, 182 call→company, 206 call→deal):

| Vlastnost | Hodnota |
|---|---|
| `hs_timestamp` | začátek hovoru (ms UTC) |
| `hs_call_title` | `Hovor (Sefirah) – <výsledek>` |
| `hs_call_body` | Výsledek, Technický stav, Poznámka, `Sefirah ID: <marker>` (řádky `<br>`, `& < >` escapované) |
| `hs_call_direction` | `OUTBOUND` / `INBOUND` |
| `hs_call_duration` | délka v ms |
| `hs_call_to_number` / `hs_call_from_number` | vyčištěné číslo |

`hs_call_status` ani `hs_call_disposition` se **nenastavují**: technický stav z telefonu není „Connected“ a disposition GUIDy jsou specifické pro portál (neověřeno). Obchodní výsledek je proto v textu těla a titulku.

Portál cíle musí odpovídat portálu uloženého tokenu (ověřenému přes account-info při uložení), jinak `Rejected` bez požadavku a reconciliation se v cizím portálu nespouští. Po výměně tokenu za jiný portál tedy čekající zápisy pro původní portál skončí `Failed` bez požadavku; uživatel je může přesměrovat novým potvrzením.

## Idempotence a reconciliation

- Trvalý klíč `deviceId:callLogId`; po úspěchu se ukládá `RemoteCallId`. Novější verze hovoru (např. dopočítaná délka) se posílá jako `PATCH /crm/v3/objects/calls/{id}`, nikdy nový POST.
- Před každým POST se zapíše `LastCreateAttemptUtc`.
- **Timeout / výjimka / 5xx po POST** → outbox `Unknown`. Žádný opakovaný POST: `ReconcileAsync` hledá `POST /crm/v3/objects/calls/search` s filtrem `hs_call_body CONTAINS_TOKEN <marker>`, výsledek ještě lokálně ověří, že tělo marker opravdu obsahuje. Nalezeno → uloží ID, `Done`. Nenalezeno do 10 minut od pokusu (`SearchIndexGrace`, zpoždění indexu vyhledávání) → zůstává `Unknown`; teprve po této době → `Pending` a jedno nové odeslání.
- **Marker:** `sefirah` + 20 hex znaků SHA-256 z trvalého klíče (neobsahuje číslo ani ID zařízení), jedno alfanumerické slovo kvůli tokenizaci.
- **Kompromis volby markeru:** HubSpot nedokumentuje serverovou idempotenci pro Calls API a `hs_call_external_id`/`externalCallId` patří k Calling SDK (INTEGRATIONS.md: z jeho existence nelze tvrdit idempotenci). Marker v `hs_call_body` nevyžaduje administraci portálu, ale je viditelný v textu a uživatel ho může smazat (pak reconciliation záznam nenajde a po 10 minutách může vzniknout duplicita). Robustnější varianta je vlastní textová vlastnost (např. `sefirah_call_key`) s filtrem `EQ` – vyžaduje založení vlastnosti v portálu adminem; neimplementováno.
- Více nalezených záznamů (jen po dřívější duplicitě) → použije se nejstarší ID, ostatní zůstávají k ručnímu řešení.

## Chyby

| Odpověď | Stav outboxu | Chování |
|---|---|---|
| 2xx | Done | ID uloženo |
| 401 | Pending (`Deferred`) | `State = NeedsReconnect`; žádné další požadavky, dokud uživatel neuloží nový token |
| 429 | Pending (`Deferred`) | další požadavek nejdřív po `Retry-After` (výchozí 10 s) |
| 5xx / timeout po POST | Unknown | jen reconciliation (viz výše) |
| 5xx / síť při PATCH | Pending | PATCH známého ID je idempotentní, pošle se znovu |
| jiné 4xx (400, 403, 404) | Failed | automaticky se neopakuje; uživatel může návrh opravit a znovu potvrdit (viz výše) |

`SinkOutcome.Deferred` je nový stav v `CallOutbox`: sink potvrzuje, že nic nezapsal, takže položka zůstává `Pending` (a `SentVersion` se vrací). Čekající zápisy se zpracují při dalším potvrzení / stisku tlačítka v dialogu (žádný background timer).

## F11 – Compass po hovoru

`CompassNoteFormatter.Format` vytvoří text:

```
Hovor – odchozí, 2. 12. 2026 14:05, délka 3 min 20 s
Kontakt: Jméno (Firma)
Výsledek: Domluvena schůzka   (nebo „nevybrán“)
Poznámka: …
```

Prázdné jméno/poznámka = řádek se vynechá; Unicode zůstává; konce řádků se normalizují na `\n`. Tlačítko **Kopírovat pro Compass** text vloží do schránky a otevře Compass. Compass nemá doložené zapisovací API → Sefirah do Compassu **nic nezapisuje**; uživatel použije Zapsat kontakt. Formát URL záznamu klienta v Compassu není zdokumentovaný, proto `GetLink` přijme jen `https://compass.basetools.cz/...` (bez user-info a jiného portu) a jinak otevře domovskou stránku.

## F13 – HubSpot Calling Extensions SDK (poznámka ke spike, neimplementováno)

Volání přímo v UI HubSpotu (Calling Extensions SDK: `onDialNumber`, `outgoingCall`, `callCompleted`) je **samostatný spike**, nic z něj zde není. Vyžaduje registrovanou a nasazenou HubSpot aplikaci s hostovaným widgetem a **bezpečný obousměrný lifecycle bridge** mezi webovým widgetem a lokální Sefirah (ověření původu, ochrana proti jiným lokálním procesům; localhost/CORS nejsou autentizace), aby SDK hlásilo skutečné události telefonu, ne jen kliknutí. Při zavedení SDK by vlastníkem zápisu hovoru bylo SDK a tento Calls API zápis by se pro tytéž hovory musel vypnout (jinak duplicitní engagement).

## Otevřené body (před ostrým použitím)

- Sandbox portál: ověřit scopes, povinná pole, vykreslení `hs_call_body` (`<br>`), vyhledávání `CONTAINS_TOKEN` v `hs_call_body`, skutečné zpoždění indexu, asociační typy 194/182/206 a formáty čísel pro vyhledání kontaktu. Readback záznamu a absence duplicit podle TEST-PLAN.md.
- Ruční UI přejímka dialogu a nastavení na instalovaném buildu (zde jen build bez instalace).
- Kontext F08 je zapojený: záznam z odkazu se po read-only ověření (`GetRecordAsync`, stejný portál) předvybere jako „z odkazu (neověřeno)“ (`DialContextAdapter.CreateDraft`). Read-only GET na firmy/obchody potřebuje scope `crm.objects.companies.read` / `crm.objects.deals.read`; bez něj se záznam z odkazu jen nenabídne. Ověřit v sandbox portálu.

## Soubory

`Services/Integrations/{CallWriteDraft,CallWriteStore,CallWriteService,CompassNoteFormatter}.cs`, `Services/Integrations/HubSpot/{HubSpotContracts,HubSpotCallSink,HubSpotContactLookup,HttpClientHubSpotHttp}.cs`, `Platforms/{Windows,Desktop}/Services/HubSpotCredentialStore.cs`, `Dialogs/CallWriteDialog.cs`, úpravy `CallOutbox.cs` (`Deferred`), `CallsPage.xaml(.cs)`, `GeneralPage.xaml`, `GeneralViewModel.cs`, DI v `AppLifecycleHelper.cs` a platformních `ServiceCollectionExtensions.cs`.

## Retence (F15)

Po čistce outboxu (`PurgeDoneAsync`, nastavená retence historie hovorů) se stejným cutoffem čistí i `call-writes.json` (`CallWriteService.PurgeConfirmations`): potvrzení hovorů, které už nejsou v outboxu a začaly před cutoffem, ztratí číslo, jméno kontaktu a poznámku. Zapsané hovory si nechají jen klíč a `RemoteCallId` (ochrana proti duplicitě), nezapsané se smažou. Retence 0 = nic se nemaže. **Odpojit** potvrzení nemaže. Outbox maže po retenci položky `Done` i `Failed` (HubSpot zápis definitivně odmítl, automaticky se neopakuje), takže i jejich nezapsaná potvrzení se pak smažou. `Pending`/`Unknown` (výsledek nejistý) zůstávají záměrně, dokud se neověří – jinak by zápis mohl zmizet nebo se zdvojit. Evidence Google Contacts (`google-contacts-ledger.json`, jen hashe a `resourceName`) pod retenci F15 záměrně nespadá: je potřeba pro zamezení duplicit a „vrátit jen vlastní kontakt“; maže se ručně (viz google-contacts.md).

## Rollback

Revert commitu. Data: smazat `LocalState\Integrations\call-writes.json` a v Nastavení **Odpojit** (smaže token z Credential Locker). Záznamy již zapsané v HubSpotu revert neodstraní.
