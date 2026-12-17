# 4Open · Návrh modulárního herního jádra

**Revize 12 · rozhodnutí a cílové chování**
[Plán](Plan.md) · [Analýza pro programátora](Analyza-pro-programatora.md) · [Zadání a kontrola pokrytí](Zadani.md)

Hráč zůstane ve stejném světě a kanálu i při přesunu simulace na jiný server. Pro vývoj na jednom počítači stačí jediný Game Host. Druhý hostitel se přidá stejným postupem jako další herní služba. První viditelný výsledek má být správná viditelnost při pohybu dvou postav. První distribuovaná ukázka tento průchod zopakuje přes hranici dvou vlastníků, včetně výpadku a obnovy.

Tato čtveřice dokumentů je aktuálním zadáním pro přepis. Nahrazuje pořadí prací ze starších návrhů platformy a protichůdné pokyny v revizích 8 až 11. Původní návody pilotu dál platí pro provoz v1. Identifikátory R01–R20 propojují rozhodnutí se zadáním. Konkrétní názvy nových tříd, souborů a příkazů jsou pracovní návrh. Hodnoty z laboratorního příkladu musí potvrdit měření.

<a id="r01"></a>

## R01 · Rozsah a kompatibilita

Zachováme klienta z `Gameforge/reference.json`, cíle `Gameforge/target.json`, relace, kanály, pořadí paketů, obsah a pravidla. Dokumentovaný základ je Gameforge CZ 5.0.1. Přesná verze vybraného klienta zůstává neznámá. Odchylku od dnešního chování je třeba prokázat samostatně. Přepis nemění odměny, rychlosti, výpočty ani herní obsah. Stávající World a Map zůstanou po dobu převodu funkční referencí.

**Odložené jsou pouze vlastní 4Open Package Registry a komplexní vývojářské SDK.** Běžné projekty .NET, interní kontrakty, generování mapování entit, dynamické moduly, distribuovaný runtime, automatické škálování, event sourcing a PostgreSQL zůstávají v rozsahu. Příklady `pkg` a `dotnet 4open` ze starších návrhů nejsou podmínkou instalace ani součástí aktuální konzole.

<a id="r02"></a>

## R02 · Rozdělení odpovědností

```text
Správa       Admin.Console → Orchestrator → Agent na cílovém uzlu
                                            ├─ Controller → Docker Engine API
                                            └─ lokální adaptér → služba

Hra          klient → Gateway → vlastník regionu v Game Hostu
                                  ↕ 4Open.Communication
                                další Game Host / doménová služba
                                  ↕ Persistence
                                PostgreSQL
```

| Role | Rozhoduje nebo provádí |
|---|---|
| 4OpenAdmin.Console | Úprava deklarace, kontrola dopadu, potvrzení, sledování a audit. Plný postup je dostupný v terminálu přes SSH. |
| 4OpenOrchestrator | Požadovaný stav, rozpočty, oprávnění, přiřazení a průběh plánu. Se službami komunikuje výhradně přes Agenta, i lokálně. |
| 4OpenAgent | Provede každý provozní zásah na svém uzlu. Ověří lokální politiku a skutečný stav. Observer hlásí inventář. Pouze omezený Controller smí provádět změny přes Docker API. |
| Gateway | Zachová klientský protokol, ověří relaci, čísluje vstupy a směruje je. Připojení přežije běžné přesunutí regionu. |
| Game Host | Hostí moduly, fronty, herní smyčku a jednu nebo více autoritativních simulací. |
| Adresář světa a plánovač | Adresář eviduje přidělení buněk a generace. Jeden aktivní plánovač na svět hodnotí zátěž a změny v povolené kapacitě. |
| Doménové moduly | Vlastní pravidla sdílených dat, například účetnictví obchodu nebo členství v guildě. |

Role mohou sdílet proces. Na jednom uzlu volají místní systémy funkce přímo. Provozní zásah má vždy cestu přes Agenta. Pohyb hráčů, boj a komunikace hostitelů probíhají přímo. Výpadek správy zastaví nové zásahy. Herní provoz smí pokračovat v mezích platných oprávnění. Veřejná Gateway má minimální práva a nemění ekonomická data.

<a id="r03"></a>

## R03 · Moduly a hybridní entity

