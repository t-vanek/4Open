# 4Open · Zadání přepisu herního jádra

**Revize 12 · práce pro vývojáře a přejímka pro testera**
[Návrh](Navrh.md) · [Plán](Plan.md) · [Analýza pro programátora](Analyza-pro-programatora.md)

Dodat modulární jádro v C# na .NET 10 a postupně na něj převést dosavadní herní funkce. Zachovat stávajícího klienta a herní chování. Jeden logický svět musí fungovat v jediném procesu simulace i po rozdělení mezi více hostitelů. Instalace a provoz mají být dosažitelné z konzole. Každý provozní zásah na stroji provede jeho Agent.

**První předání programátorovi.** Začni Z01, poté realizuj prostorovou část Z03 a Z04 na původní Mapě. První změna má obsahovat referenční testy, čistý výpočet v `FourOpen.Game`, zapojení tří typů pohybu, úpravu sestavení a porovnání staré a nové cesty. Nezapínej při ní souběžně nový plánovač ani převod databáze. Pro další větve lze po Z01 připravit nezávislé testy. Celé zadání přesahuje první změnu.

## Mapa pokrytí

Každý řádek vede od rozhodnutí k úkolu s konkrétní kontrolou. Etapa uvádí hlavní bod přijetí. Závislosti a dřívější dílčí výstupy určuje plán. Všechny položky jsou zadání pro implementaci. Pilot či simulace samy položku neuzavírají.

