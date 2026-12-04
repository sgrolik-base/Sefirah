# Integrace (Task 4 + 5) — rozcestník

Větev `feat/sales-integrations` spojuje čtyři feature větve. Všechny externí integrace jsou **ve výchozím stavu vypnuté**, stojí za rozhraním a v kontrolách běží jen proti fake implementacím se syntetickými čísly (`+420 000 000 xxx`). Proti skutečnému HubSpotu, Compassu ani Google API nic ověřeno nebylo.

| Funkce | Dokument | Větev | Kontroly (`tests/Sefirah.LogicChecks`) |
|---|---|---|---|
| F06–F08: DialRequest v1 přes `sefirah:dial`, kontext kontaktu v dialeru (HubSpot/Compass), pozn. F14 | [hubspot-compass-calling.md](hubspot-compass-calling.md) | `feat/crm-dial-context` | `DialContextChecks.cs`, `DialFixChecks.cs`; rozšíření: `extension/tests/*.test.js` (`node --test`) |
| F12: uložení klienta do Google Contacts (návrh + potvrzení, undo) | [google-contacts.md](google-contacts.md) | `feat/google-contacts` | `GoogleContactsChecks.cs` |
| F09, F15, F05: outbox hovorů, retence exportu, CSV ochrana, CI | [call-outbox.md](call-outbox.md) | `feat/call-outbox-retention-ci` | `CallOutboxChecks.cs`, `RetentionChecks.cs`, `OutboxReviewChecks.cs` |
| F13: HubSpot calling widget (Calling Extensions SDK 0.9.7) → stejný `sefirah:dial`; spike, doporučení nenasazovat | [hubspot-embedded-calling.md](hubspot-embedded-calling.md) | `feat/hubspot-embedded-calling` | rozšíření: `extension/tests/hubspot-calling.test.js` (`node --test`) |
| F10, F11: potvrzený zápis výsledku hovoru do HubSpotu, text pro Compass (pozn. F13) | [hubspot-call-writeback.md](hubspot-call-writeback.md) | `feat/crm-call-writeback` (obsahuje i outbox) | `HubSpotWritebackChecks.cs`, `CompassNoteChecks.cs`, `CrmWritebackReviewChecks.cs` |
| F14: kontext z Lusha/Apollo jen z otevřené stránky, bez placeného lookupu (vypnuto v Možnostech rozšíření) | [lusha-apollo-context.md](lusha-apollo-context.md) | `feat/lusha-apollo-context` | `DialContextChecks.cs`, `IntegrationReviewChecks.cs`; rozšíření: `extension/tests/pagecontext.test.js` |
| Compass: volání přes `tel:` (doporučeno), přímý zápis výsledku přes MCP `log_client_contact` (vypnuto, přihlášení neověřeno) | [compass-direct.md](compass-direct.md) | `feat/compass-writeback` | `CompassWritebackChecks.cs`; `extension/tests/manifest.test.js` |

## Společná pravidla

- Každý zápis do CRM nebo kontaktů se uživateli ukáže jako konkrétní návrh a provede se až po potvrzení.
- Žádné slepé opakování POST: nejistý výsledek se nejdřív dohledá (reconcile).
- Stav „Submitted“ neznamená „Connected“; obchodní výsledek hovoru zadává člověk, neodvozuje se z délky.
- Nastavení všech integrací: **Nastavení → General**.

## Otevřené body po integraci

- **Kontext F08 → F10/F12 je zapojený (review oprava).** Jediné mapování je `Services/Integrations/DialContextAdapter.cs`. F12: po přijetí DialRequestu, po výběru kontextu i při ručním vytočení stejného čísla se do `SetDialContactContext` předá kontext, který dialer právě ukazuje (`ToGoogleContact`); jiné číslo kontext maže. Tlačítko se ukáže jen pro odkaz se jménem a CRM zdrojem — **rozšíření jméno záměrně neposílá** (jen číslo, zdroj, CRM identitu a `ret`), takže z rozšíření se F12 nenabídne; funguje pro odkazy s `name` (např. sestavené CRM workflow). F10: záznam z odkazu (`HubSpotRecordFor`, jen jeden jednoznačný záznam pro číslo, `ContactContextStore.FindByNumber` nemění dialer) se stane kandidátem jen po read-only `GET /crm/v3/objects/{type}/{id}` v nastaveném portálu (`HubSpotContactLookup.GetRecordAsync`); jméno pak bere z HubSpotu, ne z odkazu, a v dialogu je označen „z odkazu (neověřeno)“. Kontroly: `IntegrationReviewChecks.cs`. `CallEvent.CrmContextRef` se dál nenastavuje (není potřeba; asociaci nese potvrzení).
- Ověření proti sandbox portálu HubSpot a testovacímu Google účtu — viz „Otevřené body“ v jednotlivých dokumentech.
