# Doporučený vývoj TControl a 4OpenAdmin

Návrh vychází z TControl 2.0.0-preview.2 a 4OpenAdmin 0.2.0-preview.2. Čísla dalších verzí určují navržené pořadí. Nejde o vydané funkce ani termíny.

## První rozhodnutí

V preview.3 ověřit dvě cesty z konzole přes SignalR a Wolverine do stávajících herních konektorů. Vyhledání předmětu prověří správné přiřazení odpovědi. Oznámení prověří zápis s více příjemci bez konečného potvrzení od hry. Po ověření obou cest začít s první použitelnou obrazovkou Avalonia. Přidávání dalších GM funkcí už pak půjde ověřovat v konzoli i v GUI.

Zachovat jeden proces TControl.Host, jeden ControlWorker, jeden plánovač a jednu aktivní relaci na osobu. Konzole i Avalonia používají 4OpenAdmin.Client. Při přechodu stejné osoby z konzole do GUI se nejprve odhlásí původní relace. Účty ostatních osob zůstávají nezávislé.

## Pořadí dodávek

| Verze TControl | Co operátor získá | Kdy je etapa hotová |
|---|---|---|
| preview.3 | Hledání předmětu a oznámení jedné skupině nebo všem povoleným skupinám | Ověřené pakety, souběh dvou účtů, správní příjemci, dohledatelný výsledek po výpadku |
| preview.4 | Soukromé zprávy, odpojení hráče, přesuny, ochrana účtu a zákazy chatu | Dvě současná omezení chatu si nesmějí přepsat počet odpovědí ani výsledek. Opožděná odpověď nesmí uzavřít jinou operaci |
| preview.5 | Seznam a úpravy událostí, časové plány, přehled prodejních položek | Shodné chování při časovém překryvu, výpadku SQL, restartu a novém spojení herní služby. Zachovat jediný plánovač |
| preview.6 | Specializované funkce světa, předmětů, hradů, turnajů a dárků | Rozdělit na menší dodávky podle domény. Nejprve čtení, potom změny. U dárků ověřit, že přerušení spojení nezpůsobí dvojí přidělení |
| preview.7 | Nahrání souboru, správa předverzí, publikace a návrat k ověřené verzi | Přerušený nebo poškozený přenos nezmění aktivní verzi. Ověřit vlastnictví přenosu, velikost, cesty a kontrolní součet před publikací |
| preview.8 | Reset statistik a dokončení kontroly kompatibility | Ke každé položce migrační tabulky existuje test nebo zdůvodněné rozhodnutí o vyřazení. Ověřit oprávnění a audit |
| RC1 | Pilotní nasazení s reálnou topologií | Projít celodenní zátěží, scénáři poruch a návratem na předchozí verzi. Schválit výsledky před odstavením v1 |

Soubor [TControl-plan-migrace-v2.csv](TControl-plan-migrace-v2.csv) obsahuje všech 41 vstupů správce a 14 zpráv herních služeb z původní mapy. Jednotkou je větev protokolu, nikoli uživatelská funkce. U preview.2 je zahrnut i záměrně vyřazený samostatný vstup CT_STLOGIN_REQ. Původní hranice rolí slouží k porovnání. Nová oprávnění musí mít výslovná pravidla v AccessPolicy.

## Pracovní plán preview.3