Použijeme C# a vlastní aplikační runtime nad .NET 10. První knihovna `FourOpen.Game` se připojí ke stávající Mapě. Uvnitř ní stačí složky s pravidly. Samostatnou sestavu potřebují například moduly vyměňované za běhu. Herní objekt nese identitu, komponenta související stav a místní omezení, systém rozhoduje o interakcích. Interní kontrakty skrývají síť i databázi.

| Typ | Komponenty | Pravidlo |
|---|---|---|
| Player | Position, Vitals, Movement, Skills, Inventory, Equipment, QuestLog | Připojení drží hostitel. Vstupy ověřuje podle hlavní relace. |
| Monster | Position, Vitals, Aggro, AI, SpawnState | Řízení AI původním klientem je odlišné od práva regionu zapisovat. |
| Summon, Companion | Position, Vitals, SummonOwner, Skills | Ověřit pána, životnost a správný druh zprávy. |
| NPC, brána, spínač | Position, volitelně Dialogue, Shop, GateState, SwitchLinks | Viditelnost závisí na poloze. Otevření brány závisí na pravidlech propojených spínačů. |

Interní `EntityId` identifikuje konkrétní výskyt. Klientský klíč zahrne prostor, druh objektu a původní číslo. Nové zrození dostane novou identitu, přesun ji zachová. Trvalé ID postavy, ID relace, generace vlastníka a verze stavu mají oddělené významy. Odkazy na jiné entity se ve snímku ukládají jako identity.

Pravidla spouštíme nad aktivními množinami, například pohybujícími se objekty nebo splatnými akcemi AI. Případná souvislá pole pro často měněné komponenty budou za typovaným pohledem. Zavedení odůvodní měření. Pole a objekt nesmějí obsahovat dvě nezávislé zapisovatelné kopie polohy.

<a id="r04"></a>

## R04 · Prostor a viditelnost

Svět obsahuje skupiny, kanály, mapy a případně více instancí mapy. Adresní prostor tvoří prostředí, svět, skupina, kanál, mapa a instance. Uvnitř prostoru má každá aktivní buňka v dané verzi rozložení jeden region. Region je jednotkou výpočtu. Hranice buněk a hranice regionů mají různé účely.

Zachovat převod souřadnic X a Z na `ushort` před dělením 64 a klíč s X v dolním slově. Výhled je blok 3 × 3, záporné sousední indexy se vynechají. Přesnější vzdálenostní test u některých paketů zůstane zachovaný. Při X 63 → 64 uvidí objekt i pozorovatel na 160. Při 127 → 128 přestane objekt vidět pozorovatel na 32. V příkladu mají všichni stejné Z a jsou ve stejném prostoru.

Systém spočítá příchozí v pořadí nového výhledu a odchozí v pořadí původního. Původní adaptér řídí vzájemné zobrazení hráčů, příznaky a pořadí paketů. Sousední regiony poskytují verzované kopie nutné pro viditelnost. Kopie nesmí udělit odměnu, potvrdit zásah ani se započítat jako druhý hráč.

<a id="r05"></a>

## R05 · Hybridní herní smyčka

Region probudí první vstup, plánovaný termín systému, pravidelná hranice nebo výsledek I/O. Místní plánovač kombinuje nejbližší termín a stáří práce. Pracuje s omezeným počtem vláken. V jednom okamžiku má region nejvýše jednoho vykonavatele. Různé regiony mohou běžet současně.

1. Přidělit vstupu pořadí, zachovat pořadí relace, zaznamenat rozhodné pořadí souběhu s časovačem. Příznak připravenosti zařadí region právě jednou.
2. Ověřit generaci a platné oprávnění. Zpracovat omezenou dávku podle počtu, bajtů a času. Přerušit mezi dokončenými jednotkami. Pohyb může proběhnout před pravidelnou hranicí.
3. Časovače vycházejí z monotónních hodin. První profil reprodukuje zpracované sekundové kroky Mapy, pořadí efektů před regenerací, termíny úkolů, AI, respawnu a cooldownů. Kalendářní události a expirace mají zvlášť definovaný čas UTC. Zpoždění nesmí svévolně znásobit útoky či odměny.
4. Výsledek I/O přichází jako zpráva. Ještě před zahájením operace rezervovat kapacitu pro dokončení a konfliktní prostředky. Nezávislé entity pokračují. Zveřejnit jen potvrzené změny s platnou generací.
5. Uvolnit region a znovu zkontrolovat frontu kvůli souběhu s příjmem. Zaplnění nejprve omezí nahraditelnou telemetrii. Trvalý požadavek odmítnout před přijetím nebo řízeně pozastavit vstup. Přijatou změnu nikdy tiše nezahodit.

