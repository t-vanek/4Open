# 4Open · Analýza pro programátora

**Revize 12 · stav kódu, místa zásahu a rizika**
[Návrh](Navrh.md) · [Plán](Plan.md) · [Zadání](Zadani.md)

První změnu otevři v `Servers/TMapSvr.Net/TMap.Server/Map/MapGrid.cs` společně s `TMap.Server.Tests/GridTests.cs` a `MovementChatTests.cs`. Začni testy na původní implementaci. První změna je výpočet mřížky a viditelnosti. Přepis všech 108 souborů s částmi `MapService` v jednom kroku by znemožnil odlišit změnu pravidla od změny architektury.

<a id="a1"></a>

## A1 · Podklady a hranice závěrů

Kontrolována pracovní kopie nad `0e375041173b43e648f84506960a9ef31ada6f28`. Před vytvořením sady dokumentů vykazoval Git 59 položek změn. Patří mezi ně pilot distribuce, údržba, editor a upravený MapWorker. Samotné stažení uvedeného commitu je nemusí obsahovat. Před prací zaznamenej pracovní stav a zpřístupni týmu i pilot. Následující cesty jsou relativní ke kořeni repozitáře. Uvedené metody a testy byly identifikovány statickou kontrolou. Jejich přítomnost neprokazuje, že už prošly.

| Zdroj | Proč na něm záleží |
|---|---|
| `AGENTS.md`, `Gameforge/target.json`, `Gameforge/reference.json`, `Gameforge/baseline-readiness.json` | Pořadí důkazů, připnutý klient, neúplná herní shoda. Chybějící údaje o spawnech, postupu, parametrech a pravděpodobnostech nedoplňovat odhadem. |
| `deploy/distributed/README.md`, `4Open-architektura.md` v témže adresáři | První dokument popisuje pilot. Druhý obsahuje i návrhy párování, adresáře a přechodu protokolů. |
| `Tools/4OpenAdmin/docs/README.md`, `ARCHITECTURE.md`, `DECISIONS.md`, `ROADMAP.md` | Před úpravou klienta nebo integrace projít lokální postup, trasu požadavku, přijatá rozhodnutí a rozdíl proti předané revizi. |
| `Servers/TMapSvr.Net/PORT_STATUS.md`, `Servers/TWorldSvr.Net/PORT_STATUS.md` | Pomoc s dohledáním přenesených a chybějících cest. Rozhodující jsou konkrétní vstupy, testy a klient. |
| `Database/restore.sql` a `Database/migrations` | Podklady pro identitu databází a opravy. Úplné skutečné schéma, procedury v zálohách a objem řádků musí ověřit správce na kopii. |

Před každou úpravou existujícího .NET kódu projít historii, příslušné diffy, blame i testy. Například `git blame` spojuje začátek `MapGrid.Relocate` s `34a9afe`. Změna `0069951` převedla u přivolaných objektů klíč z `m.Id` na `m.Key`. Návrat k prostému číslu by porušil rozlišení typů. Prověřit i `87e3126` a `6b78161`. Původní C++ a SQL jsou vodítkem k implementaci. Při rozporu s C# zdokumentovat reprodukci a silnější důkaz.

<a id="a2"></a>

## A2 · První změna ve zdrojích

Následující cesty začínají v `Servers/TMapSvr.Net/`. Všechny položky ve sloupci návrhu jsou budoucí práce.

