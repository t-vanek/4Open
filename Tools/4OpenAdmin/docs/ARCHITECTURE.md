# Architektura 4OpenAdmin a TControl v2

[První spuštění](README.md) · [Důvody rozhodnutí](DECISIONS.md) · [Plán vývoje](ROADMAP.md)

Tento popis vychází z desktopu 0.1.10 a hostitele preview.9. Uživatel ovládá služby přes Avalonia UI. Klient udržuje relaci a sestavuje snímky. O oprávněních, platnosti náhledu a provedení zásahu rozhoduje TControl.Host.

```mermaid
flowchart LR
    UI["4OpenAdmin.Avalonia"] --> Client["4OpenAdmin.Client"]
    Console["4OpenAdmin.Console"] --> Client
    Client -->|HTTPS| Auth["OpenIddict v TControl.Host"]
    Client <-->|SignalR /admin/v2| Hub["ControlHub"]
    Hub -->|příkazy| Commands["Lokální handlery Wolverine"]
    Commands --> Mailbox["ControlMailbox"]
    Commands --> State["Databáze správy"]
    Mailbox --> Worker["ControlWorker"]
    Worker <--> Game["Herní služby a spravované procesy"]
    Worker --> Projection["Snímky a telemetrie"]
    Projection --> Hub
```

