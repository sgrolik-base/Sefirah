# Volání z HubSpotu a Compassu přes Sefirah (F06, F07, F08 + poznámka F14)

Stav: implementace na větvi `feat/crm-dial-context`. Nic z níže uvedeného nebylo ověřeno na živém HubSpot portálu, v Compassu ani se skutečným telefonem. Automatické kontroly používají jen syntetická čísla (`+420 000 000 xxx`).

## 1. Dnes, bez rozšíření: obyčejný `tel:` odkaz

Sefirah je registrovaná jako obsluha `tel:` (mod 0002). Postup:

1. Windows → Nastavení → Aplikace → Výchozí aplikace → Sefirah → přiřadit **TEL** (ručně, uživatelem; nic se nemění automaticky).
2. V HubSpotu u telefonu kontaktu použít externí ikonu volání / odkaz `tel:` (pokud ji portál nabízí). Standardní tlačítko „Call“ HubSpotu otevírá vlastní calling widget a `tel:` předat **nemusí**.
3. V Compassu kliknout na telefon v kartě klienta. Zda je to `tel:` odkaz, je **neověřené** (příručka uvádí „telefon jako odkaz + Kopírovat“).
4. Prohlížeč se zeptá, zda otevřít Sefirah. Sefirah předvyplní dialer; podle volby *Dial phone links immediately* buď počká na potvrzení, nebo číslo předá telefonu (stav „Submitted“ = předáno telefonu, **ne** spojeno).

Omezení: `tel:` nenese kontakt, CRM záznam ani návratový odkaz. Sefirah pak ukáže jen číslo.

## 2. DialRequest v1 (`sefirah:dial`)

Přenáší číslo + kontext přes existující protokolovou aktivaci `sefirah:`; žádný localhost listener ani bridge.

**Výchozí stav: vypnuto.** Dokud uživatel nezapne Nastavení → General → **Volání z CRM (sefirah:dial)**, každý `sefirah:dial` odkaz se odmítne s viditelnou hláškou v dialeru a nic se nevytáčí ani nepředvyplní. Po zapnutí se okamžité vytočení řídí stávající volbou *Dial phone links immediately*.

```
sefirah:dial?v=1&id=<requestId>&n=<číslo>&src=<hubspot|compass|tel|other|apollo|lusha>&ts=<unix s>&exp=<unix s>
            [&portal=<číslo>&type=<typ>&oid=<číslo>][&name=<jméno>][&ret=<https URL>]
```

Pravidla (vynucuje `src/Sefirah/Utils/DialRequestParser.cs`):

- celé URI max. 2048 znaků; neznámý nebo zdvojený parametr, prázdný pár či `#` = odmítnuto;
- `v` přesně `1`; `id` 8–64 znaků `[A-Za-z0-9_-]`;
- `n` prochází stejnou striktní validací jako `tel:` (jediné percent-dekódování, pouze ASCII číslice, `+` jen na začátku, žádné USSD `*`/`#`, přípony, seznamy ani `(0)`) a `PhoneNumberUtils.IsPhoneNumber`;
- `ts`/`exp`: platnost max. 5 minut, `ts` nejvýše 1 minutu v budoucnosti, `exp <= teď` = **Expired**; expirace se kontroluje znovu při předání do dialeru;
- CRM identita: HubSpot `portal` (číslice) + `type` (`contact|company|deal|0-1|0-2|0-3`) + `oid` (číslice); Compass jen `type=client` + `oid`; `tel`/`other` identitu nesmí mít;
- `name` max. 80 znaků, bez řídicích a bidi znaků;
- `ret` jen `https`, výchozí port, bez user-info, bez query a fragmentu, host podle zdroje: `app.hubspot.com`, `app-eu1.hubspot.com` (HubSpot), `compass.basetools.cz` (Compass), a cesta musí být přesně stránka záznamu ze stejného požadavku (`/contacts/<portal>/record/<type>/<oid>`, starší `/contacts/<portal>/<contact|company|deal>/<oid>`, Compass `/clients/<oid>`); `ret` bez CRM identity = odmítnuto. Před otevřením se pravidlo kontroluje znovu.
- Opakované `id` nevytočí podruhé ani nezmění číslo či zobrazený kontakt: přijatá `id` se do své expirace (max. 5 minut) ukládají v nastavení (`RecentDialRequests`), takže ochrana platí i po restartu aplikace; koordinátor (`ExternalDialCoordinator`) má navíc klíč `dialrequest:<id>`.
- Čekání na připojený telefon nikdy nepřekročí `exp` požadavku (ani limit 60 s od přijetí); pozdě připojený telefon = **Expired**, nic se nevytočí.
- Rozhodnutí o předání (vypnuto / expirováno / už zpracováno / předat) je čistá funkce `ExternalDialDispatch.Decide`, kontroly jsou v `tests/Sefirah.LogicChecks/DialFixChecks.cs`.