| Současný vstup | Pozorované chování | Doporučený zásah |
|---|---|---|
| `TMap.Server/Map/MapService.Movement.cs`, `RelocateAndExchangeView` | Zapíše souřadnice na Character před voláním MapState. Původní buňka je u ClientSession. | Zachytit starý klíč před změnou. Starou pozici pro budoucí událost zachytit před přepsáním. Zachovat validaci, pořadí a typové příznaky paketů. |
| `Map/MapState.cs` v TMap.Server | Mřížky dle dvojice kanál a mapa. Hráč využívá mřížku relace. Cesty monstra a přivolané bytosti hledají mřížku podle vlastního kanálu a mapy. | Zachovat chování při chybějící mřížce. Rozšíření o instanci mapy provést zvlášť před distribuovaným směrováním. |
| `MapGrid.cs`, `Relocate` | Změnu okolí počítá pro hráče, monstra, vyvolané objekty, spínače a brány. Z dosavadního výhledu získává seznam před přesunem mezi buňkami. | Vytáhnout čistou geometrii a uspořádaný rozdíl. Ponechat obsazení buněk, změny členství a klientské odkazy v adaptéru. |
| `MapService.MonMove.cs` → `MapState.MoveMonster` → `MapGrid.MoveMonster` | Při pohybu uvnitř buňky mění pozici i při návratu `CellDiff.None`. Při přechodu počítá dotčené hráče. | Sdílet výpočet. Zachovat pořadí aktualizace pozice a pravidla řízení monstra. |
| `MapService.Recall.cs` → `MapState.MoveRecall` → `MapGrid.MoveRecall` | Typ a ID tvoří klíč. X a Z se aktualizují před větvením podle buňky. | Zahrnout vyvolanou bytost, společníka a umístěný objekt se shodným číslem. |
| `Neighbors`, `InView`, `NearView` a další dotazy v MapGrid | Různé zahrnutí vlastní relace. NearView filtruje XZ vzdálenost na druhou do 64² včetně. | Nepoužít jednotný kruhový dosah na celou viditelnost. Zkontrolovat přidání, odebrání, teleport, skok, blok, návrat do mapy i nehybné brány. |

**Doporučená hranice knihovny.** Přidat `Servers/FourOpen.Game/FourOpen.Game.csproj` pro `net10.0` bez odkazu na server, SQL a přenos. Připojit do `TMapSvr.slnx`, společného `Servers/Servers.Net.slnx`, `TMap.Server.csproj` a podle testovacího uspořádání `TMap.Server.Tests.csproj`. V Dockerfile Mapy přidat projekt před restore a jeho zdroje před publish s kontextem `Servers`. V `Servers/.dockerignore` je výchozí zákaz `**`. Doplnit výjimky `!FourOpen.Game/` a `!FourOpen.Game/**`. Zkontrolovat všechny obrazy s přímým či tranzitivním odkazem.

Navržené podpisy pro diskusi o prvním diffu jsou níže. Záměrně nevyžadují přístup k živé mapě.

```csharp
public readonly record struct Cell(int X, int Z);
public readonly record struct Position(float X, float Y, float Z);

public interface ISpatialRules
{
    Cell Locate(Position position);
    uint Pack(Cell cell);
    int WriteNeighborhood(Cell center, Span<Cell> destination);
    void Diff<T>(IReadOnlyList<T> before, IReadOnlyList<T> after,
        IEqualityComparer<T> identity, List<T> entered, List<T> left);
}
```

Rozhraní ukazuje smlouvu. Pro první implementaci stačí statické metody. Ověřit kapacitu pro devět buněk, pořadí vnější smyčky Z a vnitřní X, přeskočení záporných sousedů a pořadí uvnitř původních kolekcí. Při rozdílu použít množiny pouze pro test členství. Výsledky řadit podle vstupních seznamů. U relací vyžadovat identitu konkrétního objektu. `CellDiff.None` je sdílená instance s kolekcemi. Nikdy do ní nepřidávat. U pohybu uvnitř buňky nealokovat seznamy sousedů.

<a id="a3"></a>

## A3 · Hodiny, provádění a stav

V `TMap.Server/MapWorker.cs` je `Channel.CreateUnbounded<BatchItem>` s jedním čtenářem. `BatchKind.Tick` volá `OnTimerAsync`, klientský paket volá `DispatchClientAsync`. `RunTimerAsync` vkládá časovač každou sekundu pomocí `TryWrite`. Prověřit všechna místa zápisu včetně událostí Worldu, odpojení, zastavení serveru a dokončení SQL. Pouhé nahrazení fronty omezenou může ztratit položku bez upozornění.