Limitovat paměť také souhrnně na hostiteli. Při chybě uvnitř výpočtu nezveřejnit neúplný krok, izolovat region a obnovit ho. Při zaseknutí vlákna před novou aktivací prokázat izolaci starého vlastníka.

<a id="r06"></a>

## R06 · Životní cyklus modulů

Statické moduly jsou součástí sestavení hostitele. Důvěryhodný dynamický modul má podepsanou knihovnu, identitu, verzi rozhraní a stavu, závislosti, oprávnění, fázi a způsob rozdělení, sloučení a obnovy dat. Hostitel ověří podpis, digest, závislosti bez cyklů a lokální politiku. Chybějící pravidlo převodu blokuje příslušnou operaci. Modul získá omezený pohled platný pro jedno volání a možnost předložit typovaný příkaz.

Výměna proběhne na hranici kroku. Pozastavit příjem pro dotčený modul, uzavřít práci, uložit stav, připravit kompatibilní novou verzi, ověřit obnovu a přepnout jedinou sadu odběrů. Před přepnutím lze ponechat původní verzi. Ověřit uvolnění časovačů, delegátů i kontextu. `AssemblyLoadContext` odděluje závislosti. Cizí kód vyžaduje oddělený proces. Nelze-li výměnu dokončit, vyžádat nový plán řízeného restartu. Návrat po změně dat závisí na kompatibilitě schématu.

<a id="r07"></a>

## R07 · Jednotná komunikace a hybridní registrace

`FourOpen.Communication` sdílí identifikátory, verzované kontrakty, ověření protistrany, typované chyby a diagnostiku. Provozní a herní přenos mohou mít odlišné kódování i limity. Pro mezihostitelský přenos navrhujeme oboustranně ověřené TLS, rámce s omezenou délkou a vyjednáním verze. Neznámou povinnou verzi odmítnout před vykonáním.

- **Obálka** nese druh a verzi, zdroj, cíl, rozsah, ID zprávy, korelaci, termín a podle účelu ID operace, pořadí, verzi přiřazení, krok a generaci. Odesílatele ověřuje transport. Přístup k hernímu kanálu nedává oprávnění ke správě.
- **Hybridní registrace** kombinuje schválenou topologii s inventářem Agenta a ohlášenými schopnostmi. Prázdný uzel je platný. Neznámá instalace čeká na ověřené převzetí. Konflikt identity blokuje zásah. Rozlišit NodeId, AgentId, ServiceId, přiřazení, spuštění procesu a síťovou relaci.
- **Vyhledávání** využívá místní kopii povolených závislostí, úplný snímek a pořadové změny. Mezera vyžaduje nový snímek. Staré spojení neobnoví platnost stavu. Provozní adresář rozlišuje službu a Agenta. Adresář světa rozlišuje buňku, region a vlastníka.
- **Směrování** vede správu ke konkrétnímu Agentovi podle revize. Skupinový příkaz se před schválením rozvine na pevný seznam s výsledkem po cílech. Hra směruje na vlastníka podle prostoru. Libovolnou repliku lze použít jen u zaměnitelné služby.
- **Opakování** má omezený čas a počet pokusů. Trvalý účinek chrání jedinečné ID a otisk obsahu. Neznámý výsledek vyžaduje dotaz na stav. Sloučit lze jen výslovně nahraditelnou zprávu se stejným klíčem.

<a id="r08"></a>

## R08 · Převod CT, MW a původních služeb

Vést seznam podle účinku zprávy. Předpona CT se vyskytuje i u klienta. Nejprve přenést vlastnictví řídicí relace na Agenta, potom nahrazovat administrativní CT po jednotlivých operacích. Pasivně porovnávat čtení stejného okamžiku. Zápis na danou funkci a cíl smí mít právě jednu cestu včetně plánovaných událostí a starších nástrojů. Před přepnutím vyřešit rozpracované příkazy, uzavřít starou relaci a ověřit novou. Neznámý výsledek nepřeposílat druhou cestou.

| Původní služba | Co převádíme a co ověřujeme |
|---|---|
| Log | Převést metriky. Zachovat příjem herních logů přes UDP i při výpadku správy. |
| Patch | Odlišit monitoring a úklid relací od klientských CT zpráv záplat. Distribuce klienta zůstane funkční. |
| Login | Účty, ověření, výběr skupiny, vytvoření a výběr postavy, vstup, odpojení i návrat. Prověřit výjimky řídicí IP. |
| World | Registrace Map a kanálů, navazování relací, skupiny, guildy, sociální stav, pořadí událostí a globální režimy přejdou pod konkrétní moduly. |
| Map | Převádět vstupy, viditelnost a pravidla. GM zásahy procházejí autorizovanou frontou. Zachovat uložení i při přerušení relace. |

