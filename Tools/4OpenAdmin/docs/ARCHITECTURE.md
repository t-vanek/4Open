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
