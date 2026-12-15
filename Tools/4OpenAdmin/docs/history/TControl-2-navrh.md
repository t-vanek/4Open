# Návrh přepisu TControl pro 4OpenAdmin

**Stav dokumentu** — návrh k rozhodnutí, bez změny běžící služby. Pracovní název TControl 2 označuje novou architekturu. Výchozím bodem je `Servers/TControlSvr.Net` v revizi `590d54df` a klient 4OpenAdmin 0.1.5.

## 1. Rozhodnutí

Doporučuji přepsat správu operátorských relací, směrování příkazů a řízení souběhu. Zachoval bych C# a .NET 10, formát zpráv herních serverů, existující pravidla rolí a ověřené části databázové vrstvy. Nový Control bude jeden modulární server s jediným vlastníkem spravovaných procesů. Přihlašování může obsluhovat samostatná služba identity.

**Jedna osoba má vlastní účet a jednu aktivní relaci.** Stejnou relací čte stav, zadává povolené změny a dostává události. Ostatní oprávnění operátoři se přihlašují svými účty. Nikdo nepotřebuje společný účet pro monitoring.

```text
4OpenAdmin.Console nebo Avalonia
    │
    └── 4OpenAdmin.Client ── přihlášení OIDC v prohlížeči ──► poskytovatel identity
              │                                                OpenIddict nebo existující IdP
              │ jedna aktivní HubConnection přes WSS
              ▼
        TControl.Host  /admin/v2
              │
        ControlHub ──► relace a oprávnění ──► handlery Wolverine
              ▲                                 │
              │                                 ├─ SQL Server, operace a audit
              │                                 ├─ správce místních procesů
              │                                 └─ adaptéry CT_* ⇄ Login, World, Map, Relay
              └──── změny stavu a telemetrie ◄───┘
```

Přihlášení a případná obnova tokenu používají krátké HTTPS požadavky. Jedno spojení znamená jednu aktivní administrační relaci přes WebSocket. TControl dál udržuje vlastní spojení s jednotlivými službami.

## 2. Výběr technologií

| Vrstva | Volba | Důvod a hranice |
|---|---|---|
| Administrátorské rozhraní | ASP.NET Core SignalR, WebSockets přes TLS, JSON zpočátku | Vestavěné odpovědi na volání a serverové události, klient pro .NET, možnost budoucí webové konzole. Pro velké objemy nejdřív měřit, pak zvážit MessagePack. |
| Aplikační příkazy | Wolverine, nejprve lokální typované handlery | Jednotný vstup pro operace, validaci a diagnostiku. Pro rychlé čtení stačí lokální obsluha nad snímkem. Trvalou SQL frontu použít jen tam, kde zpracování musí přežít restart a je bezpečně obnovitelné. |
| Identita | OpenID Connect. OpenIddict pro vlastní autorizační server, pokud vhodný poskytovatel neexistuje | OpenIddict poskytuje protokol a tokeny. Úložiště účtů, přihlašovací obrazovka, MFA, životní cyklus účtu a oprávnění jsou další odpovědnosti. |
| Data | Současný SQL Server a cílené migrace | Zachovat procedury a hranice herních databází. Trvalý stav Control oddělit od herní pošty i od úložiště identity. |
| Herní služby | Adaptér nad TControl.Protocol a stávající PeerTls | Ponechat směry zpráv, ID, kódování i přísnější požadavky World a Map na vzájemné TLS. |
| Provoz | Generic Host, strukturované logy a OpenTelemetry | Měřit dobu zpracování, čekání ve frontách a čerstvost dat. Audit změn ukládat odděleně. |

### Proč SignalR místo původně zvažovaného gRPC

Obě rozhraní zvládnou obousměrný přenos. U gRPC bych pro jediný dlouhý obousměrný proud musel definovat pravidla párování požadavků a odpovědí a rozlišování událostí v proudu. SignalR nabízí pro zdejší kombinaci volání a událostí přímo `InvokeAsync<T>` a typované klientské metody. gRPC má výhodu při potřebě jazykově nezávislého generovaného API a efektivního proudového zpracování. Pro konzoli a Avalonia bych provozoval jediný nový administrační protokol. Před nasazením ověřit velikosti snímků, chování proxy a spotřebu CPU.

### Jak využít stávající Wolverine