- Oddělit rezervované dokončení od běžného příjmu. Rezervace zahrnuje počet i bajty a uvolní se i po zrušení. Pokud není volná, odmítnout novou trvalou operaci před odesláním. Při plné běžné frontě pozastavit čtení z příslušného spojení nebo vrátit definovanou chybu. Kontrolovat návrat každého zápisu.
- Termíny evidovat mimo přeplnitelnou frontu běžných paketů. Pro souběh držet pořadí přijetí a plánovanou splatnost odděleně. Zajistit probuzení při přechodu prázdná → připravená, atomický nárok pracovníka a opakovanou kontrolu po uvolnění. Testovat souběh odesílatele s posledním čtením.
- `MapService.OnTimerAsync` posouvá `NowMs` po 1 000 ms s převodem na `uint`. Testovat přetečení a dlouhou prodlevu. Zachovat relativní pořadí výsledků databáze, respawnu, expirací, úkolů, spínačů, obnovy HP/MP, následků smrti, vyvolání, společníků, těl, plánované i průchodové AI a ukládání. Některé části čekají na poštu nebo aukce. Rozdělení na zahájení a dokončení vyžaduje nejprve popis blokovaných entit.
- `MapService.AI.cs` pracuje s `RoamNextMs`, řízením směru, časem a náhodou. Uložit pořadí rozhodnutí a náhodná data potřebná pro opakování. Během převodu nesmějí stará a nová smyčka obsloužit stejnou entitu.
- `MapShutdown.cs` a upravený MapWorker jsou součástí pilotu. Při vypínání nejprve uzavřít příjem, doběhnout přijaté operace a ověřit uložení. Časový limit sám neprokazuje čisté odstavení.

**Návrh interních kontraktů.** Region drží stav a poskytuje snímek pro čtení s verzí platnou pro konkrétní krok. Příkazy obsahují identitu operace a očekávanou verzi. Výsledky rozliší úspěch, odmítnutí, konflikt, nepřijetí při zahlcení a neznámý výsledek po odeslání. Hra nikdy nemění živé entity z pokračování databázové úlohy. Změna konkrétní komponenty má jedinou potvrzující cestu i během výměny modulu.

### Jak rozdělit kód bez zbytečných projektů

| Hranice | Doporučená podoba | Zakázaná závislost nebo nežádoucí účinek |
|---|---|---|
| Jádro | `FourOpen.Game` se složkami Entities, Components, Spatial a pravidly jednotlivých modulů | Přímé pakety, DbContext, Docker a odkazy na starý server |
| Běh simulace | Interní plánovač, fronty, vlastnictví, životní cyklus a přidělený pohled na entity | Živá entita předaná do SQL úlohy nebo mezi hostiteli |
| Služby | Programy běžící samostatně podle potřeby. První příklad Population lze nejprve spustit přímo v testovacím hostiteli. | Přímý zápis do cizího stavu podle pouhé znalosti adresy |
| Přenos | Verzované datové typy a adaptéry lokálního a síťového doručení | Serializace celého objektového grafu, zpětné volání na síťovém vlákně s přístupem k entitě |
| Persistence | Interní rozhraní příkazů, úložiště podle domény, mapování a samostatný migrátor | Přístup herního modulu k obecnému SQL nebo současný zápis do obou databází |
| Hostitel | Registrace konkrétních modulů, ověření práv, konfigurace, diagnostika a řízené zastavení | Povinný další proces pro každou knihovnu |

**Průchod nového modulu.** Přidat běžný .NET projekt nebo složku pro statický modul, typovanou zprávu a deklaraci oprávnění. Připravit validaci nastavení, podpis sestavení, test s řízenými hodinami a pravidla snímku. U dynamické sestavy ověřit, že přihlášený odběr, delegát ani časovač nedrží starý kontext po výměně. Samotné zavolání Unload nedokazuje uvolnění. U modulu s vlastním datovým modelem doplnit mapování, verzi a test převodu starších dat. Použít standardní sestavení a vydání schválené sady.

**První zpráva.** PopulationReporter po uzavření lokálního kroku změří počet aktivních hlavních postav. Připraví `population.region-sample` verze 1 s absolutním počtem a obálkou světa, skupiny, kanálu, mapy, instance, regionu, přiřazení, generace, pořadí a času. Hostitel ověří oprávnění. Při zahlcení může novější vzorek stejného zdroje a rozsahu nahradit starší. Příjemce zveřejní počet, pokrytí, stáří a stav. Služba potřebuje po restartu platný seznam očekávaných regionů. Do dat vzorku nepatří ID jednotlivých hráčů.