MW nahradit po interakcích přes adaptér původních služeb. Začít registrací a stavem, pak vstupem, předáním hlavní Mapy, teleportem, změnou kanálu, opětovným připojením a globálními operacemi. Porovnat pořadí zpráv, vlastnictví, úložiště, latenci i obnovu. Po ověření odebrat nepotřebný handler, oprávnění a port. Cílem je jediný logický svět bez povinného dělení na WorldServer a MapServer.

<a id="r09"></a>

## R09 · Autorita a hranice regionu

Prototyp používá jednu zapisovatelnou databázi PostgreSQL pro propojené světy a účty. Oddělené schéma runtime drží verzi rozložení, rozsahy buněk, vlastníka, generaci, dobu platnosti a stav předání. Pouze aktivní vlastník s platným časově omezeným oprávněním může měnit stav. Prodloužení se počítá konzervativně od odeslání požadavku. Po dlouhé pauze ověřit oprávnění znovu. Při ztrátě spojení pozastavit region s rezervou před vypršením. Databáze ověřuje generaci a platnost ve stejné transakci jako zápis pod zámkem sdíleným s převodem. Gateway a sousedé zahodí výstup staré generace.

Viditelnost přes hranici potřebuje sousední buňky. Dosah schopnosti, pronásledování a plošné účinky mohou vyžadovat širší oblast. Rezervovat náklad dovednosti a přiřadit ID akci i jednotlivým cílům. Vlastník cíle ověří identitu, dosah a stav pro dohodnutý krok s omezenou historií poloh. Při chybějících údajích závislou akci pozastavit nebo řízeně odmítnout. Výsledek evidovat i po přesunu cíle. Náklad uvolnit až po prokázaném odmítnutí. Společné pořadí vyžadují propojené účinky. Nezávislé oblasti postupují samostatně.

<a id="r10"></a>

## R10 · Tři druhy předání

**Hráč překročí hranici.** Gateway pozdrží novější vstupy pro danou relaci. Zdroj dokončí krok T a připraví stav včetně časovačů, doprovodu, výstupů, identit operací a poslední přijaté i aplikované sekvence. U první verze počká na konfliktní trvalé operace. Cíl ověří kopii. Podmíněná transakce změní vlastníka a zvýší generaci relace. Cíl od T + 1 přehraje jen dosud neprovedené vstupy. Při překročení limitu se relace řízeně synchronizuje.

**Teleport nebo změna kanálu.** Zachovat pravidla způsobilosti, cenu, stav, přesnou posloupnost zpráv klientovi a chování při odpojení. Technický přesun regionu nespouští herní teleport.

**Přesun, rozdělení a sloučení regionů.** Jedno ID a protokol pokryjí 1 → 1, 1 → 2 a 2 → 1.

1. Rezervovat dotčené regiony, zkontrolovat verze, kapacitu, dosud běžící přesuny a připravenost modulů.
2. Přenést ověřený snímek a následující změny. Kopie neodesílá klientské výstupy.
3. Na společném kroku T uzavřít změny. Převést časovače, stav generátorů náhody, nedoručené zprávy, hranice sekvencí, identity a výsledky operací. Zkontrolovat pokrytí všech buněk bez překryvu.
4. Jedinou transakcí ověřit staré generace, uložit obnovitelný bod, zneplatnit původní oprávnění a zveřejnit nové rozložení a generace.
5. Cíle načtou rozhodnutí, pokračují T + 1. Přesměrovat vstupy a ověřit entity, výstupy a fronty.

Před potvrzením lze přípravu zrušit a pokračovat po kontrole původního oprávnění. Po potvrzení smí obnovit běh jen platný nový vlastník. Při ztrátě odpovědi číst rozhodnutí podle ID. Vypršení času samo neurčuje výsledek.

<a id="r11"></a>

## R11 · Adaptivní plánování a Population

Porovnat ponechání, přesun, dělení a sloučení podle p95 a p99 kroku, front, využití CPU a paměti, ceny kopie a síťových interakcí mezi buňkami. Odlišit pomalou databázi, GC nebo síť od přetížení simulace. Pokud je přetížená jediná nedělitelná buňka, využít izolaci zátěže, řízení vstupu a diagnostiku. Zachovat klientská pravidla viditelnosti.

