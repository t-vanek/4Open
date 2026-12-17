# P3 · První mapování postavy

Vzorek [R14](Navrh.md#r14) a [Z14](Zadani.md#z14) převádí pět číselných polí aktivní postavy z `TGame_gsp.dbo.TCHARTABLE` do oddělené tabulky `game.legacy_character`. [Deklarace v1](../../scripts/GameMigration/legacy_character.v1.json) určuje zdroj, cíl, složený klíč a verzi souběhu. [Generátor](../../scripts/GameMigration/generate.py) vytváří [model a mapování EF Core 10](../../Servers/FourOpen.Game.Persistence/Generated/LegacyCharacter.g.cs) a [návrh DDL pro PostgreSQL](../../Servers/FourOpen.Game.Persistence/Generated/legacy_character.v1.sql). K databázi se nepřipojuje.

## Původ dat

[GameDatabase.cs](../../Servers/TMapSvr.Net/TMap.Data/GameDatabase.cs) v `CharSql` vybírá `bDelete = 0`. Typy v tabulce odpovídají vazbám parametrů `TSaveChar` v `SaveCharAsync`. Fyzické schéma zálohy je třeba ověřit zvlášť. [SqlExtensions.cs](../../Servers/TMapSvr.Net/TMap.Data/SqlExtensions.cs) ukazuje převod znaménkových hodnot na `uint` a `ushort`. Při zápisu do PostgreSQL se nejdřív zachová celý bitový vzor a pak se číslo rozšíří. Například `wMapID = -1` přejde na 65 535.

| Zdroj | Vazba SQL Serveru | Cíl PostgreSQL | Přijatý rozsah |
|---|---|---|---|
| `dwCharID` | `int` | `character_id bigint` | 1 až 4 294 967 295 |
| `bLevel` | `tinyint` | `level smallint` | 0 až 255 |
| `wMapID` | `smallint` | `map_id integer` | 0 až 65 535 |
| `dwHP`, `dwMP` | `int` | `hp bigint`, `mp bigint` | 0 až 4 294 967 295 |

Rozsahy vyjadřují reprezentaci dat. Povolenou úroveň ve hře určují dosavadní pravidla. [Vstup na Mapu](../../Servers/TMapSvr.Net/TMap.Data/MapEntryStore.cs) odmítá nulové ID postavy. Nulové HP a MP se zachovají.

Klíč tvoří `(world_id, group_id, character_id)`. Neprázdné UUID světa dodá správce převodu podle schváleného přiřazení zdrojů. [Login](../../Servers/TLoginSvr.Net/TLogin.Data/GlobalDatabase.cs) načítá `TGlobal_gsp.dbo.TGROUP.bGroupID` v rozsahu 1 až 255 a [pro každou skupinu vybírá databázi](../../Servers/TLoginSvr.Net/TLogin.Server/LoginWorker.cs). [Migrace 008](../../Database/migrations/008_reseed_char_id_past_orphans.sql) dokládá lokální číslování postav. Dvě skupiny tedy mohou mít stejné číslo postavy. Před importem je nutné ověřit vazbu každé skupiny na databázi, včetně skupin se společným zdrojem.

## Opakování z kořene repozitáře

Stačí Python 3.9 nebo novější se standardní knihovnou. Poslední příkaz vyžaduje .NET 10 a balíčky testovacího projektu.

```sh
python3 -B scripts/GameMigration/generate.py --check
python3 -B -m unittest discover -s scripts/GameMigration -v
dotnet test Servers/FourOpen.Game.Persistence.Tests/FourOpen.Game.Persistence.Tests.csproj -c Release --filter FullyQualifiedName~GeneratedMappingTests
```

Bez `--check` generátor vytvoří chybějící výstupy. Shodné soubory ponechá včetně času změny. Při rozdílu proti existující v1 skončí před zápisem. Odmítne cizí schéma, jinou tabulku, změnu klíče, chybějící pole i přidané příkazy. Samotné DDL obsahuje jediný `CREATE TABLE` v předem připraveném schématu `game`. Existující tabulka vyvolá chybu, aby nešlo přehlédnout jinou strukturu.

## Izolovaná PostgreSQL

Pro integrační testy spusť v prostředí s Dockerem a .NET 10 příkaz `python3 -B scripts/GamePersistence/run.py`. [Runner](../../scripts/GamePersistence/run.py) ověří vygenerované soubory, sestaví testy a vytvoří dočasnou PostgreSQL 17. Po [založení schémat](../../Servers/FourOpen.Game.Persistence/Migrations/001_local.sql) nasadí vygenerovaný návrh SQL a [přidělí testovací roli](../../scripts/GamePersistence/lab.sql) oprávnění k datům. Po skončení odstraní kontejner i jeho svazek.

[MigrationRoundtripTests](../../Servers/FourOpen.Game.Persistence.Tests/MigrationRoundtripTests.cs) v první fázi zapisují syntetické řádky přes EF Core do skutečné databáze. Z nového kontextu ověří shodná ID ve dvou skupinách a světech, mezní hodnoty, opakování beze změny a konflikt dvou zápisů. Zkoušejí také překročení limitu HP a odmítnutí vytvoření tabulky pod rolí `four_open_lab`. Po restartu PostgreSQL spouští runner samostatné `RestartTests`. Při běžném `dotnet test` bez připojení laboratoře se testy označené `PostgresFact` přeskočí.

## Kompatibilita a zbývající ověření

`LegacyCharacter.FromSource` ověřuje identitu a rozsahy. Cílová `revision` začíná na 1. `ApplySource` ji zvýší při změně hodnot. EF Core ověřuje předchozí verzi při zápisu. Tato verze nezaručuje pořadí zdrojových snímků. Nová tabulka nezasahuje do stávajících zápisů Mapy, událostí ani formátu snímků. Změny v1 vyžadují nový posouzený návrh. DDL má provádět oddělený migrátor přes Agenta.

Otevřené zůstává ověření skutečných typů a hodnot NULL v obnovené kopii MS SQL, stav smazaných postav, vazby účtů, souběžní pisatelé, fronty, konzistentní bod exportu a kontrola importu proti zdroji. Dávkový převod, obnova, [S6](Zadani.md) a provozní přepnutí patří do [P8](Plan.md#p8). Tento vzorek nepřevádí produkční data.