<a id="a4"></a>

## A4 · Hranice mezi službami

| Cesta v repozitáři | Současný základ | Mezery k pokrytí |
|---|---|---|
| `Servers/4OpenOrchestrator/FourOpen.Communication/Deployment.cs` a `Monitoring.cs` | Kontrakty pro inventář, cíle, generace, katalog, digesty a monitoring | Doplnit herní rozsah, verzi kontraktu a pořadí. Při osamostatnění knihovny zachovat reference všech služeb i Dockerfile. |
| `Servers/FourOpen.Monitoring/MonitorClient.cs` | Registrace Mapy nese počet hráčů, generaci a seznam kanálů | Z 80 hráčů a dvou kanálů neplyne 40 na každém. Reporter musí získat počet za konkrétní region z aktivních hlavních relací. |
| `Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/Infrastructure/` | Manifest, Endpoints, Fleet a Maintenance implementují část pilotu. Kontrola očekává `4open.io/v1` a `GameInstance`. | V2 načíst samostatným parserem a převést do plánu. Nikdy ignorovat nepodporované klíče, chybějící schopnosti ani neznámé role. Zachovat starý režim pro jiné cíle. |
| `Servers/4OpenAgent/FourOpen.Agent.Worker/DeploymentWorker.cs` a `Servers/4OpenOrchestrator/FourOpen.Orchestrator.Docker/` | Agent odesílá práci lokálnímu Controlleru. DeploymentEngine, DockerEvents a Replacement pracují s kontejnery. | Před rozšířením zkontrolovat ID, generaci, deadline, odvolání oprávnění, odmítnutí cizího kontejneru a chování při restartu v průběhu operace. |
| `Tools/4OpenAdmin/src/4OpenAdmin.Console/` a `4OpenAdmin.Client/InfrastructureSession.cs` | Editor, buffer, relace, plán, potvrzení a sledování | Doplnit pouze podporované operace v2 včetně nápovědy, oprávnění a pravdivého stavu po ztrátě spojení. |
| `Servers/TWorldSvr.Net/TWorld.Server/World/`, `TMap.Server/Map/MapService.Channels.cs` a `MapService.Teleport.cs` | World řídí část životního cyklu, skupin, událostí a režimů. Mapa používá koordinovaný teleport. | Vytvořit tabulku odesílatel → příjemce → účinek → autorita → návrat. Zahrnout čtení, GM zásahy, plánované příkazy, obnovení po výpadku i odpojení uprostřed přesunu. |

Cílový registr rozlišuje stabilní službu, přiřazení, běžící proces, spojení, pořadí inventáře, verzi rozložení, generaci oprávnění a sekvenci postavy. Výpadek nebo restart jedné vrstvy nesmí vynulovat ochranu druhé. Při přejmenování služby prověřit, že současný klíč odvozený z prostředí, instance a názvu nerozdělí historii. Po startu vyžádat autoritativní snímek před první změnou.

<a id="a5"></a>

## A5 · Úložiště, transakce a převod

`FourOpen.Orchestrator.Persistence` je úložiště správy s podporou EF Core pro SQL Server a SQLite. Nová herní Persistence má vlastní přístupy a schémata. Souběžné zkoušky používat jen na oddělených datech.

| Co dohledat | Záruka při převodu |
|---|---|
| `TLogin.Data/GlobalDatabase.cs` a `GameDatabase.cs` v `Servers/TLoginSvr.Net` | Login čte globální data a vytváří postavy. Při přepnutí vypořádat i jeho zápisy, včetně nástrojů správy. |
| `TMap.Data/CashStore.cs` | Globální zůstatek a úschovna účtu jsou provázané s herním inventářem. Ověřit i převod oběma směry a darování. |
| `TMap.Data/GameDatabase.cs` a `TMap.Server/Map/SaveQueue.cs` | Souběh kompletního snímku a přímých operací s předměty. Starší zápis nesmí vrátit prodaný předmět. Zachovat rozdíl mezi řádkem šablony a instancí `dlID`. |
| `Database/migrations/041…` a `043…`, `CharacterSaveQueueStore.cs` | Původní fronta eviduje vlastníka, pořadí, ID a kontrolní součet. Přijetí do fronty se liší od aplikace do tabulek. Před finálním exportem vypořádat každou frontu. |
| `042…`, `045…`, `QuestPostOperationStore.cs` a `OperatorPostStore.cs` | Převést vydané počty, nedokončené operace, identitu nároku, otisk dat a doklady o již vyzvednuté či smazané poště. |
| `008…` a `062…` | Osiřelé reference po smazaných postavách mohou přesahovat maximální živé ID. Izolovat, evidovat a nastavit sekvence výše. Uzavřít staré relace a zneplatnit důkazy návratu do Mapy před změnou autority. |

