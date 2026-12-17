# Architektura 4OpenAdmin a 4OpenOrchestrator

[První spuštění](README.md) · [Důvody rozhodnutí](DECISIONS.md) · [Plán vývoje](ROADMAP.md)

Tento popis vychází z desktopu 0.6.6, hostitele 0.6.3 a agenta 0.6.1. Uživatel ovládá služby přes Avalonia UI. Klient udržuje relaci a sestavuje snímky. O oprávněních, platnosti náhledu a provedení zásahu rozhoduje FourOpen.Orchestrator.Host.

## Provozní konzole od 0.6.3

[AuthenticationCoordinator](../src/4OpenAdmin.Avalonia/AuthenticationCoordinator.cs) po přihlášení otevře [MainWindow](../src/4OpenAdmin.Avalonia/MainWindow.axaml) s jedinou konzolí. Bez `services.read` se výpis vyčistí a místo vstupu se zobrazí informace o chybějícím oprávnění. Zůstává možnost odhlášení. Starší obrazovky se sestavují pouze v [testovacím projektu](../tests/4OpenAdmin.Avalonia.Tests/Fixtures). [OperationsConsole](../src/4OpenAdmin.Avalonia/Features/Console/OperationsConsole.cs) čte při aktualizaci relace viditelné řádky služeb a přebírá zprávy o sledovaných operacích. K vytvoření řádku stačí změna stavu, připojení nebo výsledku kontroly. Samotné časové značky a kolísání počtu hráčů další řádky negenerují. Konzole neotvírá další spojení. Pozastavení zmrazí zobrazené řádky, sledování a omezená fronta pokračují. [ConsoleView](../src/4OpenAdmin.Avalonia/Features/Console/ConsoleView.axaml) zobrazuje [události](../src/4OpenAdmin.Avalonia/Features/Console/ConsoleEvent.cs) ve virtualizovaném seznamu. Událost nese čas, typ, zprávu, identitu pozorované služby a u zásahu také jeho ID a cíl. Filtr porovnává obě ID služeb. Kopírování a export vycházejí ze zobrazených událostí včetně případné pauzy. Při změně rozsahu přístupu se zneplatní i rozpracovaný výběr souboru.

`OperationsConsole` udržuje jedinou historii instance. `LogService` filtruje události a `Selected` určuje cíl správy pro příkazy `start`, `stop` a `restart`. Výběr cíle nemění filtr. Spodní lišta používá `InstancePopulation.Read` nad viditelnými Worldy. `Workspace.ActionTarget` ověřuje, že služba stále odpovídá původnímu cíli. Změna výběru zneplatní rozpracovaný náhled. Po potvrzení si průběh uchová původní cíl i při přepnutí výpisu. Výsledky se připisují do výpisu.

[Terminál](../src/4OpenAdmin.Avalonia/Features/Console/Workspace.Terminal.cs) přijímá jen vyjmenované příkazy. Příkazy `start`, `stop` a `restart` vyžadují jednoznačný cíl, volají `PrepareService` a zobrazí dopad ve výpisu. [Parser](../src/4OpenAdmin.Avalonia/Features/Console/TerminalCommand.cs) rozlišuje typ, číslo služby a skupinu. `check patch` využívá diagnostiku v `AgentPanel` přes Orchestrátor. Při ztrátě odpovědi čte výsledek podle ID původního požadavku. Kód náhledu je odvozený z ID plánu. Po jeho zadání provede `SubmitService` běžnou kontrolu aktuálnosti, dopadu a oprávnění. Příkaz `verify` čte výsledek přes `GetServiceActionReportAsync` nebo `GetAgentDiagnosticsAsync` podle typu operace. [Stav konzole](../src/4OpenAdmin.Avalonia/Features/Console/TerminalHealth.cs) kombinuje sledování služby a ověření registrace. U kontrol Worldu porovnává čas dotazu, generaci spojení a předchozí generaci registrace Mapy. Ukončení sledování zásahu samo o sobě neodstraní chybějící registraci. [Historie příkazů](../src/4OpenAdmin.Avalonia/Features/Console/OperationsConsole.Terminal.cs) zůstává v paměti. `clear` posune začátek zobrazení, `log` jej vrátí zpět.

### Registr příkazů 0.6.5

[`CommandRegistry`](../src/4OpenAdmin.Avalonia/Features/Console/Commands/CommandRegistry.cs) načte definice z [modulů](../src/4OpenAdmin.Avalonia/Features/Console/Modules) Monitoring, Management, Game a Terminal. Každá definice má jednu kategorii a každá kategorie jednu skupinu. Skupiny Instance, Players a Security čekají na první příkaz. Prázdné skupiny se v terminálu nezobrazují. Registr odmítne kolize názvů, zkratek a nejednoznačné kategorie. `commands` je zkratka pro stručný výpis příkazu `help`.

Pro nový příkaz přidejte do modulu `CommandDefinition` s popisem, obsluhou, typem argumentu, pravidlem přístupu a podporovanými volbami. Definice může obsahovat příklady, klíčová slova a odkazy na další příkazy. Parser kontroluje povolené volby podle definice. [Doplňování](../src/4OpenAdmin.Avalonia/Features/Console/Commands/CommandCompletion.cs) navíc ověřuje návrhy voleb parserem. [Nápověda](../src/4OpenAdmin.Avalonia/Features/Console/Workspace.TerminalHelp.cs) vychází ze stejného seznamu jako F1.

[EvaluateCommand](../src/4OpenAdmin.Avalonia/Features/Console/Commands/CommandAvailability.cs) vrací pro definici příkazu a aktuální snímek relace objekt `CommandDecision`. Ten obsahuje stav dostupnosti, důvod, případné doporučení a u konkrétní služby také vybraný cíl. Nápověda popisuje dočasné překážky. F1, `commands` a Tab nabízejí pouze dostupné příkazy. Při chybě syntaxe parser předá rozpoznanou definici a terminál zobrazí jen syntaxi viditelnou pro danou relaci.

