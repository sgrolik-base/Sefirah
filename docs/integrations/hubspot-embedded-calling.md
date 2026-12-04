# HubSpot embedded calling (F13) – spike a minimální widget

Stav: větev `feat/hubspot-embedded-calling`. Widget a jeho logika jsou hotové a pokryté `node --test` s falešným SDK. **Nic nebylo ověřeno v živém HubSpotu**, žádná HubSpot aplikace nebyla registrována (to je ruční krok uživatele) a widget nebyl spuštěn v prohlížeči uvnitř HubSpotu. Čísla v testech jsou syntetická (`+420 000 000 xxx`).

**Doporučení (zkráceně):** F13 teď **nenasazovat**. Primární cesta zůstává F06/F07 (rozšíření Chrome → `sefirah:dial`) + F10 (potvrzený zápis hovoru do HubSpotu). Widget nechat zaparkovaný jako ověřitelný spike; vrátit se k němu, až (a) tým bude volat hlavně z HubSpot task queue / tlačítka *Call*, a (b) Sefirah bude mít kanál, kterým může widgetu hlásit skutečný stav hovoru. Zdůvodnění v části 4.

## 1. Co HubSpot vyžaduje (z oficiální dokumentace, čteno 2026-12-03)

Zdroj: [Calling Extensions SDK](https://developers.hubspot.com/docs/api-reference/latest/crm/extensions/calling-extensions/calling-sdk), [Calling settings API (2026-09)](https://developers.hubspot.com/docs/api-reference/latest/crm/extensions/calling-extensions/settings/get-calling-extensions.md), [Legacy apps](https://developers.hubspot.com/docs/apps/legacy-apps/overview).

| Požadavek | Co říká dokumentace | Poznámka / neověřeno |
|---|---|---|
| Vývojářská aplikace | Je potřeba HubSpot developer účet a aplikace; scopes *contacts* a *timeline*. | Od 23. 6. 2026 už nejde založit **legacy public app**; nové aplikace vznikají na developer platformě (projekty, HubSpot CLI). Stránka calling SDK sice pro založení aplikace odkazuje na návod nové developer platformy („If you don't have an app, you can create a new app“), ale sekce nastavení (settings API) stále dokumentuje autentizaci legacy developer klíčem `hapikey`. **Zda settings API a calling extension fungují i pro aplikaci z developer platformy (projekt), je neověřené.** |
| Calling settings | `POST/PATCH/GET/DELETE https://api.hubapi.com/crm/extensions/calling/2026-09/{appId}/settings`, autentizace developer API klíčem (`hapikey`). Pole: `name`, `url`, `height`, `width`, `isReady`, `supportsCustomObjects`, `supportsInboundCalling`, `usesCallingWindow`, `usesRemote`. Při testování `isReady: false`, pro produkci PATCH `isReady: true`. | Volání tohoto API je zápis do HubSpotu → dělá ho jen uživatel. |
| Hosting | `url` = adresa stránky widgetu, HubSpot ji vkládá do iframu. Demo běží na `https://localhost:9025/` (s varováním certifikátu). | HTTPS pro produkci dokumentace výslovně nepožaduje, ale HubSpot běží na HTTPS → prakticky nutné HTTPS hostování (smíšený obsah). Pro vývoj **https://localhost** se self-signed certifikátem. |
| Lokální test bez nasazení | `localStorage.setItem("LocalSettings:Calling:CallingExtensions", JSON.stringify({ isReady, name, url }))` v konzoli HubSpot záložky přepíše nastavení; demo widget jde načíst přes `LocalSettings:Calling:installDemoWidget = "local"`. | Zda override funguje i bez nainstalované aplikace pro **vlastní** widget, není jasné (dokumentace to pro demo naznačuje). Neověřeno. |
| Účet / tarif / seat | Settings API uvádí tier **FREE** pro všechny huby; FAQ: „all users can install the app“, instalovat/odinstalovat smí jen uživatel s oprávněním. | Seat (Sales/Service) pro použití třetí strany v *Call* tlačítku dokumentace neuvádí → ověřit v konkrétním portálu. |
| Autentizace uživatele | „The calling app should handle authentication.“ | Widget žádný login nemá; „přihlášen“ = widget zapnutý v tomto prohlížeči. |

## 2. Co widget umí a co ne

SDK `@hubspot/calling-extensions-sdk` komunikuje s HubSpotem jen přes `postMessage` mezi stránkou HubSpotu a iframem widgetu.

**Umí (SDK):**
- `onDialNumber` – uživatel v HubSpotu klikne *Call* (nebo volá z tasku): `phoneNumber`, `countryCode`, `portalId`, `objectId`, `objectType` (`CONTACT`/`COMPANY`), `calleeInfo.calleeObjectTypeId`, `origin` (`CLICK_TO_DIAL`/`TASK`), `startTimestamp`…
- hlášení stavu zpět: `initialized`, `outgoingCall` (volitelně `createEngagement` = HubSpot založí Call engagement), `callAnswered`, `callEnded` (`callEndStatus`: COMPLETED, FAILED, CANCELED, BUSY, NO_ANSWER, REJECTED, MISSED; vyžaduje `engagementId`), `callCompleted` (volitelně `engagementProperties`), `sendError`, `resizeWidget`, příchozí hovory (`incomingCall`, vyžaduje `userLoggedIn` + `userAvailable`).

**Neumí / omezení:**
- Widget je webová stránka v iframu – **nemá žádný kanál do lokální Sefirah kromě otevření `sefirah:` odkazu**. Sefirah nemá localhost listener (záměrně). Widget tedy **neví**, zda Sefirah požadavek přijala, zda telefon vytáčí, zda se hovor spojil ani kdy skončil.
- Otevření vlastního protokolu z cross-origin iframu vyžaduje gesto uživatele v iframu; zda to HubSpot iframe (atributy `sandbox`/`allow`) dovolí, je **neověřené**. Proto widget po `onDialNumber` jen ukáže číslo a tlačítko **Volat přes Sefirah**; vytáčí se až po kliknutí uživatele. To je i bezpečnější (DialRequest je nedůvěryhodný vstup; ROADMAP doporučuje předvyplnit a vyžadovat akci).
- **Bezpečnostní nález v SDK 0.9.7:** první zprávu `SYNC` přijme z libovolného originu a podle jejího `hostUrl` nastaví, odkud bude přijímat další zprávy (`IFrameManager.onMessage`). Cizí stránka, která si widget vloží do iframu, by mu tak mohla posílat falešné `onDialNumber`. Widget proto sám ověřuje: `hostUrl` ze SYNC i origin rodičovského rámce (`location.ancestorOrigins[0]`, záložně `document.referrer`) musí být přesně `https://app.hubspot.com` nebo `https://app-eu1.hubspot.com` a musí se shodovat; jinak stav **blocked**, nic se nenabízí. Hlavička `frame-ancestors` by byla lepší, ale u statického hostingu ji nastavuje server (meta tag ji neumí) – nastavte ji při hostování, pokud to hosting dovolí.
- Jiné HubSpot hosty (např. `app-na2`, `app-ap1`) nejsou povolené – stejně jako v `dialrequest.js` a `DialRequestParser.cs`; přidat jen všude najednou.

### Mapování životního cyklu (jen co Sefirah ví)

| Co je známo | Zpráva HubSpotu | Proč |
|---|---|---|
| Uživatel klikl na odkaz (`handed-off`) – **jediný stav, který widget dnes zná** | žádná | Otevření URI nedokazuje přijetí ani vytočení. Widget napíše „Stav hovoru widget nezná“. |
| `Submitted` (DialResult: předáno transportu telefonu) | `outgoingCall({ externalCallId, toNumber, callStartTime, createEngagement: false, dialingContext })` | Hovor se začal vytáčet. `createEngagement: false`, protože záznam hovoru v HubSpotu vlastní F10 (jediný vlastník zápisu, žádný duplikát). |
| `Answered` / `Connected` | žádná (`callAnswered` se nikdy neposílá) | Sefirah zvednutí spolehlivě nepozná. |
| `Ended` po ohlášeném startu | `callCompleted({ externalCallId, hideWidget: false })` | `callEnded` vynechán: chybí `engagementId` a spolehlivý `callEndStatus`. Bez `engagementProperties` – výsledek hovoru zadává člověk v F10. |
| `RejectedInput`, `AwaitingDevice`, `Failed`, `Cancelled`, `Expired`, neznámé | žádná | Hovor nevznikl. |

Stavy `Submitted`/`Ended` jsou připravené jen v čisté funkci `lifecycleMessages` a v testech; v běžícím widgetu nenastanou, dokud neexistuje kanál Sefirah → widget (mimo rozsah F13).

## 3. Implementace

```
extension/hubspot-calling/
  index.html          statická stránka (CSP: žádná síť, jen vlastní skripty)
  widget.js           DOM + SDK (ES modul), jen vykresluje a předává klik
  widget.css
  hubspot-calling.js  čistá logika (UMD), testovaná v node
  vendor/calling-extensions-sdk@0.9.7/main.esm.js + LICENSE
extension/tests/hubspot-calling.test.js
```

Proč ve složce `extension/`: widget znovu používá `extension/src/dialrequest.js` (stejná validace, platnost 120 s, náhodné `id` jako replay klíč, allowlist návratové URL) a stejný test runner/CI krok `npm test`. **Žádná druhá cesta vytáčení:** výstupem je vždy `sefirah:dial?v=1&…&src=hubspot`, které Sefirah znovu validuje (`DialRequestParser`, `ExternalDialDispatch`, `RecentDialRequests`). Návratová URL se skládá z ověřeného HubSpot originu a identity: `https://<host>/contacts/<portalId>/record/<0-1|0-2>/<objectId>`; jméno se neposílá (stejně jako rozšíření). Typ i ID záznamu se berou vždy z jednoho zdroje (`objectType`+`objectId`, nebo `calleeInfo.calleeObjectTypeId`+`calleeId`); když si pole v payloadu odporují, identita se zahodí. Pokud identita neprojde pravidly, posílá se jen číslo.

- **Vypnuto ve výchozím stavu:** widget má vlastní přepínač (`localStorage` klíč `sefirah.hubspotCalling.enabled` = `"1"`, jinak vypnuto; nedostupné úložiště = vypnuto). Vypnutý widget hlásí HubSpotu `initialized({ isLoggedIn: false })` a dial události ignoruje. Na straně Sefirah se dál uplatní existující přepínač **Nastavení → General → Volání z CRM (sefirah:dial)** (výchozí vypnuto); nové nastavení v Sefirah není potřeba, `src/` se neměnil.
- **Duplicity:** stejná událost (`portalId|objectId|phoneNumber|startTimestamp`) se do 120 s nezpracuje znovu; bez `startTimestamp` do 5 s. Jeden požadavek lze předat jen jednou (druhý klik nic neudělá) a Sefirah navíc odmítne opakované `id`. Po vypršení platnosti (120 s od `onDialNumber`) widget odkaz skryje a napíše „Požadavek vypršel, klikněte znovu na Volat v HubSpotu“ místo hlášení o předání.
- **Neplatné číslo** (USSD, přípona, `(0)`, Unicode číslice, < 3 číslice…) → `sendError` do HubSpotu a viditelná hláška, žádné URI.
- **SDK:** `@hubspot/calling-extensions-sdk@0.9.7` (npm, publikováno 2025-10-03, licence MIT, bez závislostí). Vendorovaný soubor je `dist/main.esm.js` beze změn; integrita tarballu ověřena proti registry (`sha512-BTiqr7cwYComs5cMI1bnOnVvSxIdZmSlPqhqNxUCXPwK+xYhxX1GqWv3OTfo92mXJUY767VuHdGlxf31X4q7nw==`), sha256 souboru `2d37d7314a2b53f6aa849928490dabdd4db9705d41b555baf53c68ce7da2b83c` hlídá test. `vendor/.gitattributes` (`-text`) brání změně konců řádků.

Testy: `cd extension; npm test` (15 testů F13: URI shodné s rozšířením, 0-1/0-2, neplatná čísla, duplicity, výchozí vypnuto, allowlist originu, události před `onReady`, mapování životního cyklu, integrita SDK).

## 4. Srovnání s F06 a doporučení

| | F06/F07: rozšíření Chrome + `tel:` | F13: HubSpot calling widget |
|---|---|---|
| Spuštění hovoru | tlačítko „Volat přes Sefirah“ vedle `tel:` odkazu na stránce záznamu | nativní HubSpot *Call* (záznam i task queue) → ve widgetu ještě klik „Volat přes Sefirah“ (2 kliky) |
| Co je potřeba | načíst rozbalené rozšíření (MDM/IT schválení neověřeno) | developer účet, registrovaná aplikace (dnes přes projekty/CLI), calling settings, HTTPS hosting, instalace do portálu uživatelem s oprávněním |
| Kontext | identita z URL stránky (neověřená) | `portalId`, `objectId`, typ přímo od HubSpotu (spolehlivější), `origin` TASK |
| Stav hovoru v HubSpotu | žádný | dnes také žádný (chybí kanál Sefirah → widget); pouze připravené mapování |
| Zápis hovoru | F10 (potvrzený, jediný vlastník) | totéž – widget engagement nezakládá |
| Riziko | křehké selektory DOM | iframe/custom protocol neověřen, slabé ověření originu v SDK (ošetřeno ve widgetu), závislost na platformě aplikací HubSpotu |

**Doporučení:** dnes F13 nepřináší proti F06 nic, co by vyvážilo registraci aplikace, hosting a další klik – stav hovoru stejně nezná a zápis hovoru už řeší F10. Přínos by měl až ve chvíli, kdy (1) se volá převážně z HubSpot *Call*/task queue, kde rozšíření nemá `tel:` odkaz, nebo (2) Sefirah dostane bezpečný kanál k widgetu, aby mohl hlásit `Submitted`/`Ended` a HubSpot by ukazoval probíhající hovor. Do té doby: F06 + F10, widget ponechat na větvi jako spike. Pokud se ho rozhodnete vyzkoušet, nejdřív lokálně (část 5) v sandbox/testovacím portálu.

## 5. Postup pro uživatele (ruční kroky, nic z toho agent neprovedl)

### A. Lokální vyzkoušení (bez nasazení; neověřeno, že HubSpot override funguje bez aplikace)

1. Vytvořit lokální HTTPS certifikát pro `localhost` (např. `mkcert localhost`) a spustit statický HTTPS server se **složkou `extension/` jako kořenem** (widget načítá `../src/dialrequest.js`), např. na portu 9025. ES moduly nefungují z `file://`.
2. V Chrome otevřít `https://localhost:9025/hubspot-calling/` a potvrdit certifikát. Mimo HubSpot widget napíše „Otevřeno mimo HubSpot“ – správně.
3. V Sefirah zapnout **Nastavení → General → Volání z CRM (sefirah:dial)**.
4. Otevřít testovací HubSpot portál → kontakt; v konzoli vývojářských nástrojů této záložky:
   ```js
   localStorage.setItem("LocalSettings:Calling:CallingExtensions",
     JSON.stringify({ name: "Sefirah (test)", url: "https://localhost:9025/hubspot-calling/", isReady: true }));
   ```
   a stránku obnovit. (Alternativa z dokumentace pro demo: `LocalSettings:Calling:installDemoWidget` = `"local"`, ta ale míří na demo aplikaci.)
5. Kliknout *Call* → v *Call from* vybrat „Sefirah (test)“. Ve widgetu zaškrtnout **Volání přes Sefirah v tomto prohlížeči zapnuto** (widget se obnoví).
6. Kliknout *Call* u kontaktu → widget ukáže číslo a **Volat přes Sefirah** → klik → Chrome se zeptá na otevření Sefirah → v Sefirah se předvyplní dialer s kontextem „Podle odkazu (neověřeno): HubSpot“.
7. Zapsat, co funguje: zda HubSpot widget načte, zda iframe dovolí otevřít `sefirah:` (bod ze sekce 2), co vrací `hostUrl`/`ancestorOrigins`. Po testu override smazat: `localStorage.removeItem("LocalSettings:Calling:CallingExtensions")`.

### B. Trvalé nasazení (jen pokud se rozhodne pro F13)

1. HubSpot developer účet → vytvořit aplikaci (developer platforma / HubSpot CLI projekt; ověřit, jak se u ní konfiguruje calling extension) se scopes *contacts* a *timeline*.
2. Hostovat obsah `extension/` na HTTPS (statický hosting; ideálně s hlavičkou `Content-Security-Policy: frame-ancestors https://app.hubspot.com https://app-eu1.hubspot.com`).
3. Nastavit calling settings (developer API klíč, `appId`):
   `POST https://api.hubapi.com/crm/extensions/calling/2026-09/{appId}/settings?hapikey=…` s `{"name":"Sefirah","url":"https://<host>/hubspot-calling/","width":400,"height":600,"isReady":false,"supportsCustomObjects":false}`; po otestování `PATCH {"isReady":true}`.
4. Nainstalovat aplikaci do portálu (install URL; uživatel s oprávněním). Marketplace listing není potřeba pro interní použití.
5. Každý obchodník: v *Call from* zvolit Sefirah, ve widgetu zapnout přepínač, v Sefirah zapnout *Volání z CRM*.

## 6. Otevřené body

- Funkčnost v reálném HubSpot iframu (načtení, `SYNC`/`hostUrl`, `ancestorOrigins`, sandbox a otevření vlastního protokolu, `usesCallingWindow`).
- Konfigurace calling extension u aplikací na nové developer platformě (legacy public app už nejde založit).
- Seat/oprávnění v konkrétním portálu.
- Kanál Sefirah → widget pro skutečný stav hovoru (návrh mimo F13; bez něj HubSpot stav hovoru nedostává).