| Návrh | Rozsah | Etapa | Rozbor | Úkol a ověření |
|---|---|---|---|---|
| [R01](Navrh.md#r01) | Výchozí stav a rozsah | [P0](Plan.md#p0) | [A1](Analyza-pro-programatora.md#a1) | [Z01](#z01) |
| [R02](Navrh.md#r02) | Agent provádí správu | [P4](Plan.md#p4) | [A4](Analyza-pro-programatora.md#a4) | [Z02](#z02) |
| [R03](Navrh.md#r03) | Objekty a komponenty | [P1](Plan.md#p1) | [A2](Analyza-pro-programatora.md#a2) | [Z03](#z03) |
| [R04](Navrh.md#r04) | Geometrie a viditelnost | [P1](Plan.md#p1) | [A2](Analyza-pro-programatora.md#a2) | [Z04](#z04) |
| [R05](Navrh.md#r05) | Hybridní smyčka | [P2](Plan.md#p2) | [A3](Analyza-pro-programatora.md#a3) | [Z05](#z05) |
| [R06](Navrh.md#r06) | Statické a dynamické moduly | [P2](Plan.md#p2) | [A3](Analyza-pro-programatora.md#a3) | [Z06](#z06) |
| [R07](Navrh.md#r07) | Komunikace a registrace | [P4](Plan.md#p4) | [A4](Analyza-pro-programatora.md#a4) | [Z07](#z07) |
| [R08](Navrh.md#r08) | Převod CT a MW | [P7](Plan.md#p7) | [A4](Analyza-pro-programatora.md#a4) | [Z08](#z08) |
| [R09](Navrh.md#r09) | Vlastnictví a meziregionový boj | [P5](Plan.md#p5) | [A3](Analyza-pro-programatora.md#a3) | [Z09](#z09) |
| [R10](Navrh.md#r10) | Předání relace a regionů | [P5](Plan.md#p5) | [A4](Analyza-pro-programatora.md#a4) | [Z10](#z10) |
| [R11](Navrh.md#r11) | Population a automatika | [P6](Plan.md#p6) | [A4](Analyza-pro-programatora.md#a4) | [Z11](#z11) |
| [R12](Navrh.md#r12) | Události a obnova | [P3](Plan.md#p3) | [A5](Analyza-pro-programatora.md#a5) | [Z12](#z12) |
| [R13](Navrh.md#r13) | EF Core a Npgsql | [P3](Plan.md#p3) | [A5](Analyza-pro-programatora.md#a5) | [Z13](#z13) |
| [R14](Navrh.md#r14) | Generování a převod dat | [P8](Plan.md#p8) | [A5](Analyza-pro-programatora.md#a5) | [Z14](#z14) |
| [R15](Navrh.md#r15) | Instalace čistého uzlu | [P4](Plan.md#p4) | [A7](Analyza-pro-programatora.md#a7) | [Z15](#z15) |
| [R16](Navrh.md#r16) | Terminál a YAML | [P4](Plan.md#p4) | [A7](Analyza-pro-programatora.md#a7) | [Z16](#z16) |
| [R17](Navrh.md#r17) | Životní cyklus Dockeru | [P4](Plan.md#p4) | [A7](Analyza-pro-programatora.md#a7) | [Z17](#z17) |
| [R18](Navrh.md#r18) | Odolnost a audit | [P5](Plan.md#p5) | [A7](Analyza-pro-programatora.md#a7) | [Z18](#z18) |
| [R19](Navrh.md#r19) | Herní moduly | [P7](Plan.md#p7) | [A6](Analyza-pro-programatora.md#a6) | [Z19](#z19) |
| [R20](Navrh.md#r20) | Vydání a důkazy | [P8](Plan.md#p8) | [A6](Analyza-pro-programatora.md#a6) | [Z20](#z20) |

## Pracovní balíky

<a id="z01"></a>

### Z01 · Výchozí stav a rozsah

Uložit identitu výchozího kódu a pilotních změn, herních dat, klienta a reprodukovatelné vstupy. Vytvořit záznam rozdílů a oddělit existující vady od regresí.

**Přijetí v P0.** Druhý vývojář zopakuje referenční průchod ze stejných dat. Neověřená část je označena. Sestavení ani test nevyžadují vlastní Package Registry či komplexní SDK. Odměny a pravidla zůstávají beze změny.

<a id="z02"></a>

### Z02 · Agent provádí správu

Zavést společnou cestu Admin → Orchestrátor → přidělený Agent → Controller nebo adaptér. Oprávnění vyhodnotit i na uzlu.

**Přijetí v P4.** Odepřít Orchestrátoru síťový přístup ke službám a socketu Dockeru. Spustit schválený restart lokální i vzdálené služby přes Agenta. Při vypnutém Agentovi výsledek zůstane nedostupný nebo neznámý, bez přímé náhradní cesty. Při výpadku správy funguje oprávněná simulace dál.

<a id="z03"></a>

### Z03 · Objekty a komponenty

Zavést odlišné identity výskytu, postavy a relace, typované komponenty a systém s omezeným pohledem. Zavést vazbu na vlastníka přivolané bytosti a odlišit řízení AI.

**Přijetí v P1.** Vytvořit dva typy se stejným číselným ID. Změna jednoho nezasáhne druhý. Po zániku a znovuzrození starý povel selže. Při technickém přesunu se identita zachová. Jediný vlastník stavu je dohledatelný.

<a id="z04"></a>

### Z04 · Geometrie a viditelnost

Převzít geometrii a uspořádaný rozdíl ze tří cest MapGrid. Napojit adaptér zachovávající vstupní kontroly a původní sekvenci zpráv.

**Přijetí v P1.** Provést scénář S1 níže. Spustit GridTests, MovementChatTests, SummonTests a SwitchGateTests i ověření s klienty. Porovnat pořadí, příznaky, adresáty a alokace. Pro stejné buňky se změní poloha i bez nové viditelnosti.

<a id="z05"></a>

### Z05 · Hybridní smyčka

Zavést frontu regionu, plánování termínů, výhradní vykonání, řízené hodiny, omezení práce, rezervované dokončení a korektní vypnutí.

**Přijetí v P2.** Provést scénář S2 s jedním i více pracovníky. Nikdy neběží dva zapisovatelé téhož regionu. Plná fronta neztratí časovač, přijatý trvalý příkaz, dokončení SQL ani odpojení. Žádné hladovění a nekontrolovaný růst paměti.

<a id="z06"></a>

### Z06 · Statické a dynamické moduly

Zavést explicitní registraci statického modulu a bezpečný životní cyklus podepsané dynamické knihovny. Kontrolovat oprávnění, závislosti, formát a převod stavu.

**Přijetí v P2.** Vyměnit PopulationReporter během běhu. Po výměně je právě jeden aktivní časovač a odběr. Odmítnout chybný podpis, nekompatibilní verzi, cyklus závislostí a nepřevoditelný stav. Při selhání uvolnění vyžádat plán restartu.

<a id="z07"></a>

### Z07 · Komunikace a registrace

Zavést verzovanou obálku, ověřený přenos, vyhledání podle schopnosti a rozsahu, hybridní registraci, snímky adresáře a přenos změn.

**Přijetí v P4.** Přijmout prázdný uzel, neovládat cizí kontejner, odmítnout konflikt a starou relaci. Vynechat jednu revizi a potvrdit vyžádání snímku. Ověřit odmítnutí neznámé verze a záměny prostředí. Změna cíle zruší schválení skupinové operace.

<a id="z08"></a>

### Z08 · Převod CT a MW

Vést inventář každé zprávy a převést ji se schválením jedné cesty zápisu. Ověřit Log, Patch, Login, World i Map. Zahrnout řídicí relaci, GM, události a obnovení závislostí.

**Přijetí v P7.** Porovnat čtení, odpojit relaci před a po provedení, ověřit účinek podle ID. Starou cestou neopakovat neznámý zápis. Původní klient se přihlásí, projde teleportem i změnou kanálu. Patch a UDP logy fungují. Zrušení každého handleru má důkaz o náhradě.

<a id="z09"></a>

### Z09 · Vlastnictví a meziregionový boj

Implementovat adresář světa, časově omezené právo, generace, hraniční repliky a vyhodnocení zásahu u cíle.

**Přijetí v P5.** Rozdělit síť při útoku, vynutit pozdní návrat původního vlastníka. Jeho zápis i výstup jsou odmítnuty. Změnit region cíle mezi přijetím a vyhodnocením. Opakování akce nezpůsobí další poškození nebo odměnu. Chybějící historie nesmí vyrobit zásah odhadem.

<a id="z10"></a>

### Z10 · Předání relace a regionů

Implementovat číslované vstupy Gateway, předání postavy, samostatnou herní teleportaci a protokol přesunu, dělení a slučování.

**Přijetí v P5.** Provést scénář S3. Přechod mezi regiony nemění kanál, neúčtuje teleport a nevytváří druhou postavu. Po každé fázi poruchy je rozhodnutí čitelné podle ID. Každá buňka má ve zveřejněném rozložení právě jeden region.

<a id="z11"></a>

### Z11 · Population a automatika

Dodat PopulationReporter, službu, dotaz z konzole přes Agenta a plánovač s režimy Observe, Assisted a Automatic. Místní sběr a projekci dodat už v P2.

**Přijetí v P6.** Provést scénář S4. Při pomalém SQL se svět nerozdělí pouze na základě dlouhého kroku. Při doloženém přínosu provést dělení, přesun a sloučení s limitem a prodlevou. Přidání kontejneru mimo povolenou kapacitu je zablokované.

<a id="z12"></a>

### Z12 · Události a obnova

Definovat proudy, pořadí, očekávané verze, ID příkazů, snímky, obnovu modulů a přestavbu projekcí. Každý následně převáděný herní modul dodá totéž.

**Přijetí v P3.** Porovnat nepřerušený stav, přehrání od počátku a obnovu ze snímku. Vynechat událost, poškodit snímek, vrátit starou verzi modulu. Systém použije úplnou zálohu nebo pozastaví oblast. Bez druhého rozeslání zásilky a bez přepsání novějšího inventáře.

<a id="z13"></a>

### Z13 · EF Core a Npgsql

Dodat interní adaptéry úkolu a obchodu, trvalé doklady výsledků, kontroly verzí, zásilky a doručování zpráv po potvrzení.

**Přijetí v P3.** Provést scénář S5 na skutečné PostgreSQL a porovnat s oddělenou MS SQL. Ověřit, že Npgsql příkazy a EF Core používají stejné připojení a transakci. Opakované doručení zprávy nezpůsobí další změnu.

<a id="z14"></a>

### Z14 · Generování a převod dat

V P3 dodat první generované mapování, validaci a návrh migrace. Dále převést izolované kopie všech propojených databází podle P8. Připravit provozní postup a zpětnou kontrolu.

**Přijetí v P8.** Opakované generování beze změny nevytvoří nový rozdíl. Odmítnout zápis do cizího schématu. Scénář S6 projde včetně obnovy a zastavení při neshodě. Ostrý převod má samostatný plán, zálohu a schválení.

<a id="z15"></a>

### Z15 · Instalace čistého uzlu

Připravit podepsanou sadu Agenta s Controllerem. První uzel založí prostředí, autoritu, úložiště, Orchestrátor a MFA. Další uzel připojit odchozím spojením po ověřeném párování.

**Přijetí v P4.** Na čistém stroji s Dockerem a Compose nainstalovat pouze sadu Agenta. Při převzetí pilotu prokázat jediného správce kontejneru i po restartu. Přerušit inicializaci a pokračovat bez druhé autority. Neplatná, opakovaná nebo prošlá pozvánka a záměna CSR se odmítnou. Ověřit rotaci a odvolání.

<a id="z16"></a>

### Z16 · Terminál a YAML

Zachovat v1 a zavést samostatnou validaci v2, náhled, potvrzení, audit a stav po připojení. Vše ovladatelné z konzole včetně údržby a úprav souboru.

**Přijetí v P4.** Provést S7. Chybné odsazení, neznámé pole, neplatná reference, změna inventáře nebo oprávnění a prošlý kód nesmějí změnit stav. V1 odmítne v2 a dál přijme svůj původní vzor.

<a id="z17"></a>

### Z17 · Životní cyklus Dockeru

Zavést přípravu závislostí a konfigurace, ověřený výběr OCI obrazů, kontrolované spuštění, aktualizaci, údržbu, odstranění a návrat.

**Přijetí v P4.** Nedostupný uzel zabrání odstávce. Ověřit změnu služby bez restartu nesouvisejícího hostitele, výměnu statického modulu, offline sadu, zamítnutí nekompatibilního návratu a zachování svazku při odstranění. Výsledek startu a připravenost mají oddělené důkazy.

<a id="z18"></a>

### Z18 · Odolnost a audit

Zavést pozastavení při ztrátě pravomoci, deník výsledků, diagnostiku, zálohy správy i světa a řízenou obnovu.

**Přijetí v P5.** Provést S3 i výpadek databáze, správy, Gateway a Agenta. Obnovit zálohu na jiném izolovaném stroji. Ověřit identitu, čas posledního obnovitelného bodu a absenci tajných hodnot v YAML, hlášení i auditu.

<a id="z19"></a>

### Z19 · Herní moduly

Převádět funkční celky v pořadí P7. Pro každý doložit vstupy, komponenty, jediného vlastníka, události, datové schéma, obnovu a návrat.

**Přijetí v P7.** Provést S8. Porovnat včetně chybových cest. Bez svévolné změny pravidel. World a Map vyřadit až při úplném pokrytí jejich zbývajících povinností a kontrole klientem.

<a id="z20"></a>

### Z20 · Vydání a důkazy

Zkompletovat protokoly z každého kroku, audit převodu, přehled nedostatků, měření, zkoušku obnovy a rozhodnutí o nasazení.

**Přijetí v P8.** Každý bod má stav a důkaz. Ověřit Linux a Windows, skutečné databáze, dva klienty, provoz na jednom i dvou uzlech a přenos pod zátěží. Nepřekročit schválené rozpočty. Neprovedenou kontrolu nevydávat za splněnou.

## Přejímací scénáře

### S1 · Mřížka a pořadí

Použít stejnou instanci mapy, kanál a Z. Pozorovatelé A, B, C stojí na X = 32, 96, 160. Pohybovat sledovanou entitou podle tabulky. Při testu hráče nezapočíst vlastní relaci. Test platí pro viditelnost po buňkách. Zvlášť testovat konkrétní zprávy s filtrem vzdálenosti.

| X | Buňka X | Pozorovatelé | Změna |
|---|---|---|---|
| 63 | 0 | A, B | Výchozí stav |
| 64 | 1 | A, B, C | Přibude C |
| 95 a 127 | 1 | A, B, C | Pouze poloha |
| 128 | 2 | B, C | Odejde A |
| 127 | 1 | A, B, C | Přibude A |
| 63 | 0 | A, B | Odejde C |

Zopakovat s hráčem, monstrem a přivolanou bytostí. Dále ověřit hranici Z, změnu obou os, roh mapy, hodnoty těsně pod a přesně na hranici, různé mapy a kanály, odstranění a opětovné přihlášení. U hráče ověřit i změnu viditelnosti brány, spínače a vyvolaných objektů. Posloupnost odpovědí porovnat s původním záznamem.

### S2 · Čas, fronty a dokončení

Řízené hodiny umístí pohyb těsně před časovač. Ve stejném termínu vyprší efekt a nastane regenerace. Spustit obě pořadí současného paketu a časovače. Výsledek porovnat pro odpovídající pořadí s původním serverem. Zkontrolovat HP, MP, konec buffu, časování AI, vypršení úkolu a cooldown. Opakovat po přetečení původního 32bitového času.

Zpozdit jeden zápis například o 200 ms, naplnit běžnou frontu a vložit zprávu při uvolnění pracovníka. Vyvolat odpojení i žádost o přesun. Ověřit postup nezávislých hráčů, právě jedno dokončení, žádnou ztracenou časovou práci, vypořádání rezervace a odložení konfliktu. Zaznamenat maximum současných vykonavatelů na region, počet odmítnutí a paměť.

### S3 · Pád během přesunu

Použít dva hostitele, jednu Gateway, jeden kanál a dvě sousední oblasti. Při souboji na hranici a rozpracovaném obchodu změnit směr hráče. Zopakovat s přesunem oblasti, dělením a sloučením. Přerušit zdroj, cíl i doručení odpovědi v bodech tabulky P5. Zkusit zápis staré generace. Vyhodnotit generace, poslední sekvenci, pokrytí buněk, počet nároků a konečné vlastnictví. Opakovat s legitimní změnou kanálu a odpojením během teleportu.

### S4 · Odhad obsazenosti a zatížení

Načíst [Population.v1.cases.json](Population.v1.cases.json). Celých 21 řádků tvoří **jeden návazný scénář**. Použít jeden rozsah `scope`, řízené sekundy `at`, význam sloupců v `columns` a po každém vstupu porovnat celou čtveřici `expect`. Verze testovacích dat je nezávislá na verzi YAML.

- `assign` nahradí celé rozložení. Stejné ID, vlastník, generace a nezměněné hranice dovolí ponechat vzorek. Hranice ponechaných ID jsou v tomto scénáři stálé. `restart` vyprázdní předchozí měření.
- `sample` musí odpovídat aktivnímu přiřazení a mít vyšší sekvenci ve stejné generaci. Použít identitu z ověřeného spojení. Odmítnout záporné hodnoty a při nulové odchylce hodin stáří alespoň 15 s. `tick` vyvolá kontrolu bez nové zprávy.
- `Complete` vrací odhad s úplným pokrytím. `Partial` vrací součet známých hodnot. `Empty` znamená známé rozložení bez hodnot. `Unknown` platí při `directoryUnavailable`. Skutečná nula se liší od `null`.
- Po rozdělení R10 klesne známý počet z 200 na 80 a pokrytí na 1/3. Pozdní vzorek R10 nic nezmění. Po R11 = 35 a R12 = 85 se vrátí 200 při 3/3. Zopakovat se shodnými ID ve dvou kanálech a dvou světech. Přidat zpoždění, odchylku hodin a mezeru verzí.
- Samostatně měřit náhlý příchod hráčů, výpadek reportéru, přetížení SQL a přetížení jediné buňky. Vyhodnotit cenu přesunu, hysterezi a důvod každého rozhodnutí plánovače.

### S5 · Ekonomika a společná transakce

T-842 a Q-17 jsou testovací označení. Částky ani odměny nemění nastavení hry.

| Vstup nebo porucha | Co prokázat čtením z nové relace po restartu |
|---|---|
| T-842, Alice prodává Bobovi meč 417 za 30, výchozí částky 100 a 200 | Alice 130, Bob 170, součet 300, jediný meč u Boba a jediný výsledek. |
| Odpověď po potvrzení zmizí, poté stejná žádost a pokus změnit cenu na 40 při stejném ID | Vrátí se původní výsledek. Změněný požadavek je odmítnutý. Stav zůstává stejný. |
| Stará verze inventáře, obsazený slot nebo nedostatečný zůstatek | Obě strany zůstanou konzistentní. Starý úplný snímek nevrátí předmět původnímu majiteli. |
| Q-17, selhání po zápisu EF Core před vydáním pošty přes Npgsql | Úkol otevřený, nula zásilek, žádné potvrzení úspěchu. |
| Q-17, dva souběžné pokusy, ztracená odpověď, další pokus s novým ID po vyzvednutí zásilky | Pro tentýž nárok jediná vydaná zásilka. Nový oprávněný běh opakovatelného úkolu lze dokončit. |

### S6 · Převod dat a obnova

Přerušit import uprostřed dávky, opakovat ho a následně zkusit pokračovat s jiným zdrojovým bodem. Vložit do testovací kopie chybu vlastníka při zachování součtů, nevyřízený záznam fronty a kolizi jména. Každý případ musí zabránit přepnutí. Porovnat normalizované řádky včetně předmětů v úschovně a poště. Ověřit zneplatnění původních relací, nové přihlášení, generování dalšího ID, obnovu do zvoleného času a přehrání událostí. Doložit odlišné reakce před a po prvním provozním zápisu PostgreSQL dle P8.

### S7 · Terminál a nasazení

Začít na čistém uzlu s jedinou sadou Agenta. Připojit druhý uzel. V interaktivním terminálu otevřít místní soubor i serverovou revizi, použít nápovědu, hledání, odsazení, vyjmutí, vložení, zpět, znovu a uložení. Ověřit Ctrl+O bez nasazení, F5 s rozdílem a F6 s kódem. Zrušit náhled pomocí Esc, poté schválit nový a přerušit sledování. Po přihlášení dohledat operaci pomocí `wait` a `history`.

Ověřit `maintenance on`, `maintenance warmup` a `maintenance off` s chybějícím i platným potvrzením. Odmítnout přeskočení uložení a otevření bez vlastníka. Ověřit ruční návrat starší deklarace jako novou revizi. Vyvolat chybu druhého uzlu a výpadek po Docker příkazu. Zkontrolovat audit, svazky a připravenost. Ověřit jediného aktivního vlastníka a prokázat, že se nejasná operace neopakuje naslepo.

### S8 · Průchod referenčním klientem

Na izolovaném světě se stejnými daty porovnat původní a převedenou cestu. Každý dodaný celek musí mít úspěšný i odmítnutý vstup, test odpojení a kontrolu po opětovném připojení.

1. Patch, přihlášení, účty, druhý faktor, vytvoření, výběr, opětovné načtení a odstranění testovací postavy.
2. Vstup, pohyb, skok, viditelnost, přechod hranice, portál, změna mapy a kanálu.
3. Dovednost, boj, expirace, regenerace, smrt, oživení, přivolání, AI, respawn, zkušenost a nárok na kořist.
4. Výbava, inventář, obchod, aukce, zásilka, úschovna a opakovaný přístup k vyzvednuté odměně.
5. NPC, postup a časovaný úkol, skupina, chat, guilda, sdílený stav a relevantní oficiální režimy podle referenčního profilu.
6. Odhlášení, restart, opětovné připojení, kontrola stavu a ověření správy při nedostupném uzlu.

## Podoba předání

Pro každé Z vyplnit stav **nezačato / rozpracováno / ověřeno / blokováno**. Příklad záznamu je šablona. Skutečný běh musí uvést odkazy na logy bez přihlašovacích údajů.

| Položka | Vyplnit při předání |
|---|---|
| Identita | Z, revize, digest obrazu, verze dat, klient, platforma, topologie, datum a odpovědná osoba |
| Provedení | Vstupy, předpoklady, příkazy, stav před a po, očekávaný výsledek, skutečný výsledek |
| Druh důkazu | Jednotkový test, simulace, skutečná databáze, Docker na konkrétním OS, klient, nasazení |
| Měření | Odezva, fronty, zátěž a obnova proti dohodnutému limitu a stejnému referenčnímu scénáři |
| Riziko | Známý rozdíl, nedostupná kontrola, dopad, odpovědnost, způsob zastavení a návratu |

Přijetí změny vyžaduje kód, testy, provozní postup, záznam kompatibility dat a vyhodnocení návratu pro dotčené funkce. Přijetí celku vyžaduje uzavření všech kritických cest. Nedostupná databáze, zelená sada bez provedeného dotazu nebo interaktivní model v HTML nenahrazují potřebné provozní důkazy.