Tab i spuštění předávají k vyhodnocení také rozebrané argumenty a volby. Potvrzení zásahu vyžaduje platný náhled ve stejné relaci. Kontrola Patch vyžaduje jediný odpovídající cíl s živým Agentem. Těsně před odesláním zásahu i po načtení diagnostiky Agenta se platnost ověřuje znovu.

### Živý monitoring

[`TerminalMonitoringSnapshot`](../src/4OpenAdmin.Avalonia/Features/Console/TerminalMonitoringSnapshot.cs) propojuje snímek služeb, viditelné skupiny a oprávnění k měření a historii. Desktop jej sestaví při aktualizaci, při zadání příkazu a po asynchronním čtení infrastruktury. Pokud se mezitím změní přístup, konzole zahodí původní výsledek a vyčistí výpis i při pozastavení. Stav registrace vychází ve všech příkazech ze stejného vyhodnocení v `TerminalHealth`. Záznam o restartu přebírá akci, cíl a čas odeslání již při potvrzení plánu, takže je dohledatelný i před podrobnou zprávou.

[`TerminalMonitor`](../src/4OpenAdmin.Avalonia/Features/Console/TerminalMonitor.cs) zobrazuje v terminálu jednu průběžně aktualizovanou sadu řádků. Při `Workspace.Tick` se služby čtou z viditelných řádků `OperationsConsole`. Pouze systémový a kombinovaný přehled vyžadují navíc dotaz přes `IInfrastructureReader` ve stejné relaci. Během živého sledování běží nejvýše jeden požadavek najednou s odstupem alespoň dvou sekund. Platnost odpovědi hlídají `SessionContext` a `InfrastructureOverview.Current`. Změna příkazu nebo zrušení relace ukončí čtení. Jednorázové dotazy zapisují odpověď do výpisu. Automatická obnova nepřidává řádky do výpisu událostí.

[`TerminalCharts`](../src/4OpenAdmin.Avalonia/Features/Console/TerminalCharts.cs) agreguje historii služby z `ServiceRowViewModel.Metrics` a vzorky infrastruktury z `TerminalSystemHistory` do 32 časových úseků. Pro systém uchovává nejvýše 1 801 vzorků za poslední hodinu a při změně uzlu historii smaže. Zobrazený průměr a maximum vycházejí z jednotlivých platných vzorků.

## Ověření vzdáleného zásahu od 0.6.3

1. [AgentControls](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentControls.cs) před odesláním uloží rozsah ověření a čas vydání příkazu. Potvrzenou identitu výsledného procesu a počáteční stav ověření uloží společně s výsledkem příkazu. Nejasný výsledek si zachová rezervaci a původní mechanismus dohledání.
2. [AgentVerificationWorker](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentVerificationWorker.cs) jednou za sekundu zkontroluje rozpracovaná ověření řízené instance. [ServiceVerificationPolicy](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/ServiceVerification.cs) ověří identitu, čas měření, spojení a registrace. Zpracování posledního vzorku může přesáhnout 60 sekund o jeden interval. Ověření neodesílá pokyny agentovi a po potvrzení příkazu nedrží rezervaci instance.
3. `ServiceActionReport.Verification` nese důkazy a časy, `ServiceHistoryItem.Readiness` souhrn. Filtr `IncludeReadinessIssues` rozšíří výběr stavů příkazů o neúspěšná ověření před stránkováním. Platí oprávnění vlastníka, instance a skupiny.
4. [ServiceOperationTracker](../src/4OpenAdmin.Client/Monitoring/ServiceOperationTracker.cs) obnoví z deníku ID a pouze čte původní zprávy. [ServiceReadinessEvaluator](../src/4OpenAdmin.Client/Monitoring/ServiceReadinessEvaluator.cs) standardně používá uložené ověření. U místních zásahů může klient během sledování vyhodnocovat živé vzorky. Dodatečné čtení historie místní měření nedopočítává. [ServiceProgress](../src/4OpenAdmin.Avalonia/Features/Services/ServiceProgress.cs) zobrazuje stav vázaný na původní cíl i při přepnutí služby.

## Detail služby a panel od 0.6.2

[ServiceNavigator](../src/4OpenAdmin.Avalonia/Features/Services/ServiceNavigator.cs) sestavuje seznam z dostupných služeb relace. Přepnutí používá stejnou kontrolu identity a navigaci jako vstup z instance. Detail Worldu odkazuje na Mapy své skupiny. [Workspace.ServicePanel](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.ServicePanel.cs) vyhodnocuje dostupnost panelu a doporučený krok podle dat, která má správce k dispozici.

[Workspace.Actions](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Actions.cs) předává výběr Orchestrátoru. Při zavření panelu zahodí pozdě doručený náhled. Expirovaný náhled nelze odeslat. Obnovení ověří identitu, oprávnění a pravidlo a vyžádá nový plán. [Workspace.Reports](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Reports.cs) registruje operaci před odesláním, zobrazuje průběh a dohledává výsledek podle identifikátoru.

## Automatické spouštění od 0.6.1

[AgentAutomation](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentAutomation.cs) vyhodnocuje stav v cyklu instance bez závislosti na otevřeném desktopu. [AgentServicePolicy](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Persistence/AgentServicePolicy.cs) uchovává verzi nastavení, vazbu na identitu operátora, agenta, deník a inventář i odstup mezi pokusy. Do snímku se dostanou jen nastavení a stav čekání.

Změny pravidel procházejí náhledem a potvrzením. Uložení je atomické s historií změny. Automatické spuštění sdílí s ručním spuštěním rezervaci a ověření procesu. Před odesláním se znovu kontroluje oprávnění, aktuální účet, verze nastavení a připravenost Worldu. Samostatná lokální simulace ServicePolicies zůstává beze změny.

## Vzdálená správa od 0.6.0

[AgentControls](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentControls.cs) váže plán na operátora, připojení, revizi inventáře a generaci procesu. V režimu instancí předává ControlHub náhledy a potvrzení jen této službě. Historie filtruje výsledek podle operátora, instance a skupin. Jedinečný index aktivní rezervace odděluje paralelní zásahy do různých instancí.