1. **Zachytit očekávané chování.** Vytvořit testovací protějšky World, Relay a Map ve dvou skupinách. Porovnat skutečné bajty a cíle staré obsluhy s novou. Nepouštět oba zápisy proti živé hře.
2. **Přidat typované kontrakty.** Navržené metody jsou FindItems, PreviewAnnouncement, SendAnnouncement a GetGameOperation. Dotaz má RequestId, zápis i trvalé OperationId. Přidat samostatný výsledek herní operace, aby se nemusel měnit význam existujícího Operation pro služby. Klient neposílá vlastní roli, jméno vykonavatele ani syrový CT paket.
3. **Zavést TControl.GameCommands.** Modul obsahuje lokální handlery Wolverine, pravidla směrování a evidenci očekávaných odpovědí. Adaptér v TControl.Server sestavuje pakety přes TControl.Protocol. ControlMailbox vybere cíle a předá zprávu. Čekání na odpověď ani volání SQL nesmí zastavit zpracování monitoringu. Zachovat stávající frontu operací služeb odděleně od čekání na World.
4. **Vyhledat předmět.** CT_ITEMFIND_REQ nese 32bitové pole správce, které se vrací v CT_ITEMFIND_ACK. Nejprve ověřit na skutečném World, zda hodnotu pouze vrací. Pokud ano, přidělit dočasný identifikátor každému dotazu a spárovat ho se službou, generací jejího spojení a žadatelem. Pokud význam pole nelze změnit, omezit souběh nerozlišitelných dotazů a nevyužívat znovu identifikátor s možnou pozdní odpovědí. Prázdný výsledek odlišit od nedostupného World a neúplných výsledků.
5. **Odeslat oznámení.** Zachovat přednost Relay v každé skupině. Bez Relay použít Map pouze v dané skupině. Cíl všech skupin musí být vybrán výslovně. Náhled ukáže příjemce a nedostupné skupiny. Při změně rozsahu mezi náhledem a potvrzením vrátit konflikt a nový náhled. Před odesláním ověřit délku v bajtech a znakovou sadu. PacketWriter používá ve výchozím stavu Latin-1, takže nelze tiše nahradit nepodporované české znaky otazníky.
6. **Uložit výsledek po cílech.** Evidence úmyslu a cílových služeb vznikne před odesláním. Opakování shodného OperationId se stejným obsahem vrátí dosavadní výsledek, jiný obsah vyvolá OperationConflict. Přijetí do fronty znamená pouze zařazení. Odeslání hlásit až po dokončeném zápisu do transportu. CT_ANNOUNCEMENT_ACK má v této cestě směr z TControl ke hře. Nelze z něj vyvodit zobrazení zprávy hráčům. Při nejistotě zachovat Unknown bez automatického opakování. U časově citlivých zpráv nastavit platnost, aby se po restartu nerozeslalo zastaralé oznámení.
7. **Dodat klienta a testy.** V konzoli zpřístupnit vyhledání, náhled, potvrzení a výsledek podle OperationId. Zachovat jednu relaci pro čtení i zápisy a kontrolu oprávnění také v handleru. Odpojení klienta nezruší audit již přijaté změny.

### Navržená oprávnění

| Oprávnění | Výchozí návrh |
|---|---|
| items.search | Pouze role 1 podle původního ManagerClass.All |
| announcements.send | Původní hranice rolí 1 až 5 v rámci oprávněných skupin |
| announcements.send.all | Samostatné výslovné povolení pro hromadné oznámení. Zpočátku pouze role 1 |
| game.operations.read.own | Vlastní výsledek pro každého, kdo smí příslušnou operaci provést, včetně role 5 |

Hromadné oznámení by se tím zpřísnilo vůči původnímu serveru. Rozsah skupin musí vynucovat server i při náhledu, čtení výsledku a doručování událostí. Kombinace chybějícího cíle a výchozí nuly nesmí vybrat všechny skupiny.

### Podmínky přijetí

- Dva operátoři hledají současně. Odpovědi přijdou v opačném pořadí. Každý vidí jen svou odpověď.
- První skupina má Relay i Map, druhá pouze Map. Oznámení projde správnou cestou právě jednou pro každý vybraný cíl. Pokud během operace jedna služba vypadne, UI ukáže výsledek jednotlivých cílů.
- Neoprávněný účet ani účet s odvolaným oprávněním neodesílá herní paket. Stejné pravidlo platí pro dříve přijatou práci čekající na odeslání.
- Po výpadku mezi odesláním a uložením výsledku se původní zpráva neodešle znovu. Opakovaný požadavek s jiným obsahem vrátí konflikt.
- Ověřit JSON i MessagePack, SQL Server, SQLite a změnu generace spojení. Pomalá odpověď World neblokuje Probe, telemetrii ani nesouvisející operace.

## První 4OpenAdmin.Avalonia

Po dokončení preview.3 navrhuji klienta 4OpenAdmin.Avalonia 0.1.0 s MVVM. První verze nabídne přihlášení systémovým prohlížečem, přehled služeb a stavu spojení, historii operací, vyhledání předmětu a náhled oznámení. Při ztrátě spojení zobrazí čas posledního snímku, zakáže změny a po obnovení načte nový stav i neuzavřené operace. Automatické otevření druhého připojení pro monitoring se nezavádí.

## Provozní ověření

Ještě při vývoji preview.3 spustit přípravu testu proti kopii TGlobal_gsp a ověřit autentizované spojení World a Map. Před RC1 ověřit Windows i Linux, výpadky SQL a sítě, obnovu ze zálohy včetně klíčů MFA a návrat k původní verzi. Pro test s 20 klienty a 200 simulovanými službami zachovat cíl p95 pod 250 ms pro načtení snímku. Během 24 hodin sledovat také paměť, růst auditu, čekající operace, čerstvost telemetrie a odebrání přístupu. Krátká měření preview.2 slouží jako výchozí srovnání.