Desktop a konzole jsou dva možné vstupy. Při přechodu mezi nimi se stejným účtem nejdřív ukončete předchozí relaci. Původní TCP klient a jeho adaptéry jsou popsány v [samostatné části dokumentace knihovny](../README.md#legacy-tcp-client-015-api).

## Od spuštění k prvnímu snímku

1. [DiscoveryOptions](../src/4OpenAdmin.Client/Discovery/DiscoveryOptions.cs) načte důvěryhodné profily. [ControlServerResolver](../src/4OpenAdmin.Client/Discovery/ControlServerResolver.cs) ověří server ještě před odesláním přihlašovacích údajů. Způsob nasazení profilů popisuje [DISCOVERY.md](../DISCOVERY.md).
2. Desktop přes [NativeLogin](../src/4OpenAdmin.Client/NativeLogin.cs) vyřídí přihlášení a případný druhý faktor přímo v Avalonii. Konzole používá systémový prohlížeč. Autorizační server a hub registruje [ControlHost](../../../Servers/TControlSvr.Net/TControl.Host/ControlHost.cs).
3. [AdminSessionV2](../src/4OpenAdmin.Client/AdminSessionV2.cs) zajišťuje spojení přes WebSocket, běžně s MessagePack. Po obnově spojení synchronizuje stav. API pro uživatelské operace a data popisují [sdílené kontrakty](../../../Servers/TControlSvr.Net/TControl.Contracts/).
4. [Workspace](../src/4OpenAdmin.Avalonia/Workspace.cs) čte přes `ReadMonitoring()` neměnný `MonitoringFrame`. Z jednoho snímku aktualizuje přehled a výběr. Detail služby, topologie i zvoneček využívají stávající relaci.

### Obnova spojení na pozadí

Po ztrátě WebSocketu se [AdminSessionV2](../src/4OpenAdmin.Client/AdminSessionV2.cs) znovu připojuje na pozadí. Prvních deset sekund roste prodleva od půl sekundy do čtyř sekund. Pak činí pět sekund, po minutě patnáct a po pěti minutách třicet sekund. [Výpočet prodlevy](../src/4OpenAdmin.Client/Diagnostics/ConnectionHealth.cs) přidává 0 až 249 ms. Doba pokusu se do prodlevy nepočítá. Změna síťové adresy, návrat dostupnosti sítě, návrat po delší pauze časovače nebo tlačítko **Připojit ihned** mohou čekání zkrátit.

Klient kontroluje odezvu metodou `Probe` přibližně každých deset sekund a při zpoždění dat už po pěti sekundách. Na odpověď čeká nejvýše pět sekund. Po dalších 25 sekundách opakovaně neúspěšných kontrol vyvolá výměnu spojení. Když TControl odpovídá a vázne pouze monitoring, klient si vyžádá nový snímek. Graf odezvy zahrnuje až půl hodiny měření. Historie uchovává posledních 128 událostí. Exportuje se jen typovaný záznam s časovými údaji, počty a kódy stavů.

Přístupový token klient obnovuje po 85 % jeho platnosti. Po návratu z nečinnosti znovu posoudí čas vypršení. Přechodná nedostupnost tokenové služby vede k dalšímu pokusu. Po úspěchu klient probudí čekající připojení nebo vymění aktivní WebSocket. Odhlášení, oznámení o ukončení relace nebo odmítnutí obnovovacího tokenu další pokusy zastaví.

Klient nejprve předá identifikátor původní relace a doklad pro její obnovení. [TControl](../../../Servers/TControlSvr.Net/TControl.Security/Sessions.cs) drží po výpadku rezervaci 30 sekund. Jen při odpovědi `SessionExpired` může klient s platným přihlášením otevřít novou relaci téhož operátora. Hostitel znovu ověří oprávnění. Místní číslo generace roste i při nové relaci, aby staré náhledy pozbyly platnost.

Desktop při výpadku ponechá poslední data a zablokuje zásahy. Po připojení si vyžádá nový snímek a vyčká na živý monitoring. Smyčka nikdy neopakuje odeslané příkazy ani nevyvolává zásah do spojení herních služeb.

### Skupiny povolené pro zásahy

Toto rozšíření vzniklo při přípravě 0.1.11. Hostitel preview.9 při předání projektu ještě seznam skupin neposílal.

Při otevření i obnovení relace předává [TControl](../../../Servers/TControlSvr.Net/TControl.Security/Sessions.cs) v poli `OpenedSession.AllowedServiceGroups` průnik skupin role a operátora. Prázdný seznam vylučuje všechny zápisy služeb. Každý seznam vylučuje globální AutoStart. Hodnota `null` znamená, že hostitel skupiny neomezil nebo pole ještě nepodporuje. Desktop v takovém případě vychází z práv k jednotlivým akcím.

Omezení zápisu ponechá skupiny v monitoringu. Desktop podle něj upraví doporučení, ovládání a kontrolu náhledu při potvrzení. [Hostitel](../../../Servers/TControlSvr.Net/TControl.Operations/Commands.cs) vyhodnocuje aktuální pravidla nezávisle na klientovi. Změnu konfigurace během relace proto může uplatnit dřív, než ji po opětovném připojení zobrazí desktop.

## Jak číst stav služby

[Projection](../../../Servers/TControlSvr.Net/TControl.Host/Projection.cs) publikuje informace o topologii a měřeních. [ServiceMonitoring](../src/4OpenAdmin.Client/Monitoring/ServiceMonitoring.cs) spojuje data a rozlišuje následující hodnoty.

| Hodnota | Které chybě předchází |
|---|---|
| `Cursor.ServerEpoch` | Po restartu hostitele nepřiřadíme stará data službě se stejným ID v nové instanci. |
| `Cursor.Sequence` a `PolicyObservation.TopologySequence` | Doporučení se zobrazí jen pro odpovídající verzi topologie. |
| `MonitoringFrame.Generation` | Náhled vytvořený před změnou spojení klienta nemůže na novém spojení pokračovat. |
| `Service.LinkGeneration` a generace měření | Stará odpověď služby nepotvrdí zdraví nového spojení. |
| `MonitoringFrame.Source` | Jen `Live` dovoluje vyhodnotit údaje jako aktuální a připravit zásah. |

[MonitoringCoordinator](../src/4OpenAdmin.Client/Monitoring/MonitoringCoordinator.cs) sleduje čerstvost přenosu a cyklu TControlu. Při zpoždění kolem pěti sekund může klient vyžádat obnovu. U jednotlivé služby nastane časový limit, až když od poslední platné odpovědi nebo od začátku spojení uplyne více než 60 sekund. Výpadek celého monitoringu proto nesmí vyvolat samostatný poplach pro každou službu.

[Vyhodnocení závislostí](../../../Servers/TControlSvr.Net/TControl.Host/ServicePolicies.cs) přidává k telemetrii doporučení. Zobrazení vychází z [kontraktu ServicePolicies](../../../Servers/TControlSvr.Net/TControl.Contracts/ServicePolicies.cs). Pokud starší hostitel vyhodnocení neposílá, základní monitoring dál funguje. Význam pravidel a příklady konfigurace uvádí [návod hostitele](../../../Servers/TControlSvr.Net/TControl.Host/README.md).

### Registrace Mapy ve Worldu

[Mapa](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.Enter.cs) odesílá při připojení `MW_CONNECT_ACK` s číslem instance, typem služby a kanály. [World](../../../Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.cs) uloží relaci do `WorldState.Servers` pod složeným identifikátorem `WId`. Duplicitní registraci odmítne. Při odpojení odstraní záznam, jen pokud stále patří odpojené relaci.

[Odpověď Worldu](../../../Servers/TWorldSvr.Net/TWorld.Server/World/WorldService.Control.cs) na dotaz monitoringu předává v poli `Sessions` počet záznamů v tomto slovníku. Jednotlivé identifikátory chybějí. [TControl](../../../Servers/TControlSvr.Net/TControl.Server/Control/ControlService.Manager.cs) zahodí odpověď z nahrazeného spojení a k měření přiřadí generaci vlastního spojení s Worldem. Tato generace popisuje jinou relaci než připojení Mapy k Worldu.

[Detail závislostí](../src/4OpenAdmin.Avalonia/Features/Services/ServiceDiagnostics.cs) ukazuje počet a čas měření u Worldů ze stejné skupiny. Při změně připojení čeká na čerstvé měření. Údaj slouží pouze k diagnostice. Stav `RequiresRegistration` se z počtu spojení neodvozuje.

## Obnovení herní relace

Po navázání spojení s Worldem [Mapa](../../../Servers/TMapSvr.Net/TMap.Server/Map/MapService.cs) ohlásí kanály a znovu zaregistruje hlavní ověřené postavy ve hře mimo probíhající teleport. Během registrace zachová živý stav na Mapě. Starší odpověď Worldu tak nepřepíše pohyb hráče a klient nedostane druhou inicializaci postavy.

Nový TClient při vstupu oznámí podporu návratu. Mapa mu vydá náhodný jednorázový token a do SQL uloží jeho otisk SHA-256. [Migrace 062](../../../Database/migrations/062_map_recovery.sql) při ztrátě spojení Mapy s Worldem umožní návrat na 90 sekund. Po tuto dobu je původní přihlášení zamčené (`bLocked = 254`). Procedura `TMapProof` ověří relaci, postavu, skupinu, server, kanál a adresu protistrany, spotřebuje token a uvolní zámek v jedné transakci. Dál platí běžné kontroly vstupu. Po návratu dostane klient nový token. Řádné odhlášení ukončí relaci a odstraní záznam.

[4OpenAdmin](../src/4OpenAdmin.Avalonia/Features/Services/PlayerCounts.cs) porovnává `Users` jediného Worldu se součtem `Users` všech Map ve skupině. Vyžaduje zdravé služby a živá měření stará nejvýše 5 sekund s rozestupem nejvýše 2 sekundy. Rozdíl musí potvrdit nová měření po alespoň 3 sekundách. Při změně spojení nebo generace monitoringu začíná pozorování znovu. Shodné počty samy o sobě nepotvrzují identitu hráčů.

## Ovládání kontejnerů v projektu 4open

[DockerControl](../../../Servers/TControlSvr.Net/TControl.Operations/DockerControl.cs) načítá každou sekundu stav obou kontejnerů. Při chybě nebo stáří výsledku alespoň pět sekund zablokuje spuštění, zastavení a restart. Stav kontejneru je oddělený od odezvy herní služby. TControl používá režim `Docker` pouze pro nakonfigurovaný World a Mapu ve skupině 1 s instancí 1 bez místního procesu.

Náhled platí 30 sekund. [ServicePlans](../../../Servers/TControlSvr.Net/TControl.Operations/ServicePlans.cs) před provedením znovu porovná stav a identitu instance. [Pomocný proces](../../../Servers/TControlSvr.Net/TControl.Docker/Engine.cs) kontroluje jméno, štítky Compose a otisk ID, časů spuštění a ukončení a stavu. Zásah odešle na ověřené plné ID a znovu přečte výsledek. Změna instance vyžaduje nový náhled. Při ztrátě odpovědi ověřte aktuální stav a záznam operace, protože původní příkaz může stále probíhat.

Zastavení kontejneru Worldu nemění nastavení Mapy a neposílá jí žádný příkaz. Pravidla skupinového zastavení v následujícím příkladu platí pro místní procesy spravované TControlem.

## Ukázka zásahu při zastavení Worldu

1. [Workspace.Actions](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Actions.cs) předá typ akce a ID služby přes [IServiceManagement](../src/4OpenAdmin.Client/IServiceManagement.cs). [ControlHub](../../../Servers/TControlSvr.Net/TControl.Host/ControlHub.cs) kontroluje oprávnění a předá požadavek handleru. [ServicePlans](../../../Servers/TControlSvr.Net/TControl.Operations/ServicePlans.cs) sestaví snímek cílů. Správce vidí, který proces se zastaví a kterým členům skupiny se vypne automatický restart.
2. `PlanId` označuje jednorázový náhled na původním spojení s platností 30 sekund. Změna vybraného cíle či relevantního stavu náhled zneplatní. Pouhé přeřazení řádků musí ponechat stejný cíl.
3. Po potvrzení [Workspace.Reports](../src/4OpenAdmin.Avalonia/Features/Services/Workspace.Reports.cs) vytvoří `OperationId`. [ServiceJournal](../src/4OpenAdmin.Avalonia/Features/Services/ServiceJournal.cs) uchová ID odděleně podle hostitele a účtu. Selže-li místní zápis, klient příkaz neodešle.
4. Server prověří platnost plánu. Konečné porovnání se stavem služby a zahájení zásahu proběhnou v jednom volání přes `ControlMailbox`. [TControl.Operations](../../../Servers/TControlSvr.Net/TControl.Operations/) zpracuje výsledek. Samotné přijetí příkazu ještě nedokládá změnu stavu procesu.
5. Pokud se odpověď ztratí, klient podle původního `OperationId` dohledá výsledek. Při `Partial` otevřete zprávu o jednotlivých krocích. Pokud se zastavení podařilo a selhalo pouze uložení restartu Mapy, nový náhled má znovu uložit aktuální hodnotu této Mapy. Zastavení Worldu se neopakuje.

## Kde hledat příčinu chyby

| Projev | Výchozí soubory | Regresní test |
|---|---|---|
| Služba je po opětovném připojení předčasně zelená | [Hodnocení odpovědi](../src/4OpenAdmin.Client/Monitoring/ServiceMonitoring.cs) a [provozní stav](../src/4OpenAdmin.Avalonia/Features/Services/ServicePresentation.cs) | [ServiceMonitoringTests](../tests/4OpenAdmin.Client.Tests/ServiceMonitoringTests.cs) |
| Po seřazení se změnil cíl | [Seznam a výběr](../src/4OpenAdmin.Avalonia/Features/Services/ServicesViewModel.cs), [řazení](../src/4OpenAdmin.Avalonia/Features/Services/ServiceOrdering.cs) | [ServiceOrderingTests](../tests/4OpenAdmin.Avalonia.Tests/ServiceOrderingTests.cs) |
| Problém po přečtení zmizel | [Hlášky přehledu](../src/4OpenAdmin.Avalonia/Features/Services/ServiceAlerts.cs), [zvoneček](../src/4OpenAdmin.Avalonia/Features/Notifications/NotificationCenter.cs) | [ServiceAlertTests](../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs) a [NotificationTests](../tests/4OpenAdmin.Avalonia.Tests/NotificationTests.cs) |
| Vazba vede na jinou službu | [Graf](../src/4OpenAdmin.Avalonia/Features/Services/ServiceGraph.cs), [detail](../src/4OpenAdmin.Avalonia/Features/Services/ServiceDiagnostics.cs) | [ServicePresentationTests](../tests/4OpenAdmin.Avalonia.Tests/ServicePresentationTests.cs) a [ServicePolicyTests](../../../Servers/TControlSvr.Net/TControl.Host.Tests/ServicePolicyTests.cs) |
| Chybí výsledek starší operace | [Modul Operace](../src/4OpenAdmin.Avalonia/Features/Operations/), [dotazy serveru](../../../Servers/TControlSvr.Net/TControl.Host/HistoryReader.cs) | [HistoryTests](../tests/4OpenAdmin.Avalonia.Tests/HistoryTests.cs) |

Časová osa v detailu uchovává nejvýše 30 pozorovaných změn v paměti. Grafy používají až 720 vzorků na službu. Historie vlastních zásahů a audit jsou samostatné dotazy na server s rozdílnými oprávněními. Pro ověření dřívějšího zásahu použijte serverový výsledek a porovnejte jej s aktuálním stavem služby.
