# Kontext z Lusha a Apollo bez placeného lookupu (F14)

Stav: implementace na větvi `feat/lusha-apollo-context`. **Ve výchozím stavu vypnuto.** Nic nebylo ověřeno na skutečných stránkách `app.apollo.io` ani `dashboard.lusha.com`; **všechny DOM selektory jsou předpoklady**, dokud je někdo neověří na živé stránce (viz kap. 6). Testy používají jen syntetické HTML fixtures s vymyšlenými osobami a čísly `+420 000 000 xxx`.

## 1. Co to dělá

Když má obchodník v Chrome otevřenou stránku Apollo nebo Lusha dashboardu, rozšíření Sefirah:

- najde telefonní čísla, která jsou **na stránce už odkrytá**, a vedle každého přidá tlačítko **Volat přes Sefirah** (stejně jako u HubSpotu);
- ze **stejného záznamu** (karta, dialog nebo řádek seznamu) přečte viditelné jméno, pozici a firmu;
- vpravo dole ukáže stav, např. `Sefirah · Apollo: 2 čísla ze stránky (neověřeno)` nebo `Sefirah · Lusha: nedostupné`;
- v tooltipu tlačítka ukáže kontext, např. `Lusha (ze stránky, neověřeno): Jana Testová · Obchodní ředitelka · Ukázka s.r.o.`; chybějící údaj je „jméno/pozice/firma nedostupná“.

Po kliknutí jde do Sefirah stávající DialRequest v1: `src=apollo|lusha`, číslo a jméno (jen pokud projde pravidly `name`: max. 80 znaků, bez řídicích a bidi znaků; jinak se pošle jen číslo). V dialeru se zobrazí `Podle odkazu (neověřeno): Lusha (stránka) · Jana Testová`.

**Pozice a firma do Sefirah nejdou**: DialRequest v1 pro ně nemá pole a tento úkol schéma nerozšiřuje (zobrazují se jen v rozšíření). Rozšíření schématu (např. `org`) je samostatné rozhodnutí: starší Sefirah by neznámý parametr odmítl.

## 2. Co to nikdy nedělá

- Neklikne na nic (žádné `click()`, `dispatchEvent`, `submit`), neodkrývá čísla, nespotřebuje kredit.
- Nevolá Lusha ani Apollo API a nedělá žádné síťové požadavky (rozšíření nemá žádný `fetch`).
- Nedomýšlí: údaj mimo stejný záznam se nepoužije; maskované (`*`, `•`, `xxx`), rozmazané (třída obsahující `blur`/`mask`/`locked` na prvku nebo libovolném předkovi, inline/computed `filter: blur` na prvku nebo **libovolném** předkovi až ke kořeni dokumentu, i přes hranici otevřeného shadow rootu), skryté (`hidden`, `aria-hidden`, `display:none`, `visibility:hidden`, `opacity:0` přes `checkVisibility`, nulová velikost bez `getClientRects`, průhledná barva textu) a částečné (< 8 číslic) číslo se ignoruje; číslo uvnitř tlačítka (např. „Zobrazit číslo (1 kredit)“) se ignoruje. Mez: jiné způsoby maskování (překrytí jiným prvkem, `clip-path`, obrázek místo textu, falešné číslice bez blur) detekce nepozná — viz kap. 6.
- Tooltip tlačítka se při každém novém skenu aktualizuje (SPA seznamy znovu používají DOM uzly). Při kliknutí se stránka znovu přečte; pokud prvek teď ukazuje jiné číslo nebo jinou osobu než tooltip, **nic se nepošle** a tooltip se jen obnoví.
- Nečte e-maily ani jiné pole než jméno, pozici, firmu a telefon.
- Neposílá CRM identitu ani návratový odkaz: pro `apollo`/`lusha` je parser odmítne (`BadCrmIdentity`, `BadReturnUrl`), stejně tak background rozšíření.

## 3. Zapnutí a oprávnění

1. `chrome://extensions` → Sefirah → **Podrobnosti → Možnosti rozšíření** (stránka `src/options.html`).
2. Zaškrtnout **Kontext z Lusha / Apollo (F14, neověřené)** → Chrome se zeptá na přístup k `https://app.apollo.io/*` a `https://dashboard.lusha.com/*`.
3. Background (`src/background.js`) pak dynamicky zaregistruje content scripty jen pro tyto dva hosty (`chrome.scripting.registerContentScripts`). Vypnutí přepínače je odregistruje a oprávnění odebere.

Oprávnění v `manifest.json`:

| Pole | Hodnota | Proč |
|---|---|---|
| `host_permissions` | beze změny: HubSpot ×2 (Compass od 0.2.1 vyřazen, viz [compass-direct.md](compass-direct.md)) | stávající funkce |
| `optional_host_permissions` | `https://app.apollo.io/*`, `https://dashboard.lusha.com/*` | F14 jen po zapnutí uživatelem |
| `permissions` | `storage`, `scripting` | uložení přepínače; registrace content scriptů za běhu |

Žádné `<all_urls>`, žádný `linkedin.com`, žádné API hosty. Zprávu `src=apollo|lusha` background přijme jen při zapnutém přepínači **a** uděleném oprávnění, jen z HTTPS záložky odpovídajícího hostu a jen bez CRM identity/`ret`.

Na straně Sefirah se nic nového nezapíná: `sefirah:dial` je dál za stávajícím přepínačem **Nastavení → General → Volání z CRM (sefirah:dial)** (výchozí vypnuto).

