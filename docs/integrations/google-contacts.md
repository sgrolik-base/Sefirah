# Google Contacts (F12) — uložení klienta po hovoru

Stav: implementováno za fake HTTP vrstvou a otestováno logickými kontrolami. **Proti skutečnému Google API ani na skutečném účtu neověřeno.** Funkce je ve výchozím stavu vypnutá.

## Co funkce dělá

1. Hovor z CRM (HubSpot/Compass/Lusha/Apollo) nese kontext: číslo, jméno, firma, zdroj, případně CRM identitu (systém + portal + typ + ID objektu). Kontext předává integrace F08 voláním `CallsPageViewModel.SetDialContactContext(...)` **až po** `PrepareExternalDial` — každé nové vytáčení (ruční i externí) předchozí kontext maže, takže se nikdy neuloží předchozí osoba.
2. Na obrazovce hovorů se pak ukáže tlačítko **Uložit do Google Contacts** (jen když je funkce zapnutá, účet připojený a kontext existuje; viditelnost se přepočítá po změně nastavení/připojení). Ručně napsané číslo kontext nemá, takže se neukládá. Zprávy akce mají vlastní řádek, stav hovoru (`DialStatus`) nepřepisují.
3. Služba připraví **koncept** (`ContactDraft`) a ukáže **všechna pole, která zapíše**, každé zvlášť (popisek + hodnota): jméno, firma/organizace, číslo v E.164, skupina, zdroj, odkaz na zdroj, CRM záznam a upozornění na interní pole `Sefirah draft`. Bez kliknutí na **Uložit** se nic nezapíše.
   - Jméno, firma, zdroj a části CRM identity jsou nedůvěryhodná data: s řídicími znaky (CR/LF…), bidi/format znaky nebo delší než 100 (jméno, firma) / 64 (zdroj, CRM části) znaků → `InvalidContext`, nic se nezapíše.
   - Číslo musí mít výslovnou mezinárodní předvolbu (`+` nebo `00`) a projít `IsPossibleNumber`; národní formát se neodhaduje podle regionu Windows → `InvalidNumber`.
4. Po uložení lze akci **Vrátit zpět**. Smazat jde jen kontakt, který vytvořila tato aplikace (místní seznam `resourceName`), cizí kontakt nikdy.

## Dohodnutý design (zachován)

Zdroj: `Claude Done Work\Automatizace a Nastroje\2026-11-10 Sefirah Dialer Paste\SPEC-Sefirah-auto-contacts.md`.

- Skupina kontaktů **`base.com klienti`** (vytvoří se při prvním potvrzeném uložení, pokud chybí).
- Zobrazované jméno **`Jméno (Firma)`**, bez firmy jen `Jméno`. Firma také v poli Organization.
- Zdroj do `userDefined`: `Source`, `Source URL` (jen https, bez user info, query a fragmentu — mohou nést tokeny; max 300 znaků), `Sefirah CRM` (`hubspot:portal/typ/id`), `Sefirah draft` (ID konceptu pro dohledání).
- Nezakládat kontakt z ručně vloženého čísla bez kontextu.

Odchylka od spec v1: ta navrhovala automatické uložení s možností Undo. Tato implementace vyžaduje explicitní potvrzení konceptu (bezpečnostní pravidlo vývojového cyklu: zápis kontaktu = konkrétní návrh + potvrzení).

## Deduplikace

- Identita = ověřené E.164 číslo + CRM identita, pokud je známá. Místní evidence má navíc klíč **jen podle čísla**: stejné číslo z jiného zdroje, jiného CRM záznamu nebo bez CRM identity → „už uloženo touto aplikací“, nikdy druhý POST (ani během zpoždění indexu vyhledávání).
- Nejdřív místní seznam vytvořených kontaktů (nesolený SHA-256 klíč). **Jde jen o pseudonymizaci**: číselný prostor telefonních čísel je malý a hash lze hrubou silou zvrátit, soubor evidence proto ber jako osobní údaje. Pak `people:searchContacts` (s povinným prázdným warm-up dotazem) a porovnání normalizovaných čísel kandidátů.
- 1 shoda → nic se nezapíše, ukáže se existující kontakt. Více shod → uživatel vybere; nic se neslučuje ani nezapisuje. Shoda CRM identity zúží výběr na jeden kontakt.
- Opakované vytočení / dvojí klik → „už uloženo touto aplikací“, druhý kontakt nevznikne.

## Chyby a opakování