Při dělení přidělit každé buňce odhad CPU a paměti, sousedním dvojicím cenu interakcí. Vyhodnotit souvislé vodorovné a svislé řezy proti přesunu celku. Odmítnout překročení síťového rozpočtu, doby kopie či rezervy cíle. Vybrat jen prokazatelné zlepšení nejpomalejšího kroku po započtení komunikace. Při zhoršení zastavit další automatické přesuny a nabídnout nový plán s vyšší generací.

Vzorek PopulationReporter obsahuje počet aktivních hlavních hráčů, kteří patří danému regionu, ověřený zdroj, verzi rozložení, generaci, pořadí a čas měření. Služba Population počítá odhad za kanál. Aktuální přiřazení a čerstvá hodnota nahrazují předchozí vzorek. Duplicita neprodlouží platnost. Nezměněné regiony lze při změně rozložení ponechat. V laboratorním příkladu se měří každých 5 s a stáří alespoň 15 s vzorek vyřadí. V provozu započítat odchylku hodin i zpoždění. Výsledek nese pokrytí. Výpadek přehledu nesmí pozastavit svět.

Režim Observe měří, Assisted vyžádá schválení, Automatic dovoluje jen vymezené změny s omezením počtu a prodlevou mezi nimi. Snižování kapacity nejprve zastaví nová přiřazení a vyprázdní hostitele. Novou kapacitu vždy spouští Orchestrátor přes Agenta. [Laboratorní YAML](Europe.v2.example.yaml) zkouší rozpočet 50 ms, tři okna po 30 s, dělení nad 40 ms a sloučení pod 17,5 ms za splnění dalších podmínek. Po změně čeká alespoň 120 s. Tyto parametry experimentu nemění časování herních pravidel. Při neúplných datech, poruše registru nebo neověřeném výsledku automatiku pozastavit.

<a id="r12"></a>

## R12 · Event sourcing, snímky a obnova

Pro převedený herní stav je směrodatný deník potvrzených událostí. Každý proud nese identitu, očekávanou a výslednou verzi, čas a krok, generaci, verzi formátu, ID a pořadí v operaci. Uložit i rozhodné výsledky náhody. Před nasazením změny schématu odzkoušet načtení starší události přes verzovaný převod a zachovat původní význam historických údajů. Příkazy, pakety a telemetrie nejsou samy o sobě změnami stavu. Projekce lze znovu sestavit. Kritické projekce se aktualizují se zápisem událostí ve stejné transakci.

Snímek obsahuje hranici přehrání pro příslušné proudy, rozložení, verze modulů, hodnoty komponent, vazby, časovače, náhodu, otevřené operace a kontrolní součet. Převod časovačů zachová zbývající dobu nebo absolutní expiraci podle pravidla. Nepřenášet procesní adresy, síťové objekty ani lokální monotónní čas jiné stanice.

Obnova načte platný snímek, přehraje souvislé události za jeho hranicí, ověří aktuální verze sdílených dat, sestaví indexy a až pak obnoví směrování. Bez vedlejšího účinku přehrání. Snímek končící pořadím 810 pokračuje 811. Při mezeře zkusit starší úplný základ, jinak oblast pozastavit. Nepřepisovat ekonomiku starou kopií postavy. Zahodit staré logy lze až po ověření obnovitelnosti a zachování potřebných dokladů o provedení.

U pohybu lze dávkovat změny po krocích. Zřetelně oddělit předběžnou polohu a trvalý bod obnovy. Přípustnou ztrátu předběžného pohybu je nutné schválit a změřit. Laboratorních 10 s mezi snímky ji neurčuje. Potvrzený obchod musí přežít pád procesu.

<a id="r13"></a>

## R13 · Persistence a ekonomika

V jedné PostgreSQL oddělit schémata identity, game, economy, runtime a operations. Interní kontrakty jako `CommitTradeAsync`, `CompleteQuestAsync` a `GetOperationAsync` mají implementaci pro konkrétní úložiště. EF Core s poskytovatelem Npgsql použít pro profily, konfiguraci a postup. Přímé parametrizované Npgsql pro zamykání ekonomiky, dávky a import. Sdílet omezený fond podle role. Pro jednu operaci využít krátký kontext, stejné připojení a stejnou explicitní transakci. Příkazy provádět postupně. Jeden řádek mění jen jedna cesta.

