# Happy v C# — kontrolní seznam pro migraci

Podkladem je [obsluha příkazů v Controlu](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Server/Control/ControlService.cs#L112-L239), [definice zpráv](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/TControlSvr.Net/TControl.Protocol/NetCode.cs) a [katalog Rust klienta](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Tools/Happy.Rust/src/catalog.rs). Revize `590d54df36d62dac6861b88d6d06abecfbf8d85f`.

Každý řádek představuje jeden typ požadavku. Poslední sloupec odkazuje na původní klíč formuláře nebo síťovou implementaci. Jde o statické porovnání, stav implementace v C# zatím není hodnocen.

Úrovně od nejvyšší po nejnižší jsou All (1), Control (2), User (3), Service (4), GmLevel1 (5), GmLevel2 (6) a GmLevel3 (7). Uvedená role a vyšší mohou operaci použít. Po přihlášení pouze ke čtení je povolen jen požadavek na přehled služeb. Konečné rozhodnutí náleží serveru.

| Etapa | Funkce | ID | Požadavek | Požadovaná role | Rust |
|---|---|---|---|---|---|
| 1 | Přihlášení operátora | 0x9302 | `CT_OPLOGIN_REQ` | Přihlášení | net.rs |
| 1 | Přihlášení pouze ke čtení | 0x9331 | `CT_STLOGIN_REQ` | Přihlášení | net.rs |
| 1 | Přehled služeb | 0x9307 | `CT_SERVICESTAT_REQ` | GmLevel3 | status |
| 2 | Start a zastavení procesu | 0x9309 | `CT_SERVICECONTROL_REQ` | Service | control |
| 2 | Automatické spouštění | 0x934B | `CT_SERVICEAUTOSTART_REQ` | Service | autostart |
| 2 | Vynulování statistik | 0x934F | `CT_SERVICEDATACLEAR_REQ` | All | clear |
| 2 | Obnovení monitorovacího spojení | 0x9347 | `CT_RECONNECT_REQ` | Service | reconnect |
| 3 | Seznam zákazů chatu | 0x9355 | `CT_CHATBANLIST_REQ` | All | banlist |
| 3 | Zrušení zákazů chatu | 0x9357 | `CT_CHATBANLISTDEL_REQ` | All | bandel |
| 3 | Oznámení | 0x932A | `CT_ANNOUNCEMENT_REQ` | GmLevel1 | announce |
| 3 | Odpojení hráče | 0x932C | `CT_USERKICKOUT_REQ` | GmLevel2 | kick |
| 3 | Teleport postavy | 0x932E | `CT_USERMOVE_REQ` | GmLevel2 | move |
| 3 | Přesun hráčů k cíli | 0x9344 | `CT_USERPOSITION_REQ` | GmLevel2 | position |
| 3 | Vyhledání místa výskytu monster | 0x9337 | `CT_MONSPAWNFIND_REQ` | GmLevel1 | spawn |
| 3 | Akce s monstry | 0x9339 | `CT_MONACTION_REQ` | GmLevel1 | monster |
| 3 | Blokace účtu | 0x933B | `CT_USERPROTECTED_REQ` | GmLevel1 | protect |
| 3 | Zpráva postavě | 0x933D | `CT_CHARMSG_REQ` | GmLevel2 | message |
| 3 | Zákaz chatu | 0x934D | `CT_CHATBAN_REQ` | GmLevel3 | chatban |
| 3 | Vyhledání předmětu | 0x9351 | `CT_ITEMFIND_REQ` | All | itemfind |
| 3 | Změna stavu předmětů | 0x9353 | `CT_ITEMSTATE_REQ` | All | itemstate |
| 3 | Informace o hradu | 0x935A | `CT_CASTLEINFO_REQ` | All | castles |
| 3 | Změna vlastníka hradu | 0x935C | `CT_CASTLEGUILDCHG_REQ` | All | castleguild |
| 3 | Povolení obléhání | 0x935E | `CT_CASTLEENABLE_REQ` | All | siege |
| 4 | Plánovaná zpráva | 0x9374 | `CT_HELPMESSAGE_REQ` | All | help |
| 4 | Konfigurace hry kámen, nůžky, papír | 0x9375 | `CT_RPSGAMEDATA_REQ` | All | rpslist |
| 4 | Úprava konfigurace hry | 0x9377 | `CT_RPSGAMECHANGE_REQ` | All | rps |
| 4 | Turnaje, rozpis, soutěže a hráči | 0x9372 | `CT_TOURNAMENTEVENT_REQ` | All | 8 operací turnaje |
| 4 | Seznam Lucky Eventů | 0x9370 | `CT_EVENTQUARTERLIST_REQ` | All | luckylist |
| 4 | Úprava Lucky Eventů | 0x936E | `CT_EVENTQUARTERUPDATE_REQ` | All | lucky |
| 4 | Odeslání dárku | 0x937E | `CT_CMGIFT_REQ` | All | gift |
| 4 | Katalog dárků | 0x9380 | `CT_CMGIFTLIST_REQ` | All | gifts |
| 4 | Změny katalogu dárků | 0x9382 | `CT_CMGIFTCHARTUPDATE_REQ` | All | giftadd, giftedit, giftdel |
| 4 | Změna eventu | 0x9362 | `CT_EVENTCHANGE_REQ` | GmLevel3 | event |
| 4 | Seznam eventů | 0x9364 | `CT_EVENTLIST_REQ` | User | events |
| 4 | Seznam prodejných předmětů | 0x936C | `CT_CASHITEMLIST_REQ` | User | cashitems |
| 5 | Zahájení přenosu | 0x9322 | `CT_SERVICEUPLOADSTART_REQ` | Control | net.rs |
| 5 | Datový blok | 0x9324 | `CT_SERVICEUPLOAD_REQ` | Control | net.rs |
| 5 | Dokončení nebo zrušení přenosu | 0x9326 | `CT_SERVICEUPLOADEND_REQ` | Control | net.rs |
| 5 | Registrace metadat patche | 0x9328 | `CT_UPDATEPATCH_REQ` | Control | patch |
| 5 | Seznam předběžných verzí | 0x9378 | `CT_PREVERSIONTABLE_REQ` | Control | preversions |
| 5 | Změny předběžných verzí | 0x937A | `CT_PREVERSIONUPDATE_REQ` | Control | preversion |

## Co ověřit před převzetím jednotlivých etap

1. **Připojení a přehled** — Ověřit oba režimy, odmítnuté přihlášení a načtení topologie. Po odpojení zrušit stará oprávnění a označit poslední vzorky za neaktuální. Otestovat celý paket o délce 65 534 bajtů a odmítnutí 65 535 bajtů podle aktuálního PacketFramer.
2. **Provoz služeb** — Ověřit cílový stav každé služby po operaci. U hromadného zastavení předem zobrazit dotčené služby a dopad zastavení World na restarty ve skupině. Obnovení monitorování nesmí být prezentováno jako restart procesu.
3. **Moderace a svět** — Otestovat povolenou i nedostatečnou roli pro každou akci. U blokace posílat důvod a příznak trvalosti. U přesunů ověřit směr přesunu a cílový svět. Příkazy bez potvrzení označit jako odeslané.
4. **Obsah** — Porovnat bajty eventu se serverovým vzorkem, ověřit všech osm variant turnaje a tři druhy změn katalogu dárků. V katalogu vynechat historické pole level. Ověřit převody času a odmítnutí textu mimo Latin-1.
5. **Soubory a verze** — Otestovat prázdný soubor, více bloků, zrušení, přerušení před posledním potvrzením a čtení předběžných verzí po změně. Registraci metadat a publikování archivu ověřovat odděleně.

## Podmínka pro vyřazení Rustu

Přenést [testovací server](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Tools/Happy.Rust/tests/interop/Program.cs) a [integrační scénáře](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Tools/Happy.Rust/tests/dotnet.rs) mimo adresář Rustu. Pro každou zprávu ověřit strukturu a oprávnění. Operace závislé na World, Map a databázi zkontrolovat v odděleném testovacím prostředí. Zvlášť projít export CSV, import a export formulářů, historii, potvrzení změn a práci s přerušeným spojením. Tyto funkce nemají vlastní ID zprávy.