**Doporučený návrh zápisu v PostgreSQL.** Pro každou roli dlouho žijící `NpgsqlDataSource`, na pokus nový `DbContext`. Otevřít explicitní transakci EF Core, získat `GetDbConnection()` a `GetDbTransaction()` a předat je přímým parametrizovaným příkazům. Druhé připojení ze stejného fondu není součástí první transakce. Po selhání zahodit kontext, při přímé změně sledovaných řádků je znovu načíst.

| Data | Minimální omezení pro ověření prototypu |
|---|---|
| Operace | Jedinečné (svět, ID operace), oprávněný původce, otisk významu, stav a uložený výsledek. Rezervace ID a účinek ve stejné transakci nebo samostatně popsaná obnova rezervace. |
| Události | Jedinečné (proud, verze), očekávaná předchozí verze, ID příkazu, index v příkazu, verze dat, čas, krok a generace. |
| Umístění předmětů | Jediná současná poloha instance včetně pošty či aukce, unikátní slot v daném kontejneru, validní množství. Zůstatky po měnách nesmějí být záporné. |
| Outbox a příjemci | Pro každý účinek stabilní ID zprávy. Odesílání po potvrzení. Deduplikace podle příjemce a ID v transakci s příslušnou změnou. |
| Autorita a snímky | Zámek nad stejným záznamem oprávnění při převodu i zápisu. Jedinečná generace, platnost, stav předání, odkaz na bod obnovy a hash. |

**Konverze hodnot.** Protokol pracuje i s čísly bez znaménka. Ověřit krajní hodnoty, znaménko, binární pole, zachování ID v rámci skupiny, přesnost částek a časů. `dEndTime` před rokem 2000 u inventáře zachovat jako stav bez expirace. Ověřit kolize jmen po změně řazení, velikosti písmene a diakritiky. Přihlášení a druhý faktor zkoušet bez logování tajných hodnot. Kontrolovat také aktivní, uložené a smazané postavy, vybavení, úschovny, aukce, zásilky a přílohy. Shoda součtu mincí nebo počtu řádků neprokazuje správného vlastníka.

<a id="a6"></a>

## A6 · Jak ověřit změnu

Příkazy jsou určeny pro budoucí implementaci z kořene repozitáře. Projděte odpovídající větve a jejich závislosti. Před sestavením ověřte dostupnost .NET SDK 10 a zdrojů balíčků.

```sh
git status --short
git log -5 -- Servers/TMapSvr.Net/TMap.Server/Map/MapGrid.cs
git show 0069951 -- Servers/TMapSvr.Net/TMap.Server/Map/MapGrid.cs
git blame -L 115,171 -- Servers/TMapSvr.Net/TMap.Server/Map/MapGrid.cs
dotnet test Servers/TMapSvr.Net/TMap.Server.Tests -c Release --filter "FullyQualifiedName~GridTests|FullyQualifiedName~MovementChatTests"
dotnet test Servers/TMapSvr.Net/TMapSvr.slnx -c Release
dotnet test Servers/TWorldSvr.Net/TWorldSvr.slnx -c Release
dotnet test Servers/TLoginSvr.Net/TLoginSvr.slnx -c Release
dotnet test Tools/4OpenAdmin/4OpenAdmin.slnx -c Release
dotnet test Servers/4OpenOrchestrator/4OpenOrchestrator.slnx -c Release
docker build -f Servers/TMapSvr.Net/Dockerfile -t 4open-map:verify Servers
```