**Obchod T-842.** Alice má 100 mincí a meč 417. Bob má 200 a kupuje za 30. Ověřit volajícího, rezervovat jedinečné ID v rámci světa a otisk nabídky, zamknout oprávnění, účastníky a položky ve stálém pořadí. Ověřit generace, verze, dohody, kapacitu a zůstatky. Atomicky uložit události, vlastníka meče, 130 a 170 mincí, verze, výsledek a zprávy případným příjemcům. Po potvrzení odeslat odpověď. Opakování vrátí stejný výsledek. Změněnou nabídku se stejným ID odmítnout. Příjemce eviduje ID zprávy společně s trvalým účinkem.

**Odměna Q-17.** EF Core připraví dokončení konkrétního běhu úkolu a zkontroluje verzi. Npgsql zapíše herní poštu a obsah zásilky. Samostatná unikátnost nároku na běh a pořadí odměny zabrání vydání s jiným ID žádosti. Až společné potvrzení zahrnující události i výsledek dovolí oznámit úspěch. Selhání po `SaveChangesAsync` před potvrzením vrací celý pokus zpět. Ztracená odpověď při potvrzení vede k ověření stavu, rezervace zůstává chráněná.

<a id="r14"></a>

## R14 · Datové entity a migrace MS SQL

Modul deklaruje vlastní verzi modelu, stabilní klíče, povolené schéma a verzi souběhu. Interní generátor vytvoří typované mapování, validaci a kontrolovatelný návrh migrace. Hodnotit změny kompatibility včetně formátu událostí a snímků. Vytvořit novou reprezentaci, převést data, ověřit a teprve po skončení možnosti návratu odstranit starou. Zásah do cizího schématu nebo destruktivní automatický převod odmítnout. Změny schématu provádí samostatný verzovaný migrátor přes Agenta. Běžící hostitel nemá práva měnit schéma.

Původní `TGlobal_gsp` a propojené `TGame_gsp` převádět z konzistentního bodu. Ověřit všechny pisatele včetně Login, World, Map, nástrojů a plánovaných SQL úloh. Sdílená úschovna účtu propojuje světy. Převádět společně celý propojený rozsah. Na kopii provést dávkový import, vytvořit počáteční snímek s původem a ověřit projekce. Historii před importem nelze vymyslet. Produkce má vždy jeden aktivní zdroj zápisů pro daný rozsah. Postup zastavení, kontrol a návratu popisuje [plán](Plan.md).

<a id="r15"></a>

## R15 · Instalace prvního stroje a dalších uzlů

Cílový postup vyžaduje funkční Docker Engine, počáteční Compose a ověřenou instalační sadu Agenta. Serverové části včetně Agenta a Orchestrátoru distribuovat jako linuxové kontejnery. Na Linuxu použít Docker Engine. Pro vývoj na podporovaných Windows použít Docker Desktop s WSL2, na Windows Serveru linuxový virtuální stroj s Docker Engine. Konzole správce může běžet přímo v terminálu. Správce na novém uzlu instaluje pouze sadu Agenta včetně omezeného Controlleru. Není zapotřebí ruční instalace herních služeb. Pilot má odlišné kroky popsané v analýze.

1. Získat důvěryhodný veřejný klíč odděleným kanálem. Ověřit sadu, podpisy, architekturu, místo, porty, čas, připojení a přístup ke schváleným OCI obrazům nebo offline sadě. Vytvořit trvalou identitu stroje a deník.
2. První Agent v lokální konzoli nabídne založení prostředí. Pro vzdálené párování povolit jen dočasný privátní přístup s ověřením otisku, omezenou platností a počtem pokusů. Po potvrzení připraví databázi správy, HTTPS, klíče, svazky a Orchestrátor. Přerušení pokračuje podle deníku bez změny identity.
3. Po prvním ověřeném spojení založit správce s MFA, uzavřít párování a předat správu Orchestrátoru. Klíče pro podpis vydání zůstanou mimo provozní stroje. Databáze správy a deník provozu jsou oddělené od herního světa.
4. Další Agent použije jednorázovou pozvánku, místně vygenerovaný klíč a schválení žádosti po nezávislém ověření otisku. Naváže odchozí ověřené spojení. Odvolání certifikátu blokuje nové příkazy. Postup rotace a obnovy vyzkoušet na ztraceném uzlu.

<a id="r16"></a>