Po trvalém záznamu odeslání předá hostitel typovaný krok po mTLS. [Deník agenta](../../../Servers/4OpenAgent/FourOpen.Agent.Worker/ProcessJournal.cs) ověří oprávnění relace, registraci i ID kroku. Krok provede přes samostatný lokální socket. Při výpadku hostitel žádá pouze výsledek původního kroku. [Nasazení a obnova](REMOTE-CONTROL.md).

## Navigace a pohledy v 0.5.6

[ApplicationShell](../tests/4OpenAdmin.Avalonia.Tests/Fixtures/Domains/ApplicationShell.cs) vykresluje cestu a zpřístupňuje povolené moduly v každém pohledu. [Workspace.Navigation](../src/4OpenAdmin.Avalonia/Features/Domains/Workspace.Navigation.cs) odvozuje nadřazený cíl z domény a skupiny. [Historie okna](../src/4OpenAdmin.Avalonia/Features/Domains/NavigationHistory.cs) obsahuje nejvýše 64 kroků v každém směru. Ukládá výběr, nastavení seznamu služeb, záložku, období a posun. Před návratem se znovu kontroluje relace, právo čtení a identita služby. Při změně generace nebo epochy se historie zahodí.

[DomainPanel](../src/4OpenAdmin.Avalonia/Features/Domains/DomainPanel.cs) odděluje obnovu inventáře (15 sekund) od měření systému (2 sekundy). Při změně relace, zdroje, viditelnosti skupin nebo přístupu k agentovi ruší rozpracované čtení. Počty hráčů odvozuje klient z čerstvých vzorků Worldu. RealmPanel sdílí jeden adresář pro každou povolenou skupinu mezi přehledem, serverem a zvonečkem. Obnovuje jej nejdříve po 15 sekundách, spouští nejvýše jeden dotaz za aktualizaci a udržuje maximálně dva souběžné dotazy. Po 30 sekundách ztrácí odpověď platnost.

Orchestrátor oznamuje `SupportsDomainViews`. `GetInstanceOverview` používá filtr inventáře původního `GetInstance`. `GetInfrastructure` čte krátkodobé měření z relace agenta bez načtení seznamu služeb z registru. Klient kontroluje identitu, čas a platnost relace. Při chybě čtení samostatného dotazu nesmí automaticky zkusit jiný cíl.

## Instance a infrastruktura od 0.5.4

`IRealmReader.AllowsRealmGroup` využívá u vybrané instance aktuální skupiny ze snímku filtrovaného Orchestrátorem. Při změně práv se snímek obnoví. Metoda `GetRealm` ověřuje skupinu na serveru při každém dotazu. Omezení pro zásahy služeb zůstávají nezávislá.

[GetInstance](INFRASTRUCTURE.md) čte registr služeb a v jednom kroku získá poslední platné měření z relace Agenta. Používá stejnou projekci procesů, CT a registrací jako diagnostika. Nepotřebuje historii ručních kontrol. Odesílání agregovaných systémových hodnot v `AgentFrame` povoluje Orchestrátor volbou `AgentSession.AcceptInfrastructure`. Volitelná pole zachovávají kompatibilitu při postupném nasazení.

## Herní server od 0.5.3

[RealmPanel](../src/4OpenAdmin.Avalonia/Features/Servers/RealmPanel.cs) spojuje existující snímek monitoringu s výstupem rozhraní IRealmReader. [RealmReader](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/RealmReader.cs) čte agregované počty a přiřazení map mimo smyčku řízení služeb. Dotaz GetRealm používá stávající autentizovaný kanál a vyhodnocení práv. Volitelné pole Channels v registraci mapy pochází z rozšíření CHN1. Formát přidává po každé registraci 32 bajtů s bity kanálů 0 až 255, od nejnižšího bitu prvního bajtu. Prázdný seznam a chybějící údaj mají odlišný význam. [Nastavení a omezení](HERNI-SERVER.md).

## Monitoring instance od 0.5.2

Hostitel po ověření mTLS předá agentovi s `SupportsInventory` seznam GUID a místních adres. Agent čte přes lokální socket nejvýše osm stavů současně. Na dávku má 1,5 sekundy. Chybnou nebo chybějící odpověď označí jako neznámou. [AgentSessions](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentSessions.cs) ověří úplnost, identitu, čas a pořadí celé dávky před obnovou platnosti relace. Starší protějšek zachová měření Patch.

[InstanceMonitoring](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/InstanceMonitoring.cs) spojí stav kontejneru s přímým kanálem CT podle explicitní trasy. Registraci Mapy čte z posledního platného hlášení jejího Worldu. `Telemetry.AgentServices` obsahuje výsledky pro jednotlivé procesy, `Telemetry.Agent` zachovává původní pohled na Patch. Při změně viditelných skupin se obnoví celý snímek. `GetAgentDiagnostics` doplní k povoleným službám měření pro Dohled agenta.

## Registr instancí od 0.5.1

`InstanceRegistry` při inicializaci a při startu hostitele s agenty v jediné transakci porovná definice s `AgentInstances` a `AgentInstanceServices`. Identitu instance určuje GUID `NodeId`, každá služba má vlastní trvalé GUID a lokální adresu složenou z typu, skupiny a čísla. `WorldId` na Mapě odkazuje na GUID ve stejné instanci a skupině. Číslo CT trasy `PatchServerId` dále slouží původním vazbám a profilu. Vazba na certifikát a její revize jsou oddělené od revize seznamu služeb.

Při spojení dvou komponent 0.5.1 dostane agent v odpovědi na `Open` identitu instance, prostředí, revizi a GUID místního Patch. Při hlášení je potvrdí. Hostitel zahodí relaci při změně přiřazení. Při komunikaci se starší stranou chybí toto dodatečné ověření, pořád platí mTLS, vazba na certifikát, kontrola relace a pořadí zpráv.

`GetAgentDiagnostics` má volitelný výsledek `Instance` s přehledem aktivních registrací podle oprávnění. Přístup k cizímu cíli neumožňuje zadání ID v dotazu. Cíl určuje otevřená relace. Metoda `GetSnapshot` posílá pouze sledované služby. `MonitoringSupported` označuje podporu měření, aktuální stav Patch se přijímá z hlášení agenta. Samotný zápis Mapy v registru nepotvrzuje běh ani živou registraci ve Worldu.

