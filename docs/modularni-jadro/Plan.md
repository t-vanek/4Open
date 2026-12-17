# 4Open · Plán implementace a přechodu

**Revize 12 · pořadí prací, závislosti a návrat**
[Návrh](Navrh.md) · [Analýza pro programátora](Analyza-pro-programatora.md) · [Zadání a přejímka](Zadani.md)

První změna vyčlení výpočet viditelnosti bez změny vlastníka stavu. První společný milník spojí tento výpočet s hybridní smyčkou, dynamickým reportérem a obnovou v jednom procesu. Druhý zopakuje stejnou situaci na dvou strojích. Původní služby zůstanou dostupné po dobu převodu. Časové odhady a počty pracovníků vyžadují měření a znalost týmu.

**Co znamenají etapy.** P0–P8 jsou kontrolní body pro integraci. Po P0 lze souběžně vyvíjet prostorové jádro, kontrakty a registraci, generátor, migraci dat i provozní cestu. Číslo etapy neurčuje, kdy smí vývoj začít. Odklad se týká jen vlastní Package Registry a komplexního SDK. Jednotlivé položky Z01–Z20 mají ověření v zadání.

<a id="p0"></a>

## P0 · Uchovat výchozí stav a referenční průchody

**Práce Z01.** Ověřit aktuální HEAD, změny mimo commit, stav sestavení, prostředí .NET 10 a dostupnost testovacích dat. Zachovat rozpracovaný pilot. Zaznamenat identitu klienta a herních dat, profil prostředí, očekávané chování a existující selhání. Vybrat malé reprodukovatelné průchody s řízeným časem, náhodou, vstupy, připojením a uložením.

**Výstup.** Reprodukovatelná výchozí sada pro pohyb, souběh časovačů, odevzdání úkolu, obchod a návrat po odpojení. U každé položky zaznamenat dostupné důkazy i chybějící ověření. Před nasazením příslušné funkce doplnit chybějící měření. Bez změny provozní trasy.

<a id="p1"></a>

## P1 · První malá změna v Mapě

**Práce Z03 a Z04 po P0.**

Průběh implementace a výsledky testů jsou v [měření P0 a změně Z04](P0-P1.md) a v [ověření životního cyklu Z03](P1-Z03.md).

1. Nejprve přidat charakterizační testy pro tři druhy pohybu, hranice, překryvy a opětovné přihlášení.
2. Přidat knihovnu `FourOpen.Game` do řešení Mapy a sestavení Dockeru. Zavést minimální typy pozice a buňky. Převzít převod souřadnic, průchod okolí a uspořádaný rozdíl. Tato změna nepotřebuje novou databázi ani instalaci služby.
3. Porovnat starý a nový výpočet nad stejným vstupem bez dvojí změny stavu. Zapojit všechny tři cesty a odstranit duplicitní implementaci po ověření.
4. Rozšířit model o výskyty entit, vazby na komponenty a test rozlišení druhů s týmž číslem.

**Přechod.** Stejná viditelnost, pořadí a příjemci zpráv. Zaznamenané náklady na pohyb. Při odchylce zachovat původní výpočet. První změna nezasahuje plánování vláken, formát klientských zpráv ani SQL.

<a id="p2"></a>

## P2 · Vlastní runtime v jednom procesu

[Implementace P2, postup ověření a omezení](P2.md)

**Práce Z05, Z06 a místní část Z11.** Navázat na typy P1. Oddělit jednu mapu kanálu jako jeden region. Použít řízené hodiny, omezenou frontu a vyhrazená dokončení. Následně spustit dvě pevné oblasti na jednom hostiteli. Připojit PopulationReporter nejprve staticky a potom ověřit načtení, výměnu i odmítnutí vadné dynamické verze. Službu Population otestovat nad [přiloženými vstupy](Population.v1.cases.json) již samostatně po P0.

