# 4OpenAdmin · Vizuální styl 0.1.20

Desktopová aplikace používá Avalonia 11.3.23 a .NET 10. Spuštění sestaveného balíčku v grafickém prostředí zajišťuje příkaz `dotnet 4OpenAdmin.Avalonia.dll`. Po ověření [profilu prostředí](../../DISCOVERY.md) se zobrazí jméno prostředí a pole pro jméno a heslo. TControl.Host 2.0.0-preview.10 podle nastavení účtu vyžádá kód MFA v dalším kroku. Pokud je stejný účet aktivní v konzoli, nejprve se z ní odhlaste.

## Rozložení

Na přihlášení je původní ilustrace 4Open z `.github/assets/4Open-README.png`. Soubor v `Assets/4Open.png` je její nezměněná kopie. Navigace zobrazuje výřez se zlatým logem. Pod ním jsou moduly dostupné pro danou verzi serveru a ve spodní části prostředí, stav spojení a AutoStart. Oprávnění vyhodnocuje TControl. Nedostupné moduly zůstávají rozpoznatelné v navigaci.

Přihlašovací okno má velikost 960 × 620, minimálně 460 × 540. Levá část používá původní logo vyříznuté maskou z `Assets/4Open.png` a hrad z `Assets/Modules.png`. Při šířce pod 740 nebo výšce pod 586 se logo a stav serveru přesunou do horního pruhu. Stav ukazuje dostupnost serveru, verze je v nápovědě loga. Vpravo mají pole a hlavní i vedlejší tlačítka společnou šířku do 382. Stav, chybová zpráva a zrušení mají vyhrazený prostor pod formulářem. Tab začíná jménem a heslem. Podržení oka zobrazí heslo, ztráta aktivity je skryje. Ve Windows se přechody řídí systémovou volbou animací. Při kontrole vzhledu ověřte oba motivy, MFA, obnovu, CAPTCHA, blokaci a modul Bezpečnost pomocí [testů přihlášení](../../tests/4OpenAdmin.Avalonia.Tests/LoginDesignTests.cs) a [testů zabezpečení](../../tests/4OpenAdmin.Avalonia.Tests/SecurityTests.cs).

Výchozí velikost hlavního okna je 1200 × 800, minimální 860 × 650 v logických jednotkách. Navigace má šířku 160, 178 nebo 198. Záhlaví má výšku 104, v nízkém okně 82. Vnější odsazení začíná na 16. Pod šířkou 980 bodů pracovního prostoru se seznam služeb a detail střídají. Delší obsah má vlastní svislý posuvník.

## Diagnostika spojení

Ve vývojové verzi 0.1.12-dev přibyl pátý modul Diagnostika. Boční panel ukazuje stav slovem i barvou, odezvu, délku spojení a stáří dat. Při výpadku zde zůstává na stejném místě délka výpadku, číslo pokusu, odpočet a tlačítko Připojit ihned. V diagnostice lze zobrazit historii, průběh odezvy a stav obnovy tokenu. [Test rozložení](../../tests/4OpenAdmin.Avalonia.Tests/ConnectionPanelTests.cs) vykresluje oba stavy v obou velikostech okna.

## Přehled služeb

Čtyři tlačítka se souhrnnými počty slouží jako filtry. Pod nimi je místo pro nejdůležitější problém a další krok. Každý řádek má značku typu, název, hostitele nebo krátké vysvětlení problému a jeden slovně vyjádřený provozní stav. Pod šířkou seznamu 842 bodů se skryje sloupec skupiny a čas odpovědi. Hráči a odezva zůstávají vidět.

Detail má při zobrazení vedle seznamu šířku 420 až 470 bodů. Karty Přehled, Výkon, Závislosti a Historie oddělují zásahy od diagnostiky. V topologii ukazuje šipka směr vlivu. Zlatooranžová zvýrazňuje vazbu k ověření, stav vysvětluje text na kartě.

U služby v režimu Docker zobrazte v detailu název cíle a dostupné akce podle stavu a oprávnění. Zastavení má červené tlačítko vedle restartu. Obnovení spojení patří na samostatný řádek. V náhledu zachovejte podtržítka v názvu služby a ukažte dopad na hráče. [Testy](../../tests/4OpenAdmin.Avalonia.Tests/DockerActionTests.cs) vykreslují běh, náhled restartu a zastavenou službu v oknech 860 × 650 a 1200 × 800.

## Ilustrace a ikony

Pro moduly vznikly čtyři nové ilustrace podle původního banneru. Jsou uložené v jednom obrázku `Assets/Modules.png` v mřížce 2 × 2. Příslušné výřezy definuje ImageBrush v `Theme/Palette.axaml`. Text záhlaví je samostatný a zůstává čitelný díky tmavému přechodu zleva. Obrázky se načítají z knihovny aplikace i bez přístupu k internetu.

| Modul | Motiv | Prostředek | Vektorová ikona |
|---|---|---|---|
| Služby | Město v horách | Citadel | ServerIcon |
| Předměty | Truhla s poklady | Treasury | GemIcon |
| Oznámení | Poštovní sokol | Courier | HornIcon |
| Operace | Otevřená kronika | Archive | BookIcon |

Jednobarevné ikony používají mřížku 24 × 24 a zaoblené tahy o síle 1,7. Ikony v navigaci vždy doprovází název modulu. Pro World, Map a Relay používáme samostatné značky.

## Barvy a písmo