V této revizi již [FourOpen.Mail](https://github.com/t-vanek/4Open/blob/590d54df36d62dac6861b88d6d06abecfbf8d85f/Servers/FourOpen.Mail/README.md) používá WolverineFx.SqlServer a RuntimeCompilation 6.59.1. Převzal bych přístup k explicitním migracím a trvalému záznamu o provedené operaci. Verzi balíčků před implementací sjednotit a ověřit pro nový host. Control dostane vlastní název služby, výběr handlerů a případné SQL schéma. Nesdílet odběratele, tabulky ani fronty herní pošty. Pro první etapu není potřeba další broker.

## 3. Moduly a odpovědnost

| Projekt nebo modul | Odpovědnost |
|---|---|
| `TControl.Contracts` | Přenosové typy, kódy chyb, verze rozhraní a názvy metod. Bez závislostí na SQL, Wolverine či Avalonia. |
| `TControl.Host` | Konfigurace ASP.NET Core, TLS, ověření tokenu, SignalR hub, limity, životní cyklus a diagnostika. |
| `TControl.Application` | Moduly Sessions, Monitoring, Services, GameCommands, Events a Deployment. Typované příkazy, pravidla, oprávnění, verze stavu a výsledky. |
| `TControl.Infrastructure` | SQL adaptéry, procesy, soubory, měření, čas, trvalé záznamy operací a distribuce událostí. |
| `TControl.GameProtocol` | Adaptér existujících paketů `CT_*`, stav připojení ke službám a párování odpovědí podle schopností konkrétního protokolu. |
| `TControl.LegacyAdmin` | Přechodná podpora operátorského protokolu klienta 0.1.5. V cílovém nasazení vypnutá. |
| `4Open.Identity` | Volitelná samostatná služba pro OpenIddict, pokud provozovatel nezvolí existujícího poskytovatele identity. |

Moduly aplikace mohou být adresáře v jedné knihovně. Hub je krátce žijící adaptér. Stav relací a běžící operace patří do služeb s odpovídající životností. Pro odesílání událostí používat `IHubContext<ControlHub, IAdminEventsV2>`. V aplikačních handlerech nepředávat otevřený socket, `HubCallerContext` ani tokeny.

## 4. Přihlášení, výlučnost a obnova relace

1. Avalonia i interaktivní konzole jsou veřejní klienti. Otevřou systémový prohlížeč pro Authorization Code s PKCE a použijí registrovaný návrat do aplikace. Pro konzoli bez prohlížeče lze doplnit Device Authorization, pokud ho poskytovatel podporuje. Do instalace klienta nevkládat tajný klíč aplikace.
2. Pokud se dočasně použije `TOPLogin`, volá ho přihlašovací služba. Dnes vrací jen úroveň oprávnění. Před migrací je nutné ověřit trvalý identifikátor uživatele a sjednotit vazbu na osobní účet. Neodvozovat identitu jen z velikosti písmen v přihlašovacím jménu. Žádné automatické propojení podle shody jmen.
3. Hub přijímá přístupový token s ověřeným vydavatelem, příjemcem, platností a oprávněním k přístupu. Identita je dvojice vydavatel a subjekt mapovaná na interní OperatorId. Pro nové API server sám vyhodnotí oprávnění pro každý příkaz a filtruje i odchozí události. Pro zápis vynutit kontrolu právě platných oprávnění také v aplikační vrstvě.
4. `OpenSession` atomicky rezervuje osobní účet v rámci spravovaného prostředí. Nové přihlášení bez platného dokladu o obnově vrátí `AlreadyLoggedIn`. Původní spojení zůstává aktivní. Stejná evidence platí pro dočasný adaptér v1. Trvale zakázat druhé otevření relace na tomtéž připojení.
5. Při výpadku označit data v UI za historická. Na krátkou dobu, například 30 sekund, držet odpojenou relaci pro obnovu. Vyžadovat nový platný přístupový token nebo dosud platný token stejného operátora, původní ID relace a jednorázový náhodný doklad o obnově. Doklad uchovat jen v paměti klienta a na serveru jako otisk. Po úspěchu jej vyměnit a zvýšit generaci spojení. Pozdní odpojení původního socketu nesmí odstranit novou relaci.
6. Po obnově vyžádat nový snímek a dohledat nedokončené operace. Automaticky opakovat jen navázání spojení při přechodné chybě, s omezeným počtem pokusů, prodlužováním prodlevy a náhodnou odchylkou. Při konfliktu účtu či zamítnutí oprávnění skončit. Odhlášení zruší možnost obnovy. Po restartu serveru vyžádat novou relaci.
7. Explicitně nastavit ukončení spojení při vypršení platnosti ověření, například `CloseOnAuthenticationExpiration`. Odebrání oprávnění musí zneplatnit příslušnou relaci nebo okamžitě aktualizovat její oprávnění. Přístupové tokeny, doklady o obnově a přihlašovací údaje nepatří do logů, URL diagnostiky ani do zpráv Wolverine.

**Provoz konzole.** Přepínač pro heslo ze standardního vstupu zůstává pouze u přechodného klienta v1. Bezobslužnou automatizaci, pokud bude potřebná, oddělit od účtů osob. Každá automatizace má mít vlastní omezenou identitu a audit.

**Zachování rolí.** Dosavadní číselné role 1 až 7 se při převodu rozbalí do konkrétních oprávnění. Například `services.read` mají všechny dosavadní platné role, `services.autostart.write` role 1 až 4 a `deployment.preversions.read` role 1 a 2. Neznámá oprávnění jsou zakázána. Zrušení samostatného režimu čtení nepřiděluje všem právo zápisu.

## 5. Od příkazu k potvrzení

Návrh [TControl.Contracts.V2.cs](TControl.Contracts.V2.cs) obsahuje sedm volání a pět událostí prvního rozhraní. SignalR páruje odpověď s voláním na otevřeném spojení. Aplikační `RequestId` slouží pro diagnostiku jednoho volání. Stabilní `OperationId` umožňuje zjistit výsledek konkrétního zápisu i po ztrátě spojení. `SessionId` a generace odlišují platnou relaci od starého socketu. Klient neposílá roli ani identitu vykonavatele v příkazu.

### Příklad nastavení AutoStart

Dva operátoři otevřou nastavení ve verzi 21. První vypne AutoStart. Druhý se starou verzí žádá zapnutí.

1. Klient před odesláním vygeneruje `OperationId` a uloží ho k rozpracované akci. Zavolá `SetAutoStart` s očekávanou verzí 21 a výslovnou hodnotou `false`. Chybějící hodnota je chyba vstupu.
2. Hub ověří relaci a předá typovaný příkaz lokálnímu handleru Wolverine. Handler ověří oprávnění a cíl. Záměr i výsledek se evidují podle prostředí, operátora a ID operace. Unikátní klíč chrání i souběžné přijetí duplikátu. Při shodném ID a jiném obsahu vrátit `OperationConflict`. Při shodném obsahu vrátit uložený výsledek ještě před novou kontrolou verze.
3. Pro tuto konkrétní změnu doporučuji trvalé uložení globálního nastavení. V jedné SQL transakci podmíněně změnit hodnotu a verzi, uložit výsledek, audit a záznam pro následné rozeslání události. Při první migraci převzít aktuální hodnotu s výslovným souhlasem správce. Dnes se globální hodnota po restartu načítá z konfigurace. Individuální zákaz restartu služby zůstává samostatný.
4. Po potvrzení transakce obdrží první volající `Applied` s hodnotou false a verzí 22. Ostatní oprávněné relace dostanou `AutoStartChanged`. Druhý příkaz se starou verzí 21 vrátí `Rejected / VersionConflict` a aktuální hodnotu. Nezáleží na tom, zda oznámení dorazí dříve než adresná odpověď.
5. Při ztrátě odpovědi volá klient po připojení `GetOperation`. Nedohledatelný výsledek znamená nejistotu. Klient nesmí automaticky odeslat nový příkaz s novým ID. Dotaz na operaci je omezen na jejího vlastníka a odpovídající oprávnění.

| Stav | Význam pro klienta |
|---|---|
| `Accepted` | Operace je zaevidována a čeká na dokončení. |
| `Applied` | Pro daný druh akce bylo ověřeno provedení. |
| `Rejected` | Server rozhodl o odmítnutí před účinkem, například při konfliktu verze. |
| `Failed` | Server prokazatelně zjistil neúspěch. |
| `Unknown` | Účinek nelze potvrdit ani vyloučit. Je nutné načíst skutečný stav nebo požádat o kontrolu. |

Pokud nelze požadavek přijmout, odpověď obsahuje místo výsledku strukturovanou chybu, například `AccessDenied`, `Busy`, `InvalidArgument` nebo `DependencyUnavailable`. V rozhraní v2 se výpadek SQL nesmí tvářit jako prázdný seznam předverzí.

### Kde končí záruky Wolverine

- Zápis do databáze a zařazení následné události musí sdílet stejnou prokázanou transakci. V integračním testu simulovat pád mezi kroky. Ochrana před duplicitním účinkem musí fungovat i po vyčištění technických tabulek Wolverine.
- Spuštění procesu nebo předání příkazu do World neleží ve stejné SQL transakci. Nejprve uložit záměr a stav `Accepted`. Po případném restartu porovnat záměr s realitou. Jestliže již mohl vzniknout účinek, povolit nové provedení jen po jednoznačném ověření. U nepárovatelných herních příkazů ponechat `Unknown`.
- Trvalou SQL frontu lze využít například pro dokončení evidované úlohy nebo publikaci již potvrzené změny. Pro telemetrii a pravidelné kontroly použít paměť. Pro nevratné příkazy vypnout automatické opakování bez ověření výsledku.

## 6. Souběh, monitoring a procesy

- **Oddělit čekání od změn stavu.** Ověřování, SQL, disk a čekání na proces mají vlastní omezený souběh, termíny a rušení. Dokončení vracet s ID operace a generací. Opožděný výsledek nesmí přepsat novější stav. Čtení používá neměnný snímek.
- **Pořadí držet pro dotčený cíl.** Start, stop a restart jedné služby se nesmí předběhnout. Zastavení World musí koordinovat celou skupinu a zamezit současnému restartu jejích členů. Trvalé potlačení restartu celé skupiny zapsat až po potvrzeném zastavení World. Stejné pravidlo platí pro příkazy z obou verzí API.
- **Omezit fronty a dobu čekání.** Před přijetím lze vrátit `Busy`. Přijaté příkazy nesmí tiše zmizet. Při pomalém příjemci slučovat vzorky po jednotlivých službách. Pokud nelze doručit podstatnou změnu, vyžádat nový snímek nebo bezpečně ukončit spojení. Nastavit také horní limity velikosti a počtu zpráv. Dlouhé úlohy po evidenci vrátí `Accepted`, aby neblokovaly další volání téhož klienta.
- **Rozlišit tři druhy dostupnosti.** Živá relace SignalR, zdravý cyklus TControl a dostupnost konkrétní herní služby jsou samostatné údaje. `Probe` vrátí i čas posledního dokončeného cyklu. Zachovat výchozí sekundové kontroly, 60s detekci chybějících dat služby a desetisekundové obnovení spojení ke službě, dokud měření neodůvodní změnu.
- **Synchronizovat stav.** Při otevření začít zachytávat změny a atomicky odebrat snímek s kurzorem. Klient zaregistruje příjem ještě před otevřením, podrží souběžné události a uplatní až ty novější. Pořadí číslovat v rámci viditelného proudu změn. Při mezeře nebo změně epochy serveru získat nový snímek. Vzorky metrik mají vlastní pořadí a čas, výpadek měření se nesmí zobrazit jako nula.
- **Opravit správu procesů před převzetím provozu.** Na Linuxu ověřit stabilní identitu spuštění napříč procesy, například identifikátor startu systému a čas vzniku procesu v systémových jednotkách. Na Windows použít nativní identitu vzniku procesu. Zachovat ověření vlastnictví, lokálního protějšku i identity procesu. Neshodu řešit bezpečným odmítnutím. Původní záznamy nezaměňovat automaticky za novou identitu.
- **Ponechat kompatibilitu herních zpráv.** Zachovat ID, pořadí polí, výběr skupin i náhradní cestu při nedostupném Relay. Pokud původní odpověď obsahuje jen ID správce, připustit pro stejnou relaci a typ odpovědi nejvýše jednu nerozlišenou operaci. Po vypršení limitu oddělit pozdní odpovědi od dalšího příkazu. Kde to nelze spolehlivě zajistit, neslibovat adresné potvrzení.

## 7. Dopad na 4OpenAdmin

Rozhraní v2 nelze připojit klientem 0.1.5 beze změny. Ten dnes předpokládá binární rámce a jednu rozpracovanou operaci. Pro nový klientský balíček navrhuji nový adaptér na úrovni relace, který vlastní jednu `HubConnection`. SignalR řeší přenos, volání a události sám. Není potřeba obalovat ho jako proud bajtů v `ITransport`.

Zachovat dotazy a projekce, které používá konzole a budoucí Avalonia, zejména `WatchAsync`, `LiveSnapshot`, `Events` a diagnostiku. Pro v2 přidat přihlášení pomocí poskytovatele tokenu, výsledky operací a viditelný stav obnovy. Staré `Observed` nelze převádět na nové `Applied`. Nastavit výslovný výběr endpointu a protokolu. Při selhání TLS nikdy automaticky nepřecházet na nešifrovanou verzi.

## 8. Migrace a podmínky nasazení

| Etapa | Výsledek | Podmínka pokračování |
|---|---|---|
| A | Zaznamenat chování stávajících zpráv, opravit stabilní identitu spravovaných procesů, ověřit databázovou identitu účtů. | Pět dříve selhávajících testů vyřešeno nebo dotčená funkce v cílovém prostředí výslovně zakázána. Ověření se skutečnou testovací DB a na podporovaných OS. |
| B | Přidat do stejného hostitele SignalR, ověření identity, registr relací, snímek, telemetrii, stav služeb a dotaz na předverze. | Dva osobní účty pracují současně. Druhé přihlášení téhož účtu neodpojí první. Zpoždění jednoho přihlášení nezablokuje ostatní. Odvolání oprávnění zamezí zápisu i příjmu nepovolených dat. |
| C | Změna AutoStart od volání v klientu přes SignalR a Wolverine až po zápis v SQL. | Dva protichůdné zápisy do stejné verze, ztracená odpověď, restart před publikací a dohledání výsledku vedou k jedinému provedení změny. Obě API používají stejný zdroj pravdy. |
| D | Přenést ovládání procesů, obnovování spojení ke službám a statistiky. | Zastavení, pád a restart správce zachovají záměr. Cizí proces zůstane nedotčen. Ověřit i souběh World a členů skupiny. |
| E | Přenést herní příkazy, události a plánování, verze a upload. | Porovnat skutečné pakety, ověřit směrování mezi skupinami, práci se SQL, přerušení přenosu a konečné výsledky. |
| F | Přepnout klienty na v2, odstavit v1, odebrat starý administrační vstup po skončení návratového období. | Ověřit dlouhodobý provoz, obnovu ze zálohy, audit a návrat ke kompatibilní verzi. |

**Pravidlo nasazení.** V obou verzích smí současně rozhodovat o změnách jen jeden vlastník stavu. Novou obsluhu zapojovat přes přepínače po modulech. Při porovnávání nové logiky zakázat druhé provádění účinků. Udržovat jeden plánovač událostí, jedinou sadu konektorů ke hře a jediného správce procesů.

**Návrat k předchozímu provozu.** Pozastavit nové změny, zaznamenat rozpracovaná ID, dokončit bezpečně rozpracované operace a zkontrolovat nejisté výsledky. Přepnout na poslední kompatibilní obsluhu se stejnou evidencí operací. Zastavit odběratele nové verze před návratem staré. Zachovat audit, stav procesů a přidané SQL struktury. Starší verzi bez podpory trvalého AutoStart nespouštět bez sladění konfigurace. Nikdy automaticky neobnovit slabší způsob přihlášení.

**Navržené zátěžové ověření.** Na izolované instanci zkusit 20 administrátorů a 200 simulovaných služeb, pomalého příjemce, čekání pět sekund na jedno ověření a běh po dobu 24 hodin. Výchozí testovací cíl pro 95. percentil odpovědi nad lokálním snímkem je pod 250 ms. Měřit i čerstvost dat, paměť, výpadky front, neznámé výsledky a životnost odběrů. Tato kritéria je potřeba ověřit měřením.

## 9. Podklady a hranice ověření

- [Migrační tabulka](TControl-migrace.csv) pokrývá 41 větví `DispatchManagerAsync` a 14 větví `DispatchServer` v `ControlService.cs`. Zahrnuje dvě přihlášení a 39 akcí s pravidlem oprávnění. Zachycuje příchozí větve obou přepínačů. Nejde o inventář všech odchozích zpráv, interních časovačů ani důkaz funkční shody.
- V předchozím běhu na Linuxu prošlo 98 testů TControl, 5 testů procesu selhalo a 1 databázový byl přeskočen. Výchozí podklady jsou v [samostatné revizi TControl](TControl-revize-4OpenAdmin-0.1.5.md). Kritická místa obsahují `ControlWorker.cs`, `Control/ControlService.Manager.cs`, `Control/ControlService.Process.cs`, `Ops/LocalProcessController.cs` a `Net/PacketConnection.cs`.
- Přiložený návrh typů se sestavil na .NET 10. Kontrola převodu JSON zahrnovala změnu na false, chybějící hodnotu a odpověď na zápis. Provoz SignalR, přihlášení OpenIddict, handlery Wolverine a transakce SQL jsou předmětem budoucí implementace.
- Dokumentace k implementaci je dostupná pro [typované huby SignalR](https://learn.microsoft.com/aspnet/core/signalr/hubs?view=aspnetcore-10.0), [ověření SignalR](https://learn.microsoft.com/aspnet/core/signalr/authn-and-authz?view=aspnetcore-10.0), [klienta OpenIddict pro desktop](https://documentation.openiddict.com/integrations/operating-systems) a [Wolverine](https://wolverinefx.net/).