**Důležité:** URI může vyvolat libovolná webová stránka. Parametry jsou jen nápověda, nikoli důkaz původu. Proto: žádný stav „trusted“, přísné limity, viditelné odmítnutí neplatného požadavku a chování autodialu stejné jako u `tel:`.

## 3. Kontext v dialeru (F08)

`ContactContextStore` (paměť, max. 20 záznamů, 8 h, nic se neloguje ani neukládá na disk):

- přijatý požadavek → v dialeru se zobrazí např. „Podle odkazu (neověřeno): HubSpot · Jan Novák“ a tlačítko **Otevřít v CRM** (jen s povoleným `ret`); údaje z odkazu nejsou ověřené a tak se i zobrazují;
- ruční zadání nebo změna čísla → uložený kontext se jen **nabídne** v rozbalovacím výběru „Kontakt z dřívějšího odkazu (neověřeno) – vyberte“, i při jediné shodě; nic se nepřiřadí automaticky; **žádná shoda** = jen číslo.

## 4. Rozšíření Chrome (MV3, `extension/`)

Načtení bez instalace z obchodu (jen pokud to firemní politika/MDM dovolí — neověřeno):

1. `chrome://extensions` → zapnout *Režim pro vývojáře* → *Načíst rozbalené* → vybrat složku `extension/`.
2. Na stránce záznamu v HubSpotu se vedle každého `a[href^="tel:"]` objeví tlačítko **Volat přes Sefirah**. V Compassu od verze 0.2.1 ne: tam se volá přímo přes `tel:` odkaz a druhé tlačítko by bylo duplicitní (viz [compass-direct.md](compass-direct.md)).
3. Klik → background worker ověří, že zpráva přišla z povolené CRM záložky, sestaví `sefirah:dial` URI (platnost 120 s, náhodné `id`) a předá ho Windows; Chrome se zeptá na otevření Sefirah.

Oprávnění: `permissions` jen `storage` a `scripting`, a to výhradně pro F14 (uložení přepínače Lusha/Apollo a registrace jeho content scriptů za běhu); `host_permissions` a statické content scripts jen pro dva HubSpot HTTPS hosty (Compass od 0.2.1 vyřazen). Na HubSpotu rozšíření nečte jména, poznámky ani jiná data záznamu – jen `tel:` href a URL stránky (identita z cesty `/contacts/<portal>/record/<typ>/<id>`; Compass `/clients/<id>` zůstává jen v knihovně `dialrequest.js` a adaptéru, staticky se nespouští). Jméno, pozici a firmu čte jen na Apollo/Lusha a jen při zapnutém F14 (viz [lusha-apollo-context.md](lusha-apollo-context.md)). Žádné síťové požadavky ani tokeny.

Tlačítko reaguje jen na skutečný klik uživatele (`event.isTrusted`) a po kliknutí je 5 s neaktivní, takže dvojklik nevytvoří dva požadavky.

Testy: `cd extension; npm test`, nebo z kořene repa `node --test "extension/tests/*.test.js"` (čisté funkce; stejné URI je i fixture v `tests/Sefirah.LogicChecks/DialContextChecks.cs`). Adresářová forma `node --test extension/tests` na Node 24 selže, protože adresář bere jako soubor.

## 5. Co není ověřeno

- skutečné selektory a URL v HubSpot UI (zda telefon je `a[href^="tel:"]`, tvar URL záznamu ve vašem portálu, EU/US host);
- Compass DOM a cesty (`/clients/<id>` je předpoklad), zda telefon je `tel:` odkaz;
- že `chrome.tabs.update` na vlastní schéma spolehlivě vyvolá dotaz prohlížeče bez gesta uživatele;
- registrace `sefirah:` a `tel:` v nainstalovaném balíčku, cold/warm/tray aktivace, skutečný hovor a audio;
- povolení rozšíření v MDM/Chrome Enterprise.

## 6. F14 – Lusha / Apollo

Implementováno na větvi `feat/lusha-apollo-context`, ve výchozím stavu vypnuto: viz [lusha-apollo-context.md](lusha-apollo-context.md). Parser přijímá `src=apollo|lusha` jen s číslem a jménem (bez CRM identity a `ret`).