## 4. Lusha rozšíření na LinkedInu — nedostupné

**Předpoklad (neověřeno na skutečném panelu):** panel rozšíření Lusha na LinkedInu je dokument jiného rozšíření (rámec `chrome-extension://…`), do kterého content script jiného rozšíření nevidí (cross-origin). Rozšíření ale může své UI vložit i přímo do DOM stránky nebo do otevřeného shadow rootu; to nikdo nezkontroloval. Závěr platí v obou případech: tento případ **není podporován**, pro `linkedin.com` se nežádá žádné oprávnění a panel se bere jako nedostupný. Na stránkách, kde je panel Lusha/Apollo v nepřístupném iframu a na stránce samotné žádné odkryté číslo není, adaptér vrátí `{status: 'unavailable', reason: 'iframe'}` a ukáže `nedostupné`. Stejně tak bez odkrytého čísla (`reason: 'not-found'`). Pokud by iframe byl stejného původu (`contentDocument` dostupný), čte se stejnými pravidly.

## 5. Sefirah strana (změna schématu)

- `DialSource` + `Apollo`, `Lusha`; parser přijímá `src=apollo|lusha` (`DialRequestParser.cs`).
- Return-URL allowlist se **nemění**: pro Apollo/Lusha není `ret` potřeba (návrat do záložky dělá prohlížeč sám a Sefirah by jinak musela otevírat stránky třetí strany), takže `IsAllowedReturnUrl` pro ně vrací vždy `false`.
- `ContactContextStore`: štítek `Apollo (stránka)` / `Lusha (stránka)` za stávajícím `Podle odkazu (neověřeno):`.
- `DialContextAdapter.ToGoogleContact` je **nemapuje** (uložení do Google Contacts se z F14 nenabídne). Pokud bude chtěné, je to samostatná změna (`GooglePeopleContactsService` zdroje `lusha`/`apollo` už zná).

## 6. Předpoklady k ověření na živých stránkách

Selektory (v `extension/src/adapters/apollo.js` a `lusha.js`) jsou **odhad**, ne kopie skutečného DOM:

| | Apollo | Lusha |
|---|---|---|
| záznam | `[data-testid="person-profile"]`, `[role="dialog"]`, `[role="row"]` | `[data-testid="contact-card"]`, `[role="dialog"]`, `[role="row"]` |
| jméno | `[data-testid="person-name"]`, `h1` | `[data-testid="contact-name"]`, `h1` |
| pozice | `[data-testid="person-title"]` | `[data-testid="contact-job-title"]` |
| firma | `[data-testid="person-company"]`, `a[href*="#/organizations/"]` | `[data-testid="contact-company-name"]` |
| telefon | `a[href^="tel:" i]`, `[data-testid="phone-number"]` | `a[href^="tel:" i]`, `[data-testid="contact-phone"]` |
| panel iframe | `iframe[src*="apollo.io"]`, `iframe[src^="chrome-extension:"]` | `iframe[src*="lusha.com"]`, `iframe[src^="chrome-extension:"]` |

Neověřeno: tyto selektory; zda Apollo/Lusha vůbec drží odkryté číslo jako text v DOM (a ne např. v canvasu/obrázku); jak maskují neodkrytá čísla (rozmazaný falešný text jiným způsobem než výše by se mohl přečíst — proto ověřit před zapnutím u týmu; computed-style kontroly z kap. 2 běží jen v prohlížeči, testy je ověřují na podvržené `getComputedStyle`); zda panel rozšíření Lusha na LinkedInu je opravdu nečitelný `chrome-extension://` rámec (kap. 4); chování `chrome.scripting` v MDM/Chrome Enterprise; zda licenční podmínky Lusha/Apollo dovolují číst zobrazená data rozšířením. Dokud selektory nesedí, adaptér nenajde nic a ukáže `nedostupné` — nic si nedomýšlí.

Postup ověření: na živé stránce otevřít DevTools, porovnat selektory, upravit `SITE` v adaptéru, přidat **syntetickou** fixture se stejnou strukturou (bez skutečných osob) a test.

## 7. Testy

`cd extension; npm test` — `tests/pagecontext.test.js` (fixtures `tests/fixtures/*.html`, mini DOM bez závislostí `tests/helpers/minidom.js`): extrakce, maskovaná/rozmazaná/částečná čísla, chybějící pole, nepřístupný iframe, žádné kliknutí/události/změny DOM při skenu, statická kontrola zdrojů (žádné `click(`, `fetch(`, API hosty), kontext vždy `verified: false`, blur/skrytí na vzdáleném předkovi a průhledný text (podvržené `getComputedStyle`/`checkVisibility`), tooltip vs. klik po znovupoužití uzlu (`dialMessageIfShown`), background brána `uriFromMessage` (vypnuto = odmítnuto), manifest (jen volitelné hosty). `tests/background.test.js` načte `src/background.js` s podvrženým objektem `chrome` (bez prohlížeče): přepínač vypnutý, zapnutý bez oprávnění, zapnutý s oprávněním (registrace scriptů a přijetí zprávy), odebrání oprávnění odregistruje scripty. C#: `tests/Sefirah.LogicChecks/DialContextChecks.cs` (`src=apollo|lusha`, odmítnutí identity a `ret`, štítky) a `IntegrationReviewChecks.cs` (bez Google mapování). Content script (`content.js`) a Options stránka jsou ověřené jen syntakticky, ne v prohlížeči.