| Prostředek | Barva | Použití |
|---|---|---|
| Night | #0B1522 | Pozadí okna a vstupních polí |
| Rail | #0E1B2A | Boční navigace |
| Surface | #132337 | Pracovní panely |
| Raised | #192C40 | Záhlaví tabulek, řádek pod kurzorem |
| Gold | #F4C982 | Aktivní ikona, výběr a hlavní akce |
| Ivory | #FFE6B4 | Nadpisy a vybraný modul |
| Body | #EDF2F7 | Obsah tabulek a formulářů |
| Muted | #A7BBCF | Nápověda, popisky a čas |
| Jade | #70D8BC | Připojeno, plný bod |
| Amber | #FFC17A | Upozornění a zpoždění |
| Danger | #FF978B | Odpojení a destruktivní akce |

Nadpisy používají patkové písmo Georgia s náhradami Noto Serif a DejaVu Serif. Rozhraní používá vložené písmo Inter. Záhlaví má velikost 30, nadpisy panelů 20, obsah 14 a popisky 13. Barvu stavu vždy doplňuje text. Zlaté tlačítko označuje hlavní akci. Zastavení má vlastní styl `danger`. Při potvrzení má výchozí fokus volba Zrušit. Stav Odesláno potvrzuje zápis do spojení s herní službou. Zobrazení zprávy hráčům nelze ověřit.

## Přidání modulu

Barvy, geometrie a obrazové výřezy patří do `Theme/Palette.axaml`. Pravidla ovládacích prvků a stavů jsou v `Theme/Controls.axaml`. Nové záhlaví převezme styl `banner`, pracovní panel `frame` a hlavní tlačítko `primary`. Následující příklad používá existující motiv.

```xml
<Grid RowDefinitions="Auto,*">
  <ContentControl Classes="banner" Background="{StaticResource Archive}"
                  Content="Operace" Tag="Historie a výsledky oznámení"/>
  <ContentControl Grid.Row="1" Classes="frame" Margin="16">
    <TextBlock Classes="heading" Text="Historie oznámení"/>
  </ContentControl>
</Grid>
```

## Kontrola vzhledu

Z kořene repozitáře spusťte testy Avalonia Headless se Skia. Snímky vzniknou v dočasné složce mimo zdrojové soubory. Testovací data umožňují kontrolovat i poruchy bez připojení k živým službám.

**PowerShell**

```powershell
$env:ADMIN_TEST_FRAMES = Join-Path ([System.IO.Path]::GetTempPath()) "4OpenAdmin-frames"
New-Item -ItemType Directory -Force -Path $env:ADMIN_TEST_FRAMES
dotnet test Tools/4OpenAdmin/tests/4OpenAdmin.Avalonia.Tests -c Release
Get-ChildItem -Path $env:ADMIN_TEST_FRAMES -Filter "*.png"
```

**Bash**

```bash
frames="$(mktemp -d)"
ADMIN_TEST_FRAMES="$frames" dotnet test Tools/4OpenAdmin/tests/4OpenAdmin.Avalonia.Tests -c Release
printf '%s\n' "$frames"
```

### Hláška a další krok

V okně 860 × 650 má správce i při aktivním filtru vidět název služby, skupinu, příčinu a další krok. Hláška má říct, co se stalo a co správce může udělat. Interní kódy a ID patří do podrobností. Účtu pouze se čtením nabídněte postup odpovídající jeho oprávněním.

![Přehled při neuloženém nastavení restartu Map 01 s akcí Přejít k opravě](../../docs/images/attention-small.png)

[ServiceAlertTests](../../tests/4OpenAdmin.Avalonia.Tests/ServiceAlertTests.cs) vytvářejí také `action-result.png` pro částečný výsledek zásahu. Ověřte, že z hlášky lze otevřít správnou službu a že přečtení výsledku neskryje trvající závadu.

Při porovnání `attention-offline.png` a `attention-recovered.png` zkontrolujte stejný dotaz a filtr K řešení. Během výpadku má být řádek označen jako neověřený. Na `group-read-only.png` zůstává dostupný detail služby a hláška odkazuje na správce. Na `group-repair-only.png` má být přímo v detailu jediné tlačítko opravy.

### Klávesnice v seznamu služeb

Řádek s fokusem má světlejší pozadí. Enter otevře stejný detail jako šipka řádku a přesune fokus na volbu Zavřít detail. Escape vrátí fokus na původní službu. Po seřazení seznamu musí zůstat zvýrazněná stejná služba. Porovnejte snímky `keyboard-list-860` a `keyboard-detail-1200`.

### Topologie a detail

Na kartě Závislosti oddělte souhrnný počet spojení Worldu od stavu vazby na konkrétní Mapu. U měření zobrazte název Worldu a čas. Při změně spojení zobrazte čekání na měření, při skutečně naměřené nule zobrazte 0.

U vybrané služby musí být rozpoznatelný směr vazeb, skupina a dopad zásahu. Šipky vedle názvu mění službu. Šipky vedle počtu stran přepínají zobrazené vazby. Otevření uzlu samo o sobě neprovádí zásah.

![Druhá stránka vazeb World 02 a dopad jeho zastavení na automatické restarty Map](../../docs/images/connections.png)

Obě ukázky pocházejí z testovací relace ve verzi 0.1.10. Při další změně porovnejte také `monitor-offline.png`, `performance.png`, `service-history.png` a `review-small.png`. Ověřte ovládání klávesnicí, účet pouze se čtením a potvrzení po změně zprávy. Skutečné škálování ve Windows vyžaduje [samostatnou kontrolu](../../docs/ROADMAP.md).

## Upozornění

Zlatý zvoneček má ve všech modulech stejné místo vpravo nahoře. Odznak a tečka v řádku značí nepřečtené zprávy. Ikona, popisek a barva samostatně vyjadřují stav. Panel nepřerušuje práci operátora, otevírá se na vyžádání. Při potvrzení zásahu má přednost kontrola náhledu. Escape zavře nejprve panel a vrátí fokus zvonečku.