## R16 · Konzole a deklarativní nasazení

Všechny kroky správy musí být dosažitelné v konzoli. Zachovat editor podobný nano s lokálním souborem, nápovědou, hledáním a vrácením změn. `Ctrl+O` uloží lokální koncept. F5 ověří deklaraci a ukáže rozdíl, pořadí, oprávnění, dopad na hráče a možnosti návratu. F6 s kódem schválí právě zobrazený plán. Esc ruší náhled. `wait`, `status` a `history` rozlišují přijetí, provedení, ověření služby a nejasný výsledek.

Pilot `4open.io/v1` přijímá `GameInstance`. Budoucí `4open.io/v2` s `GameWorld` má oddělenou validaci a plánování. Automatickou změnu významu v1 zakázat. V2 obsahuje identitu, prostředí, výchozí revizi, sadu obrazů, profil, kanály, odkazy na tajné hodnoty, uzly, rezervy front, moduly, služby a politiku obnovy. [Příklad Europe](Europe.v2.example.yaml) popisuje víceuzlovou laboratoř. Na jednom uzlu upravit seznam uzlů a oba limity hostitelů na jeden. Před nasazením ověřit limity, neznámé položky, konfliktní přiřazení a kompatibilitu všech kontraktů. Orchestrátor eviduje schválenou revizi i stav jednotlivých operací. Schválené Stopped vypne obnovu dané služby. Ruční zastavení v Dockeru mění pouze pozorovaný stav. Rozložení regionů má jinou verzi než YAML.

Plán je vázaný na identitu správce, platnost, revizi, hash deklarace a politiky, inventář, přesné cíle a digesty. Změna podkladů vyžaduje nový náhled. Politiky odchylek rozlišují pozorování, asistované schválení a explicitně povolenou omezenou automatiku. Neznámý kontejner ani odlišný obraz automaticky nepřevzít. Pro v2 navrhujeme dotazy `world status europe`, `regions list europe --channel 1`, `regions plan europe`, `population show europe --channel 1` a `db verify europe`. Pilot je zatím neposkytuje.

**Kontroly manifestu v2.** Příklad používá již založené prostředí. `packageSet` vybírá schválenou sadu v katalogu. Záznam `connectionRef` je jméno místního tajného údaje. `baseRevision` se musí shodovat se stavem při potvrzení. Hostitel musí rozumět deklarovanému profilu a modulům. Kanály a názvy uzlů musí být jednoznačné. Počet způsobilých uzlů, limity hostitelů a požadované repliky musí umožnit rozmístění. Rezerva dokončení musí nechat místo pro běžné vstupy, počítat s bajty i souhrnným limitem. Hranice slučování musí být pod hranicí dělení. Pro profil současného klienta není povoleno měnit velikost buňky ani poloměr viditelnosti bez zvláštního důkazu kompatibility.

Při revizi plánu se nejprve připraví změny bez vedlejšího účinku. Rozdíl obsahuje vytvoření, aktualizaci, pozastavení, spuštění nebo odstranění, závislosti a dopad na trvalá data. Uvedená ukázka v2 se zabývá samotným světem. Databáze, Gateway a základy správy se ověřují jako závislosti. Odkaz na nedostupnou závislost nesmí skončit úspěšným plánem. Návrh v2 je podkladem pro implementaci parseru.

<a id="r17"></a>

## R17 · Docker, aktualizace a obnova služby

Schválená sada sváže obraz podle digestu, platformu, povolené uzly, role, verze modulů, schémata, konfiguraci a možnosti návratu. Distribuce používá současný podepsaný katalog, standardní OCI nebo ověřenou offline sadu. Před nasazením ověřit platnost, podpis, odvolání a dostupnost předchozích verzí na všech dotčených uzlech. Zásah provádí Agent přes omezený Controller přímo volající Docker Engine API. V cílovém řešení Compose vlastní jen instalační sadu Agenta s pomocnými procesy. Další kontejnery včetně Orchestrátoru převezme Agent. Při převodu z pilotu zaznamenat původní ID, svazky a konfiguraci, zastavit původní způsob řízení a teprve poté potvrdit výhradní převzetí. Nové kontejnery se nesmějí současně řídit přes Compose i Agenta.