- **Prostor a čas.** GridTests, MovementChatTests, SummonTests, SwitchGateTests, MonsterHostLifecycleTests, RecoverTests, QuestTimerAuthorityTests. Doplnit časové hranice, opětovné použití ID, plné fronty, souběh a pořadí paketů.
- **Stav a spojení.** DealPersistenceTests, SqlSaveQueueTests, QuestContinuationTests, OperatorPostRecoveryTests, WorldRecoveryTests, ChannelTests, TeleportTests, MapShutdownTests a EndToEndCharEnterTests. Doložit skutečnou cestu dat. `TMap.Data.Tests/DataSmokeTests.cs` může bez `TMAP_TEST_GAME` skončit bez databázového ověření. Použít izolovaný server a ověřit provedené dotazy. Pro PostgreSQL dodat novou integrační sadu s vlastními daty.
- **Správa.** DeploymentPlanningTests, DeploymentTests, MaintenanceTests, UpgradeTests, YamlEditorTests, MaintenanceConsoleTests a UpgradeConsoleTests. Při změnách Adminu spustit celou klientskou sadu, při zásahu do Orchestrátoru či společných kontraktů také úplné řešení Orchestrátoru.
- **Výkon.** Zafixovat hardware, počty hráčů, hustotu, semeno náhody, čas, sestavení, běh po zahřátí a délku měření. Srovnat jeden a více pracovníků při shodě výsledků. Zapsat p50, p95, p99, spotřebu CPU a paměti, alokace, stáří a maxima front, propustnost, čekání na SQL, GC, přenos přes hranice a délku obnovy. Provozní limity dohodnout před vyhodnocením.
- **Klient.** Zaznamenat identitu obou klientů bez soukromých údajů, kroky, výsledky a kontrolu po restartu. Neshodu s původním výpočtem oddělit od prokázané vady původní hry. Zbývající mezery vést v evidenci připravenosti.

<a id="a7"></a>

## A7 · Pilot a cílové prostředí

V `deploy/distributed` je samostatný režim `Infrastructure__Enabled=true`. Na stejných cílech současně neprovozovat původní a distribuovanou správu. Dnešní bootstrap používá lokální `bootstrap.py` a Compose. První uzel prochází `init`, `start` a `operator`. U dalšího uzlu proběhne `invite`, `request`, `approve`, `join` a `worker` s místním klíčem. Přesné předpoklady, důvěru v CA, parametry a práci s již existujícím adresářem ověřit podle návodu dané verze. Plně automatické založení první autority pouze z agenta je cílová změna.

V současném `compose.yaml` startuje profil `first` také Orchestrátor. Observer i Controller mají socket s označením `:ro`. Samotný režim připojení souboru neomezuje dostupné metody Docker API. Zkontrolovat povolené operace pomocníků i přístup k jejich místním rozhraním. Před změnou vlastníka zdokumentovat souběh s původním Compose projektem a obnovu po restartu stroje.

Při údržbě v1 nejprve ověřit `Map shutdown Ready`, čerstvost CT a registrací. Po uzavření Loginů Agent adresuje `Drain` skutečnému ID přes SIGTERM. Vyžadovat odpovídající verzi protokolu, uložení přes `SaveAllCharDataAsync`, prázdnou frontu, úspěšný výstup a shodu generace. Následuje odstavení Worldů. Při zahřátí spouštět požadované Worldy před Mapami. Ponechat služby s požadavkem Stopped vypnuté. Otevření Loginů schválit zvlášť až po novém ověření.

Pilotní `ChannelsReported` dokládá shodu kanálů s registrací Worldu. Samo neidentifikuje skutečný proces Mapy s danou generací. `Succeeded` pro spuštěný kontejner také nenahrazuje vstup hráče. Návrat jedné služby v pilotu omezuje mimo jiné `DataSchema`, `DataVolume` a `RollbackTo`. Pro v2 ověřit navíc obousměrnou kompatibilitu událostí, snímků, smluv a migrací.

Pro audit vycházet z revize zdrojů a otisku pracovní kopie. Názvy `4Open.Game.Host`, `FourOpen.Game`, interních příkazů a plánované v2 označují návrh. Nezaměnit se současným produktem se stejnou částí názvu.