**Přechod.** Shoda s časovači a řízením vstupů Mapy, stabilní paměť při přetížení, bez dvojího zpracování regionu, prokázaný postup ostatních hráčů během práce s databází. Porovnat jeden a více pracovníků. Při odchylce provoz ponechat na původní frontě bez souběžného vykonávání.

<a id="p3"></a>

## P3 · Trvalý stav a první obnova

[Implementace P3 a obnova v PostgreSQL](P3.md) · [První převod postavy](P3-migrace.md) · [Přerušení zápisu](P3.md#pad-hostitele) · [Ověření zálohy](P3.md#obnova-zalohy)

**Práce Z12–Z14 od P0, integrace po P2.**

- Založit izolovanou PostgreSQL. Převzít jeden vzor zápisu z MS SQL a vygenerovat první mapování a migrační rozdíl ve vyhrazeném schématu. Vyhodnotit zpětnou kompatibilitu.
- Ověřit vydání odměny za úkol a obchod na skutečné databázi. Přerušit pokus před potvrzením, po něm i při doručování výsledku. Zopakovat identický příkaz i pokus o nový nárok se změněným ID.
- Uložit verze událostí pohybu, snímek, pořadí vstupů a doklady o provedení. Obnovit region a porovnat s nepřerušeným během. Ověřit opakovanou projekci bez vedlejšího účinku.
- Od začátku měřit čas převodu izolovaných kopií `TGlobal_gsp` a propojených `TGame_gsp`. Sepsat zdroje, které ještě chybějí.

**První integrovaná ukázka.** Dva hráči projdou hranicí buněk i pevnou hranicí regionů, jeden odevzdá úkol. Reportér po výměně odešle jediný vzorek. Restart obnoví správné pozice a jednu zásilku. Doložit skutečnou databázi a klientské ověření zvlášť. Veřejná hra používá dosavadní zdroj dat.

<a id="p4"></a>

## P4 · Správa a komunikace na jednom a více strojích

[Laboratorní část P4, ovládání YAML a výsledky](P4.md) · [Obnova dvou postav řízená Agentem](P4.md#pruchod) · [Spuštění samostatné sady](../../scripts/GameHostLab/README.md) · [Spuštění bez registru](P4.md#offline)

**Práce Z02, Z07, Z15–Z17 od P0, integrace s P2 a P3.** Přidat verzované zprávy, identitu, lokální adresář a číslované změny. V laboratoři zavést oddělenou cestu v2 pro Game Host. Zachovat režim v1. Před přípravou více uzlů ověřit založení první autority a obnovu přerušené instalace. Na druhém stroji použít stejnou sadu Agenta s pozvánkou.

1. Přes konzoli vytvořit svět, zobrazit dopad neplatného a platného YAML, změnit inventář mezi náhledem a potvrzením. Starý plán musí být odmítnut.
2. Nejprve ověřit jednoduchý kontejner podle `deploy/distributed/smoke.yaml`, potom šablonu Login, Patch, Log, World a Map s oddělenými daty. Ověřit distribuci podepsané sady a přípravu obrazů na celém cílovém seznamu. Zkoušet nedostupný druhý uzel a vadný podpis ještě před údržbou.
3. Ověřit samostatnou opravu kompatibilní služby, aktualizaci statického modulu výměnou hostitele i výměnu dynamického modulu. Ověřit kompatibilní návrat a blokování při nevratné změně dat.
4. Zaznamenat identitu schvalujícího, rozsah, kroky, výsledky a kontrolu skutečného stavu. Opakovat provozní průchod na Linuxu a na Windows s Linux kontejnery.

**Přechod.** Přímý provozní příkaz Orchestrátoru na službu ani Docker není potřeba. Dokázat totéž při místním umístění i po pádu Agenta. Pro v1 neměnit cíle mezi původní a distribuovanou správou bez uzavření dosavadní trasy. Při selhání zastavit navazující kroky a postupovat podle deníku.

<a id="p5"></a>

## P5 · Dva hostitelé, jeden svět

**Práce Z09, Z10 a Z18 po propojení P2–P4.** Gateway drží připojení. Zprovoznit pevnou hranici, sousední kopie pro viditelnost, útok přes hranici, převod postavy a následně přesun celého regionu. Pro první pokus s čekajícím obchodem předání odložit do jeho vypořádání. U odpojení nejprve zjistit výsledek.

| Místo simulovaného pádu | Očekávaný výsledek |
|---|---|
| Před rezervací nebo v průběhu kopie | Přípravná kopie nemůže zapisovat. Zdroj pokračuje po ověření oprávnění. |
| Po uzavření T, rozhodnutí neznámé | Dotaz podle ID operace. Žádné odhadnuté převzetí. |
| Po potvrzení před aktivací cíle | Starý vlastník je zneplatněn. Obnovit cíl nebo další generaci od ověřené hranice. |
| Po aktivaci s opožděným vstupem | Zkontrolovat sekvenci i generaci. Přijatou změnu provést nejvýše jednou. |

**Druhá integrovaná ukázka.** Stejný průchod jako P3 na dvou uzlech plus souboj, obchod a změna vlastníka. Přerušit spojení při převodu. Porovnat výsledné projekce, účinky, pořadí zpráv a autority s místním během.

<a id="p6"></a>

## P6 · Adaptivní regiony a škálování

**Práce Z11 po P5.** Zopakovat přesun 1 → 1, dělení 1 → 2 a sloučení 2 → 1 při reprodukovatelné zátěži. Stabilní výkon porovnat s pevnými hranicemi včetně ceny přípravy. Vyzvat plánovač zvlášť pomalým SQL, náhlým přesunem hráčů a soustředěním do jediné buňky.

**Přechod.** V Observe uložit návrhy, v Assisted ověřit schválení i zneplatněný plán a v Automatic doložit omezení počtu změn, prodlevu, pozastavení při ztrátě údajů a návrat k pevnému režimu. Automatické navyšování počtu hostitelů musí projít schválenou politikou Orchestrátoru a Agentem. Při neprokázaném výkonovém přínosu ponechat automatiku vypnutou v provozu.

<a id="p7"></a>

## P7 · Převod provozu po funkcích

**Práce Z08 a Z19.** Inventuru, testy a oddělování pravidel lze zahájit hned po P0. Přenos administrativní trasy potřebuje P4. Zrušení původních povinností World a Map vyžaduje ověřenou distribuci a obnovu P5.

| Větev | Pořadí práce | Ověření před další funkcí |
|---|---|---|
| CT | Monitoring Log, Patch, Login, World a Map, dotazy, oznámení, plánované události, GM zásahy | Jedna trasa zápisu, doložený účinek a funkční klientské CT. |
| Hra | Pohyb a portály, postavy a statistiky, schopnosti, boj, efekty, AI, vyvolání a respawn | Shoda vstupů, viditelnosti, časů, nároků a příjemců paketů. |
| Data | Předměty, obchod, pošta, aukce, účty a úschovny, úkoly, NPC a postup | Uložení, odhlášení, restart, opakování příkazu a obnova bez duplikace. |
| MW a svět | Registrace, vstup, teleport, změna hlavní Mapy a kanálu, guildy, party, sociální stav, války, turnaje a další režimy | Přerušení v každém kroku. Po výměně zůstane jediná autorita a původní protokol klienta. |

Každou operaci vést přes stavy evidence → pasivní porovnání → výhradní přepnutí → ověření → odebrání staré trasy. Zápisy porovnávat jen na izolovaných kopiích. Při návratu nejprve uzavřít novou trasu, vypořádat neznámé výsledky a ověřit čitelnost dat. O návratu nerozhoduje pouhý timeout.

<a id="p8"></a>

## P8 · Přechod dat a provozní přejímka

**Práce Z14, Z18 a Z20.** Vyžaduje ověření všech dotčených funkcí, nacvičenou obnovu a vyhodnocení P0–P7. Produkční nasazení není součástí vytvoření těchto dokumentů.

### Zkušební migrace

1. Zjistit vazby účtů a světů, úplný seznam tabulek, procedur, triggerů, úloh, aplikací a nástrojů s přístupem k zápisu. Ověřit podobu zdrojových schémat, objem a provozní okno.
2. Obnovit konzistentní kopie do izolovaného prostředí. Zaznamenat ID zdrojového bodu, verzi převodu a rozsahy klíčů. Pomocí Npgsql COPY importovat po dávkách do pracovního schématu. Kontrolní součet a postup potvrdit s každou dávkou. Pokračovat pouze nad stejným bodem.
3. Porovnat normalizované řádky, vazby a částky po majitelích. Zkontrolovat seznam zvláštních případů v analýze. Vytvořit výchozí stav událostí, obnovit ho a přehrát scénáře hry.
4. Změřit délku exportu, kontrol a návratu. Nevejde-li se úplná kopie do okna, před novou zkouškou navrhnout CDC. Doložit navazující pozici každé databáze, pořadí transakcí, mazání a dostatečnou retenci. Pozice různých logů přímo nesrovnávat. Při mezeře nová úplná kopie.

### Rozhodnutí o přepnutí

- Zkontrolovat zálohu a skutečný pokus o obnovení. Uzavřít přihlášení, dokončit obchody, odhlásit relace, pozastavit úlohy a nechat doběhnout všechny fronty včetně zápisů dalších vlastníků. Ověřit nulové nedokončené operace a konečné uložení.
- Odebrat starým pisatelům přístup, ověřit klid zdrojů, pořídit společnou zálohu. Importovat do čistého cíle, případně doložit dosažení konce obou logů. Testovací databázi obsahující zkušební změny nepovýšit.
- S uzavřeným vstupem zopakovat kontroly. Ověřit připravenost nových služeb pouze pro čtení. Potvrzení musí zahrnovat přesný rozsah, verze služeb, otisk převodu, stav kontrol a poslední bezpečný bod návratu.
- **Před prvním provozním zápisem** při chybě prokázat čistý cíl, zablokovat nový přístup a teprve poté obnovit původní trasu.
- **Po prvním zápisu nebo při nejistotě** zachovat PostgreSQL, zastavit postižené operace a ověřit deník. Opravit službu nad stejnými daty nebo použít nacvičenou obnovu. Návrat na MS SQL vyžaduje samostatný zpětný přenos všech nových účinků a ověření.
- Ověřit přihlášení, vlastnictví, zdraví, fronty, konzistenci a samostatně schválit otevření provozu. Staré zdroje ponechat chráněné podle dohodnuté retence. Po skončení období návratu odebrat nepotřebná oprávnění.

### Co musí být rozhodnuto před provozem

| Rozhodnutí | Kdo dodá podklad | Kdy je potřeba |
|---|---|---|
| Přípustná odchylka odezvy a zdrojové nároky | Vývojář a správce z referenčního běhu | Před vyhodnocením P1, P5 a P6 |
| Doba obnovy, tolerance ztráty předběžného pohybu, režim zálohy a retence | Provozovatel a správce databáze z testu obnovy | Před P5 a znovu před P8 |
| Pravidla pro obnovu certifikátů, podpisy, párování a odvolání | Správce infrastruktury | Před víceuzlovým nasazením P4 |
| Podporované hostitelské systémy, kapacita, servisní okno a automatické akce | Provozovatel na základě laboratorních výsledků | Před zapnutím automatiky a přepnutím |

Po každém bodu zaznamenat, co skutečně prošlo, co bylo simulováno a co chybí. Nedostupný klient nebo databáze ponechává příslušnou položku otevřenou.