| Situace | Chování |
|---|---|
| Vypršený access token | jeden refresh přes refresh token; při `invalid_grant` se uložený token smaže a je nutné znovu **Připojit** (nikdy automaticky). |
| 401 na zápisu | jeden refresh a jedno opakování (401 = požadavek nezpracován). Selže-li ten refresh (5xx/timeout tokenového endpointu), výsledek je **Failed**, nic nezůstane Pending. |
| Token nelze získat před zápisem | access token se získává **před** založením Pending záznamu; selhání = Failed, nic nebylo odesláno. |
| 429 | žádné automatické opakování, nic se neeviduje jako rozpracované. |
| Timeout / síť / 5xx po odeslání | výsledek **nejistý**: záznam zůstane „Pending“, další pokus nejdřív dohledá kontakt podle `Sefirah draft` markeru a **znovu neodešle POST**. Když se nic nenajde, uživatel po kontrole Google Contacts může výslovně povolit nový pokus — uvolní se jen záznam právě zobrazeného čísla (`PendingKey` výsledku), funguje i po restartu aplikace. |
| Místní evidence nečitelná/nezapisovatelná | Unavailable / Failed (`LEDGER`); bez evidence se nikdy nezakládá. Poškozený `google-contacts-ledger.json` se nečte jako prázdný ani nepřepisuje: zůstane na místě, vedle vznikne kopie `.<UTC čas>.bad` (`JsonContactLedgerFile`). Obnova: zkontrolovat skupinu `base.com klienti` v Google Contacts, pak soubor ručně opravit nebo odstranit. |

Tokeny ani telefonní čísla se nelogují. Refresh token a volitelný client secret jsou ve Windows Credential Locker (`PasswordVault`, resource `Sefirah.GoogleContacts`). Access token jen v paměti. Na desktop (Linux/macOS) buildu bezpečné úložiště není, funkce je tam nedostupná.

## Nastavení OAuth klienta (Google Cloud / Workspace)

1. V Google Cloud Console vytvořit nebo vybrat **vlastní projekt** (u Workspace účtu ideálně v organizaci base.com).
2. **APIs & Services → Library → People API → Enable.**
3. **OAuth consent screen**: typ *Internal* (pokud projekt patří do Workspace organizace), jinak *External* v režimu Testing s vlastním účtem jako testerem. Scope `https://www.googleapis.com/auth/contacts`.
4. **Credentials → Create credentials → OAuth client ID → Application type: Desktop app.** Redirect URI se nezadává; aplikace používá loopback `http://127.0.0.1:<náhodný port>/` (RFC 8252) a PKCE S256.
5. V Sefirah: **Nastavení → General → Google účet (OAuth)**: vložit *Client ID*, případně *Client secret* (Google ho u Desktop klienta vydává; podle dokumentace jde o nedůvěrný údaj, aplikace ho přesto ukládá jen do Credential Locker). Client secret se uloží až kliknutím na **Připojit** (ne při psaní); změna Client ID uložený secret smaže. Kliknout **Připojit**, dokončit souhlas v prohlížeči. Pak zapnout **Ukládat klienty do Google Contacts**.
6. **Odpojit** smaže uložený refresh token i client secret z Credential Locker a jednou (bez opakování) požádá Google o zneplatnění refresh tokenu (`https://oauth2.googleapis.com/revoke`). Když to selže, souhlas lze odvolat ručně v https://myaccount.google.com/permissions.

Pokud Workspace administrátor blokuje neověřené aplikace třetích stran, přihlášení skončí chybou. Politiku neobcházet, požádat admina o povolení konkrétního Client ID.

## Co je neověřené

- Skutečný OAuth souhlas na base.com Workspace účtu, potřeba client secretu u Desktop klienta s PKCE, chování admin politiky.
- Že `people:searchContacts` najde kontakt podle E.164 čísla (dotaz je prefixový; formát uložených čísel se může lišit) a jak rychle se nový kontakt objeví ve vyhledávání (index je zpožděný, proto místní evidence).
- Jak Google rozdělí `unstructuredName` „Jméno (Firma)“ na given/family name a jak se to zobrazí v telefonu.
- Synchronizace kontaktu do Androidu a zpět do Sefirah.
- Spuštění loopback listeneru v nainstalovaném (sideload) balíčku a otevření prohlížeče přes `Launcher.LaunchUriAsync`.
- Napojení na kontext z F08 je zapojené přes `DialContextAdapter.ToGoogleContact` (viz `docs/integrations/README.md`). DialRequest v1 nenese firmu a rozšíření neposílá jméno, takže z rozšíření se uložení nenabídne; ověřit s odkazem obsahujícím `name`.
- Revokace tokenu při Odpojit proti skutečnému Google endpointu (ověřeno jen proti fake HTTP).

## Testy

`dotnet run --project tests/Sefirah.LogicChecks` — kontroly `google: *` v `tests/Sefirah.LogicChecks/GoogleContactsChecks.cs` (fake HTTP, fake credential store, syntetická čísla +420 000 000 xxx): vypnuto ve výchozím stavu, ruční číslo bez kontextu, formát konceptu, jedna/více shod, CRM identita, expirovaný token (refresh OK / refresh fail → reconnect), 401/429/timeout bez duplicitního vytvoření, opakovaný dial, undo vlastního vs cizího kontaktu, PKCE (RFC 7636 vektor), state mismatch, disconnect.

## Rollback

Funkci vypnout přepínačem a kliknout **Odpojit**. Kód: revert commitu větve `feat/google-contacts`. Kontakty vytvořené aplikací zůstávají v Google Contacts ve skupině `base.com klienti` (lze je smazat hromadně přes skupinu); místní evidence je v `LocalState\google-contacts-ledger.json`.