- Oddělit sítě správy, služby a databáze. Bridge je místní. Mezi stroji použít povolené směrovatelné koncové body a TLS. Přístup k Dockeru omezit na lokální pomocné procesy. Observer smí jen číst povolené údaje. Vynutit hranici povolenými operacemi API i izolací procesů. Zakázat obecné příkazy, svévolné mounty, privilegované obrazy a zveřejnění tajných hodnot. Vlastníka určit ze schválené identity, evidence a ID kontejneru. Vynutit limity prostředků, povolené porty, svazky a zdroje konfigurace. Tajné údaje předat jen povolené instanci, rotovat s ověřením nové verze. Přesun služby mezi uzly řeší samostatně migraci dat ze svazku.
- Nejprve ověřit dostupnost závislostí a připravit obrazy. Teprve poté vypnout nová přiřazení, přesunout regiony, zkontrolovat nulu aktivních vlastníků a nehotových zápisů. U posledního hostitele uzavřít přihlášení a potvrdit poslední uložení. U v1 postupovat přes `maintenance on`, `maintenance warmup` a po ověření samostatně `maintenance off`.
- Po výměně ověřit digest, generaci, registraci, zdraví, schopnost přebírat práci a přístup k datům. U změny kontraktu nejprve nasadit příjemce kompatibilní s oběma verzemi. Po převodu producentů a lhůtě návratu odebrat starý formát.
- Orchestrátor uloží plán a rezervaci před odesláním. Agent uloží záměr před změnou a výsledek po ní. Stejné ID kroku a shodný obsah vrací původní stav. Stejné ID s jiným obsahem je konflikt. Při selhání zastavit závislé kroky. Vrátit jen kompatibilní službu se schválenou cestou zpět. `rollback` vytvoří novou revizi požadovaného stavu. Předchozí YAML nevrací data. Neznámý výsledek porovnat s deníkem a skutečným inventářem před novým plánem.

<a id="r18"></a>

## R18 · Provoz při poruše

| Událost | Bezpečná reakce |
|---|---|
| Výpadek Agenta nebo Orchestrátoru | Zastavit závislé zásahy a nové přiřazování. Po návratu porovnat ID operace, relaci, generaci a skutečný stav. |
| Nedostupná databáze nebo oddělení sítě | Zastavit trvalé akce a předání. Izolovaná simulace se zastaví před vypršením oprávnění. Převzetí až s platnou vyšší generací. |
| Pád Gateway nebo Game Hostu | Obnovit připojení podle možností stávajícího klienta. Uzavřít starou relaci. Převzít jen potvrzený stav a dopočítat nedoručené výsledky. |
| Chybné nasazení nebo nekompatibilní snímek | Zachovat poslední ověřenou verzi, izolovat postižený rozsah. Při nejistotě zůstat v údržbě. |
| Havárie úložiště | Obnovit ověřenou zálohu, přehrát log do zvoleného času a zkontrolovat integritu. Automatické převzetí primární databáze připustit až se synchronní ochranou potvrzených transakcí a prokazatelnou izolací původního primáru. |

Zálohovat odděleně data hry, logy, autoritu, deníky, identity a klíče správy včetně Data Protection. Procvičit obnovu mimo produkci. Sledovat čas posledního obnovitelného bodu, chyby, délku front, potvrzení údržby a audit rozhodnutí. Nezapisovat hesla, tokeny ani přihlašovací důkazy do auditů či vzorků.

<a id="r19"></a>

## R19 · Převod herních pravidel

Měníme vnitřní implementaci po funkčních celcích. Po prostorovém modelu následuje pohyb a portály, statistiky a regenerace, boj, dovednosti a efekty, AI, společníci a respawn, inventář a ekonomika, úkoly, NPC, skupiny, guildy a oficiální režimy. Každý celek musí pokrýt přihlášení, opětovné načtení, systémové i administrativní vstupy a přiměřeně svému účinku odpojení během změny. Nárok na odměnu a úmrtí vznikají jen jednou. Společná stavová změna má jednoho vlastníka. Přehled přejímacích průchodů je v zadání.

<a id="r20"></a>

## R20 · Doklad připravenosti

Srovnávat stejnou sadu vstupů a stejné datum herních dat na původní Mapě, v jednom hostiteli i při rozdělení. Ukládat výsledky zvlášť pro kód, automatické testy, skutečné databáze, Docker na obou systémech a referenčního klienta. Nevysvětlená ztráta potvrzené operace, dvojí autorita, duplicitní odměna nebo porušení pořadí klienta blokují převod. Rozpočty výkonu, obnovy a délky údržby stanovit z měření před provozním přepnutím. Dokument není dokladem nasazení.