## Relace pro vybranou instanci od 0.5.0

[Konfigurace instancí](INSTANCES.md) zapíná samostatné relace. Klient předá `AgentTarget` z ověřeného profilu v `OpenSessionRequest.Target`. Pokud cíl chybí, odpověď `AgentSelectionRequired` vede k autentizovanému `ListAgentNodes` před otevřením relace. Výběr proběhne ve stávajícím okně. Klient kontroluje `OpenedSession.SelectedAgent` a při obnově trvá na shodě prostředí, GUID a ID služby.

`ControlHub` kontroluje oprávnění a instanci. `Sessions` oddělí rezervaci podle účtu a cíle. `AgentFleet` sdílí posluchač mTLS, každá instance má vlastní připojení agenta, kontroly a snímek s vlastním pořadím aktualizací. Přes tuto relaci lze získat snímek, ověřit spojení, číst diagnostiku a vyžádat kontrolu Patch. Následující popis plné správy platí pro původní režim bez seznamu instancí.

```mermaid
flowchart LR
    UI["4OpenAdmin.Avalonia"] --> Client["4OpenAdmin.Client"]
    Console["4OpenAdmin.Console"] --> Client
    Client -->|HTTPS| Auth["OpenIddict v FourOpen.Orchestrator.Host"]
    Client <-->|SignalR /admin/v2| Hub["ControlHub"]
    Hub -->|příkazy| Commands["Lokální handlery Wolverine"]
    Commands --> Planner["Výpočet a porovnání plánu"]
    Commands --> Mailbox["ControlMailbox"]
    Commands --> State["Databáze správy"]
    Mailbox --> Worker["ControlWorker"]
    Worker <--> Game["Herní služby a spravované procesy"]
    Worker --> Projection["Snímky a telemetrie"]
    Projection -->|nejnovější snímek| Publisher["SnapshotPublisher"]
    Publisher -->|ověření příjemců| State
    Publisher --> Hub
    Agent["4OpenAgent"] -->|mTLS /agents/v1| Registry["AgentSessions"]
    Registry --> Projection
```

Desktop a konzole jsou dva možné vstupy. Při přechodu mezi nimi se stejným účtem nejdřív ukončete předchozí relaci. Původní TCP klient a jeho adaptéry jsou popsány v [samostatné části dokumentace knihovny](../README.md#legacy-tcp-client-015-api).

## Provozní pravidla 0.2.2

- [SessionContext](../src/4OpenAdmin.Client/Monitoring/SessionContext.cs) spojuje generaci relace, epochu Orchestratoru a aktuálnost snímku. Přechod obsluhuje existující `Workspace.Tick`. [Bezpečnost](../src/4OpenAdmin.Avalonia/Features/Security/SecurityPanel.cs) vymaže soukromá pole a zablokuje akce. Při návratu živých dat pošle pro otevřenou stránku jeden dotaz `List`. Odpověď z dřívějšího otevření stránky se zahodí. Výsledky hledání zůstávají označené jako staré až do nového hledání.
- [ServiceIssueEvaluator](../src/4OpenAdmin.Client/Monitoring/ServiceIssueEvaluator.cs) vyhodnotí dostupnost, proces, uložení restartu a vazby. [Prezentace](../src/4OpenAdmin.Avalonia/Features/Services/ServiceAlerts.cs) doplní české pokyny podle oprávnění a případný dlouhodobý rozdíl počtu hráčů. Přehled počítá služby, zvoneček jednotlivé problémy. Dvě vazby se stejnou příčinou a cílem se sloučí. Odpojení po překročení limitu odezvy zvýší závažnost téhož výpadku. Obnovení potvrdí dvě různé odpovědi služby.
- [OperationImpactEvaluator](../src/4OpenAdmin.Client/Monitoring/OperationImpactEvaluator.cs) aktualizuje údaje v řádcích náhledu. Používá čas serveru a měření stejného spojení staré nejvýše pět sekund. Původní plán zůstane beze změny. Při ztrátě počtu nebo příchodu hráčů na prázdnou službu nabídne desktop obnovu náhledu. Nový plán vyžaduje samostatné potvrzení.
- [Společné pravidlo](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/OperationImpact.cs) pro `Stop` a `Restart` aplikuje [hostitel](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Planning/PlanGuard.cs) pro každý cíl vůči uloženému náhledu při přijetí a před zahájením zásahu. Při změně vrátí `TargetChanged`. Porovnání identity procesu a kontejneru, oprávnění i platnost plánu zůstávají v účinnosti.

## Od spuštění k prvnímu snímku

1. [DiscoveryOptions](../src/4OpenAdmin.Client/Discovery/DiscoveryOptions.cs) načte důvěryhodné profily. [ControlServerResolver](../src/4OpenAdmin.Client/Discovery/ControlServerResolver.cs) ověří server ještě před odesláním přihlašovacích údajů. Způsob nasazení profilů popisuje [DISCOVERY.md](../DISCOVERY.md).
2. Desktop přes [NativeLogin](../src/4OpenAdmin.Client/NativeLogin.cs) vyřídí přihlášení a případný druhý faktor přímo v Avalonii. Konzole používá systémový prohlížeč. Autorizační server a hub registruje [ControlHost](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/ControlHost.cs).
3. [AdminSessionV2](../src/4OpenAdmin.Client/AdminSessionV2.cs) zajišťuje spojení přes WebSocket, běžně s MessagePack. Po obnově spojení synchronizuje stav. API pro uživatelské operace a data popisují [sdílené kontrakty](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/).
4. [Workspace](../src/4OpenAdmin.Avalonia/Workspace.cs) čte přes `ReadMonitoring()` neměnný `MonitoringFrame`. Z jednoho snímku aktualizuje stav služeb i výpis terminálu. Konzole nevyžaduje samostatné dotazy pro adresář kanálů, přehled instance ani infrastrukturu.

### Obnova spojení na pozadí

Po ztrátě WebSocketu se [AdminSessionV2](../src/4OpenAdmin.Client/AdminSessionV2.cs) znovu připojuje na pozadí. Prvních deset sekund roste prodleva od půl sekundy do čtyř sekund. Pak činí pět sekund, po minutě patnáct a po pěti minutách třicet sekund. [Výpočet prodlevy](../src/4OpenAdmin.Client/Diagnostics/ConnectionHealth.cs) přidává 0 až 249 ms. Doba pokusu se do prodlevy nepočítá. Změna síťové adresy, návrat dostupnosti sítě, návrat po delší pauze časovače nebo tlačítko **Připojit ihned** mohou čekání zkrátit.

Klient kontroluje odezvu metodou `Probe` přibližně každých deset sekund a při zpoždění dat už po pěti sekundách. Na odpověď čeká nejvýše pět sekund. Po dalších 25 sekundách opakovaně neúspěšných kontrol vyvolá výměnu spojení. Když Orchestrator odpovídá a vázne pouze monitoring, klient si vyžádá nový snímek. Graf odezvy zahrnuje až půl hodiny měření. Historie uchovává posledních 128 událostí. Exportuje se jen typovaný záznam s časovými údaji, počty a kódy stavů.

Přístupový token klient obnovuje po 85 % jeho platnosti. Po návratu z nečinnosti znovu posoudí čas vypršení. Přechodná nedostupnost tokenové služby vede k dalšímu pokusu. Po úspěchu klient probudí čekající připojení nebo vymění aktivní WebSocket. Odhlášení, oznámení o ukončení relace nebo odmítnutí obnovovacího tokenu další pokusy zastaví.

Klient nejprve předá identifikátor původní relace a doklad pro její obnovení. [Orchestrator](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Security/Sessions.cs) drží po výpadku rezervaci 30 sekund. Jen při odpovědi `SessionExpired` může klient s platným přihlášením otevřít novou relaci téhož operátora. Hostitel znovu ověří oprávnění. Místní číslo generace roste i při nové relaci, aby staré náhledy pozbyly platnost.

Desktop při výpadku ponechá poslední data a zablokuje zásahy. Po připojení si vyžádá nový snímek a vyčká na živý monitoring. Smyčka nikdy neopakuje odeslané příkazy ani nevyvolává zásah do spojení herních služeb.

### Skupiny povolené pro zásahy

Toto rozšíření vzniklo při přípravě 0.1.11. Hostitel preview.9 při předání projektu ještě seznam skupin neposílal.

Při otevření i obnovení relace předává [Orchestrator](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Security/Sessions.cs) v poli `OpenedSession.AllowedServiceGroups` průnik skupin role a operátora. Prázdný seznam vylučuje všechny zápisy služeb. Každý seznam vylučuje globální AutoStart. Hodnota `null` znamená, že hostitel skupiny neomezil nebo pole ještě nepodporuje. Desktop v takovém případě vychází z práv k jednotlivým akcím.

Omezení zápisu ponechá skupiny v monitoringu. Desktop podle něj upraví doporučení, ovládání a kontrolu náhledu při potvrzení. [Hostitel](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/Commands.cs) vyhodnocuje aktuální pravidla nezávisle na klientovi. Změnu konfigurace během relace proto může uplatnit dřív, než ji po opětovném připojení zobrazí desktop.

## Jak číst stav služby

[Projection](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Projection.cs) jednou za sekundu pořídí kopii stavu přes ControlMailbox. Pravidla závislostí vyhodnotí mimo frontu řízení. [SnapshotBatch](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/SnapshotBatch.cs) vypočte změny a pořadí událostí podle stejného vstupu. Aktuální snímek je k dispozici i v době, kdy [SnapshotPublisher](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/SnapshotPublisher.cs) čeká na databázi nebo na odeslání předchozího měření.

Ve frontě může čekat jediný snímek. Novější měření nahradí starší. Při mezeře v pořadí změn služeb nebo AutoStart dostane klient pokyn `SnapshotRequired`. Stejné pravidlo platí pro odebrání služby a pro změnu číselníků. Prosté přeskočení telemetrie nevyvolá obnovu. Před publikací se znovu načtou oprávnění příjemců. Při chybě čtení se rozesílání pozastaví. Po návratu klienti načtou úplný stav. Pomalé spojení má vlastní limit 750 ms na dávku. Po překročení limitu se při následujícím úspěšném ověření obnoví jeho snímek.

[ServiceBinding](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/ServiceBinding.cs) uvádí zdroj stavu procesu, ovladač, podporované operace a u agenta identifikátor uzlu. Obnova CT je samostatná schopnost. Ovladač tím nezískává práva operátora. Starší klient dál čte `ControlMode` a `AgentObserved`. Nový klient při připojení ke staršímu serveru využije stejná pole. Hlášení jiného uzlu se nikdy nepřiřadí k pozorované službě s uvedenou identitou.

[ServiceMonitoring](../src/4OpenAdmin.Client/Monitoring/ServiceMonitoring.cs) spojuje data a rozlišuje následující hodnoty.

| Hodnota | Které chybě předchází |
|---|---|
| `Cursor.ServerEpoch` | Po restartu hostitele nepřiřadíme stará data službě se stejným ID v nové instanci. |
| `Cursor.Sequence` a `PolicyObservation.TopologySequence` | Doporučení se zobrazí jen pro odpovídající verzi topologie. |
| `MonitoringFrame.Generation` | Náhled vytvořený před změnou spojení klienta nemůže na novém spojení pokračovat. |
| `Service.LinkGeneration` a generace měření | Stará odpověď služby nepotvrdí zdraví nového spojení. |
| `MonitoringFrame.Source` | Jen `Live` dovoluje vyhodnotit údaje jako aktuální a připravit zásah. |

[MonitoringCoordinator](../src/4OpenAdmin.Client/Monitoring/MonitoringCoordinator.cs) sleduje čerstvost přenosu a cyklu Orchestratoru. Při zpoždění kolem pěti sekund může klient vyžádat obnovu. U jednotlivé služby nastane časový limit, až když od poslední platné odpovědi nebo od začátku spojení uplyne více než 60 sekund. Výpadek celého monitoringu proto nesmí vyvolat samostatný poplach pro každou službu.

[Vyhodnocení závislostí](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/ServicePolicies.cs) přidává k telemetrii doporučení. Zobrazení vychází z [kontraktu ServicePolicies](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/ServicePolicies.cs). Pokud starší hostitel vyhodnocení neposílá, základní monitoring dál funguje. Význam pravidel a příklady konfigurace uvádí [návod hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md).

### Globální služby od 0.2.4

Skupina 0 obsahuje Login, Patch a TLog. [FourOpen.Monitoring](../../../Servers/FourOpen.Monitoring/ControlMonitor.cs) otevírá samostatný port po inicializaci služby. Klientský port hry ani launcheru ke správě nepoužívá. Přijímá pouze certifikát role Control se známým otiskem. Orchestrator na spojení označeném `MonitorChannel` odesílá jen registraci, dotaz na stav a vymazání měření. Povolení akcí se ověřuje odděleně na serveru.

[Kontrakty V2](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/Contracts.cs) přidávají `Service.Activity`, `ServiceSample.Log` a `Telemetry.Host`. Výchozí režim `Players` zachovává starší klienty. Režim `Connections` používá pole `Sessions`, při náhledu zásahu `ServiceActionTarget.Connections`. Režim `LogEvents` používá statistiku od startu procesu. Za čtyřmi původními DWORDy v odpovědi TLogu následuje značka `LOG1` a dvě nezáporná čísla Int64. Chybějící nebo vadné rozšíření nevrací staré počty. V klientovi čtěte `MonitoringFrame.GlobalServices` společně s `Source` a `Host`. Pole hostitele je při spojení se starším serverem volitelné.

[DockerControl](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/DockerControl.cs) přiřazuje kontejner podle skupiny, typu, čísla instance, hostitele a názvu služby. Pomocný proces kontroluje povolené jméno, projekt, štítky a identitu konkrétního běhu. Orchestrator zůstává dostupný přes vlastní diagnostiku. Pro globální služby se neodvozuje vazba na restart Worldu.

### Registrace Mapy ve Worldu

[Mapa](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.Enter.cs) odesílá při připojení `MW_CONNECT_ACK` s číslem instance, typem služby a kanály. [World](../../../Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.cs) uloží relaci do `WorldState.Servers` pod složeným identifikátorem `WId`. Duplicitní registraci odmítne. Při odpojení odstraní záznam, jen pokud stále patří odpojené relaci.

Od preview.12 připojí Orchestrator za původní tick v `CT_SERVICEMONITOR_ACK` pro World značku `MAP1` (DWORD `0x3150414D`, little endian). [World](../../../Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.Control.cs) vrací v `CT_SERVICEMONITOR_REQ` původní čtyři DWORDy. Pouze na takto rozšířený dotaz připojí stejnou značku, počet Map (UInt16) a pro každou Mapu číslo instance (Byte), počet hlavních postav (UInt32) a generaci spojení Mapy s Worldem (Int64). Při přechodu mezi Mapami rozhoduje `MainId`. Součástí zprávy nejsou jména ani identifikátory hráčů.

[Orchestrator](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Core/Control/ControlService.Manager.cs) zahodí odpověď z nahrazeného spojení. Kontroluje délku, počet záznamů, jedinečnost instancí i generací a soulad s celkovými počty. V `ServiceSample.RegisteredMaps` znamená `null` chybějící či vadný seznam a `[]` potvrzený prázdný seznam. Starší World vrací pouze souhrny.

[Pravidlo aktuálnosti](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Contracts/WorldRegistration.cs) používá čas přijetí u Orchestratoru a dobu odezvy. Dotaz musí být starý nejvýše pět sekund a musí následovat po posledním připojení Worldu i Mapy k Orchestratoru. Generace spojení Orchestratoru s Worldem musí odpovídat měření. Číslo relace v řádku rozlišuje opakované registrace ve stejném procesu Worldu. Samo o sobě neurčuje identitu procesu Mapy.

[Detail závislostí](../src/4OpenAdmin.Avalonia/Features/Services/MapRegistrations.cs) páruje služby ve stejné skupině podle čísla instance. World ukáže i registrované Mapy mimo přehled Orchestratoru. `RequiresRegistration` je poradní. Bez této vazby vzniká upozornění jen u odpovídající běžící Mapy v jednoznačné skupině s jediným Worldem. Při ztrátě důkazu zůstává dřívější incident neověřený. Potvrzený návrat registrace jej vyřeší.

## Obnovení herní relace

Po navázání spojení s Worldem [Mapa](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.cs) ohlásí kanály a znovu zaregistruje hlavní ověřené postavy ve hře mimo probíhající teleport. Během registrace zachová živý stav na Mapě. Starší odpověď Worldu tak nepřepíše pohyb hráče a klient nedostane druhou inicializaci postavy.

Nový TClient při vstupu oznámí podporu návratu. Mapa mu vydá náhodný jednorázový token a do SQL uloží jeho otisk SHA-256. [Migrace 062](../../../Database/migrations/062_map_recovery.sql) při ztrátě spojení Mapy s Worldem umožní návrat na 90 sekund. Po tuto dobu je původní přihlášení zamčené (`bLocked = 254`). Procedura `TMapProof` ověří relaci, postavu, skupinu, server, kanál a adresu protistrany, spotřebuje token a uvolní zámek v jedné transakci. Dál platí běžné kontroly vstupu. Po návratu dostane klient nový token. Řádné odhlášení ukončí relaci a odstraní záznam.

[4OpenAdmin](../src/4OpenAdmin.Avalonia/Features/Services/PlayerCounts.cs) porovnává `Users` jediného Worldu se součtem `Users` všech Map ve skupině. Vyžaduje zdravé služby a živá měření stará nejvýše 5 sekund s rozestupem nejvýše 2 sekundy. Rozdíl musí potvrdit nová měření po alespoň 3 sekundách. Při změně spojení nebo generace monitoringu začíná pozorování znovu. Shodné počty samy o sobě nepotvrzují identitu hráčů.

## Ovládání kontejnerů v projektu 4open

[DockerControl](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/DockerControl.cs) načítá každou sekundu stav podporovaných kontejnerů. Při chybě nebo stáří výsledku alespoň pět sekund zablokuje spuštění, zastavení a restart. Stav kontejneru je oddělený od odezvy herní služby. Orchestrator používá režim `Docker` pro ověřený World a Mapu ve skupině 1 a pro Login, Patch a TLog ve skupině 0. Musí jít o první instanci bez místního procesu a bez vazby na agenta.

Náhled platí 30 sekund. [PlanGuard](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Planning/PlanGuard.cs) před provedením znovu porovná stav a identitu instance. [Pomocný proces](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Docker/Engine.cs) kontroluje jméno, štítky Compose a otisk ID, časů spuštění a ukončení a stavu. Zásah odešle na ověřené plné ID a znovu přečte výsledek. Změna instance vyžaduje nový náhled. Při ztrátě odpovědi ověřte aktuální stav a záznam operace, protože původní příkaz může stále probíhat.

Zastavení kontejneru Worldu nemění nastavení Mapy a neposílá jí žádný příkaz. Pravidla skupinového zastavení v následujícím příkladu platí pro místní procesy spravované Orchestratorem.

## Výpočet plánu od 0.3.3

Projekt `FourOpen.Orchestrator.Planning` závisí pouze na kontraktech. [ServicePlanner](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Planning/ServicePlanner.cs) nejprve vybere cíle podle topologie a vazby služby. Řídicí fronta ověří jejich dostupnost a zkopíruje měření pouze pro vybrané členy. Pro běžný náhled pak proběhne výpočet nad neměnnými daty mimo frontu. Čas a ID plánu jsou vstupem výpočtu. Pozdější změna procesu nebo spojení tak nemůže přepsat dříve zobrazený náhled.

Při potvrzení a před provedením se stav získá znovu. Porovnává se epocha, revize AutoStart, rozsah, identita každé instance, generace CT, stav procesu a uložený záměr restartu. Změna počtu hráčů či spojení se posuzuje odděleně podle pravidel dopadu. Čerstvé měření musí patřit aktuální generaci CT. Chybný plán s cíli v různých skupinách hostitel odmítne. Pro celočíselné ID 0 je vyhrazena globální akce AutoStart.

Poslední kontrola a předání akce [ovladači](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/ServiceExecution.cs) sdílejí jediný krok řídicí fronty. Trvalý zápis zahájení v SQL zůstává před tímto krokem. Zásah se po pádu automaticky neopakuje.

## Ukázka zásahu při zastavení Worldu

1. [Workspace.Actions](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Actions.cs) předá typ akce a ID služby přes [IServiceManagement](../src/4OpenAdmin.Client/IServiceManagement.cs). [ControlHub](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/ControlHub.cs) kontroluje oprávnění a předá požadavek handleru. [ServicePlanReader](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/ServicePlans.cs) sestaví snímek cílů. Správce vidí, který proces se zastaví a kterým členům skupiny se vypne automatický restart.
2. `PlanId` označuje jednorázový náhled na původním spojení s platností 30 sekund. Změna vybraného cíle či relevantního stavu náhled zneplatní. Pouhé přeřazení řádků musí ponechat stejný cíl.
3. Po potvrzení [Workspace.Reports](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Reports.cs) vytvoří `OperationId`. [ServiceJournal](../src/4OpenAdmin.Client/Monitoring/ServiceJournal.cs) uchová ID odděleně podle hostitele a účtu. Selže-li místní zápis, klient příkaz neodešle.
4. Server prověří platnost plánu. Konečné porovnání se stavem služby a zahájení zásahu proběhnou v jednom volání přes `ControlMailbox`. [FourOpen.Orchestrator.Operations](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/) zpracuje výsledek. Samotné přijetí příkazu ještě nedokládá změnu stavu procesu.
5. Pokud se odpověď ztratí, klient podle původního `OperationId` dohledá výsledek. Při `Partial` otevřete zprávu o jednotlivých krocích. Pokud se zastavení podařilo a selhalo pouze uložení restartu Mapy, nový náhled má znovu uložit aktuální hodnotu této Mapy. Zastavení Worldu se neopakuje.

## Kde hledat příčinu chyby

| Projev | Výchozí soubory | Regresní test |
|---|---|---|
| Služba je po opětovném připojení předčasně zelená | [Hodnocení odpovědi](../src/4OpenAdmin.Client/Monitoring/ServiceMonitoring.cs) a [provozní stav](../src/4OpenAdmin.Avalonia/Features/Services/ServicePresentation.cs) | [ServiceMonitoringTests](../tests/4OpenAdmin.Client.Tests/ServiceMonitoringTests.cs) |
| Po seřazení se změnil cíl | [Seznam a výběr](../src/4OpenAdmin.Avalonia/Features/Services/ServicesViewModel.cs), [řazení](../src/4OpenAdmin.Avalonia/Features/Services/ServiceOrdering.cs) | [ServiceOrderingTests](../tests/4OpenAdmin.Avalonia.Tests/ServiceOrderingTests.cs) |
| Problém po přečtení zmizel | [Hlášky přehledu](../src/4OpenAdmin.Avalonia/Features/Services/ServiceAlerts.cs), [zvoneček](../src/4OpenAdmin.Avalonia/Features/Notifications/NotificationCenter.cs) | [ServiceAlertTests](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs) a [NotificationTests](../tests/4OpenAdmin.Avalonia.Tests/NotificationTests.cs) |
| Vazba vede na jinou službu | [Graf](../src/4OpenAdmin.Avalonia/Features/Services/ServiceGraph.cs), [detail](../src/4OpenAdmin.Avalonia/Features/Services/ServiceDiagnostics.cs) | [ServicePresentationTests](../tests/4OpenAdmin.Avalonia.Tests/ServicePresentationTests.cs) a [ServicePolicyTests](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/ServicePolicyTests.cs) |
| Chybí výsledek starší operace | [Modul Operace](../src/4OpenAdmin.Avalonia/Features/Operations/), [dotazy serveru](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/HistoryReader.cs) | [HistoryTests](../tests/4OpenAdmin.Avalonia.Tests/HistoryTests.cs) |

Časová osa v detailu uchovává nejvýše 30 pozorovaných změn v paměti. Grafy používají až 720 vzorků na službu. Historie vlastních zásahů a audit jsou samostatné dotazy na server s rozdílnými oprávněními. Pro ověření dřívějšího zásahu použijte serverový výsledek a porovnejte jej s aktuálním stavem služby.

## Pozorování vzdálené služby

Volitelný [4OpenAgent](../../../Servers/4OpenAgent/README.md) posílá přes mTLS na `/agents/v1` úplný snímek procesu Patch. Hostitel v `Agents/AgentSessions.cs` ověřuje schválenou vazbu, revizi, číslo relace a pořadí snímků. `Projection` čte poslední pozorování z paměti. `Telemetry.Agent` a `Service.AgentObserved` jsou doplňkové údaje v API v2. Klient pracuje odděleně se stavem procesu a odpovědí CT. Zpožděný snímek, výpadek agenta ani nedostupný Docker neznamenají zastavení služby. `ServicePlans` odmítá zásahy nad tímto cílem i při volání mimo desktop.

## Rezervace a kroky od 0.4.0

[Commands](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/Commands.cs) při potvrzení zveřejní dočasnou blokaci pro AutoStart před poslední kontrolou ve frontě řídicího vlákna. Probíhající průchod časovače tak musí skončit před touto kontrolou. Jedna transakce uloží přijetí, audit, plán s [ID kroků](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Operations/ServiceSteps.cs), historii, práci a [rezervace](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Persistence/ServiceReservation.cs). Globální změna AutoStart drží výhradní přístup do uložení revize a oznámení. Nevytváří samostatnou práci.

Jediný vykonavatel ověří vlastníka a přesný rozsah, oprávnění, epochu, čas, kroky a živý stav. Před účinkem uloží příznak zahájení. Výsledek, odstranění práce a uvolnění zdrojů zapíše společně. Při nejistém potvrzení SQL zůstane časovač omezený do nového čtení. Po restartu se blokace načtou před prvním průchodem monitoringu. Zahájená práce bez výsledku zůstane v historii jako `Unknown` a vyžaduje kontrolu. Nezahájený plán z minulé epochy se odmítne. Provozní postup popisuje [dokumentace hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md).

## Deník jednorázových kontrol od 0.4.1

[AgentProbes](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentProbes.cs) čte frontu odděleně od obnovy registru certifikátů. Po čerstvém hlášení schváleného uzlu zapíše stav `Issued`, identitu deníku a otisk [kroku](../../../Servers/4OpenOrchestrator/FourOpen.Agent.Contracts/PatchStep.cs) před první výzvou přes SignalR. Každý přechod uloží spolu s auditem. Při výpadku smí následovat jen dotaz `ReadStep`. Po změně spojení se použije nová epocha a relace. ID operace, kroku, prostředí, uzlu, deníku, revize schválení, cíl a mezní čas zůstávají stejné.

[PatchJournal](../../../Servers/4OpenAgent/FourOpen.Agent.Worker/PatchJournal.cs) trvale založí řádek SQLite před měřením a výsledek potvrdí před odpovědí. Stejné ID kroku a jiný obsah vrátí konflikt. Záznam bez výsledku vrátí neurčitý stav. Kód `ReadStep` nemá přístup k ovladači. Jednorázové výsledky jsou oddělené od průběžného monitoringu i ruční správy služeb.

## Diagnostika vzdáleného Patch od 0.4.2

[AgentPanel](../src/4OpenAdmin.Avalonia/Features/Agents/AgentPanel.cs) je aktivní jen na stránce Instance při aktuálním spojení. [IAgentDiagnostics](../src/4OpenAdmin.Client/IAgentDiagnostics.cs) rozšiřuje stávající relaci v2. Volitelný příznak `SupportsAgentDiagnostics` při otevření relace zajistí kompatibilitu se staršími hostiteli. Přehled se načítá zhruba po deseti sekundách, při rozpracované kontrole po dvou. Po odpojení zahodí panel data a zruší načítání. Po návratu do stejné relace může dohledat původní kontrolu. Odhlášení vymaže i její ID.

[AgentProbes](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentDiagnostics.cs) vrací posledních 20 záznamů pro nakonfigurované prostředí a uzel. Dotaz s ID zahrne zvlášť i starší shodu. Odpověď neobsahuje otisk certifikátu, identitu deníku ani identifikátor instance procesu. Server před zařazením ověřuje cílový uzel, revizi schválení, čerstvost hlášení, stav deníku a rozpracované kontroly. Identita deníku se porovnává s dříve vydanými kroky ve stejné revizi schválení. První kontrolu nelze s předchozím deníkem porovnat.

Testy [AgentPanelTests](../tests/4OpenAdmin.Avalonia.Tests/AgentPanelTests.cs) používají simulovanou relaci. [AgentDiagnosticsTests](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host.Tests/AgentDiagnosticsTests.cs) ověřují oprávnění a přes skutečnou relaci hostitele i přijetí žádosti, opakované čtení, audit a odpojení simulovaného agenta.

## Obnova uzlu a výměna certifikátu od 0.4.3

[AgentSessions.Rotate](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Agents/AgentSessions.cs) v transakci s izolací Serializable porovná původní SHA-256, uzel, stav kontrol a identitu dříve použitého deníku. Změnu revize, otisku, vazby na deník a audit uloží společně. Další rotace zachovají vazbu i bez mezilehlého měření. [AgentBinding.Install](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Persistence/AgentBinding.cs) rozšíří existující tabulku o volitelné ID deníku. ID před první rotací se dál odvozuje z vydaných kroků. Kontrola identity při čtení diagnostiky i odeslání kroku používá stejnou metodu `JournalChanged`.

[AgentWorker](../../../Servers/4OpenAgent/FourOpen.Agent.Worker/AgentWorker.cs) načítá PFX při každém novém připojení. Když se původně nedostupný deník podaří otevřít, obnoví spojení a uvede jeho ID v novém pozdravu. [PatchJournal](../../../Servers/4OpenAgent/FourOpen.Agent.Worker/PatchJournal.cs) během obnovy používá výhradně režim otevření existující databáze. [Test izolovaného nasazení](../../../Servers/4OpenAgent/test_recovery.py) používá dvě instance runtime v privátní síti Dockeru a porovnává uložená ID kroků po pádu a obnově.
