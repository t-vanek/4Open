# 4OpenAdmin · Vizuální styl 0.6.3

Desktopová aplikace používá Avalonia 11.3.23 a .NET 10. Spuštění sestaveného balíčku v grafickém prostředí zajišťuje příkaz `dotnet 4OpenAdmin.Avalonia.dll`. Po ověření [profilu prostředí](../../DISCOVERY.md) se zobrazí jméno prostředí a pole pro jméno a heslo. Orchestrator 0.6.3 podle nastavení účtu vyžádá kód MFA v dalším kroku. Pokud je stejný účet pro stejnou instanci aktivní v konzoli, nejprve se z ní odhlaste.

## Údržba a obnova

Na přehledu služby odlišujte údržbu od výpadku. Uveďte skutečný stav procesu a odlišujte potvrzenou odezvu CT. Do druhého řádku akcí patří obnova a údržba. Při čekání uveďte konkrétní příčinu nebo nejbližší čas dalšího pokusu.

## Potvrzení zásahu přes agenta

V náhledu ponechte viditelný název instance, službu, skupinu, známé počty hráčů nebo spojení a konkrétní důsledek akce. Rozlišujte přímý zásah od možného dopadu na ostatní služby. Při ztrátě ověřeného cíle zrušte možnost potvrzení.

## Okno po přihlášení

Minimální velikost je 860 × 650 bodů. Horní lišta obsahuje logo, název prostředí a odhlášení. Pod ní zabírá celou plochu jeden terminál. Stav připojení a upozornění patří na spodní lištu. Při ztrátě oprávnění skryjte konzoli a zobrazte stručný důvod s možností odhlásit se.

## Dřívější moduly v testovacím projektu

Následující pravidla až po oddíl **Provozní konzole** popisují starší rozhraní v testovacích scénářích.

## Instance, server a infrastruktura

Všechny tři pohledy sdílejí horní lištu, návrat přes název instance, šipky, zvoneček, erb, artwork a zvýraznění aktivní záložky. První řádek pod názvem patří aktuálnímu stavu a konkrétnímu kroku k nápravě. Výpadek nebo neznámou hodnotu vyjádřete i textem. Při změně dat zachovejte pozici a výběr.

Porovnejte snímky `domain-instance`, `domain-servers`, `domain-channel`, `domain-shared`, `domain-service`, `domain-infrastructure`, `domain-performance`, `domain-processes`, `domain-storage` a `domain-network` s příponou šířky 860, 1200 a 1380. Vznikají v testu `DomainNavigationRestoresSelectionAndOpensServicesWithoutSubmitting` při nastavení `ADMIN_TEST_FRAMES` na existující adresář.

## Služby instance

Porovnejte snímky `instance-monitor-860` a `instance-monitor-1380`. Správce vidí proces a odpověď CT ve dvou samostatných sloupcích. Pod názvem služby je typ a číslo, pod přiřazením Mapy její registrace ve Worldu. Chybějící měření, výpadek spojení i zastavení pojmenujte slovně. Užší okno zachovává přístup k dalším Mapám svislým posuvem. Tlačítko Ověřit Patch patří jen ke kontrole Patch.

## Globální služby

Login a Patch ukazují počet spojení pod názvem. TLog ukazuje počet přijatých a odmítnutých zpráv od startu. Ve sloupci Hráči zůstává pomlčka. V záhlaví služeb se objeví verze a čas startu Orchestratoru. Náhledy global-services, login-restart a tlog generuje GlobalServiceTests se simulovanou relací.

Při výpadku odpovědi vzdáleného Patch zobrazte v detailu jméno uzlu a doporučte kontrolu jeho vytížení a spojení. Pokud služba nepodporuje obnovení CT, nenabízejte tuto akci ani v textu upozornění. Snímky `patch-agent`, `patch-agent-offline` a `patch-agent-timeout` zachycují běžný provoz, výpadek agenta a chybějící odpověď služby v šířkách 860 a 1380 px.

## Registrace Map

V záložce Závislosti zobrazujte u každé registrace název, slovní stav, počet hráčů a čas měření. Pomlčka zastupuje chybějící údaj. Nulu ponechte viditelnou. Chybějící registraci vyznačte i textem a nabídněte „Ověřit registraci“. Snímky `registrations-860` a `map-registration-1380` vznikají v testu se simulovanou relací.

## Rozložení

Na přihlášení je původní ilustrace 4Open z `.github/assets/4Open-README.png`. Soubor v `Assets/4Open.png` je její nezměněná kopie. Navigace zobrazuje výřez se zlatým logem. Nabídka Nástroje obsahuje povolené moduly, stav AutoStartu a odhlášení. Oprávnění vyhodnocuje Orchestrator.

Přihlašovací okno má velikost 960 × 620, minimálně 460 × 540. Levá část používá původní logo vyříznuté maskou z `Assets/4Open.png` a hrad z `Assets/Modules.png`. Při šířce pod 740 nebo výšce pod 586 se logo a stav serveru přesunou do horního pruhu. Stav ukazuje dostupnost serveru, verze je v nápovědě loga. Vpravo mají pole a hlavní i vedlejší tlačítka společnou šířku do 382. Stav, chybová zpráva a zrušení mají vyhrazený prostor pod formulářem. Tab začíná jménem a heslem. Podržení oka zobrazí heslo, ztráta aktivity je skryje. Ve Windows se přechody řídí systémovou volbou animací. Při kontrole vzhledu ověřte oba motivy, MFA, obnovu, CAPTCHA, blokaci a modul Bezpečnost pomocí [testů přihlášení](../../tests/4OpenAdmin.Avalonia.Tests/LoginDesignTests.cs) a [testů zabezpečení](../../tests/4OpenAdmin.Avalonia.Tests/SecurityTests.cs).

Výchozí velikost hlavního okna je 1200 × 800, minimální 860 × 650 v logických jednotkách. Horní navigace má výšku 64 bodů. Od šířky 1 060 bodů zabírá levý přepínač služeb 250 bodů. V užším okně jej otevírá položka Služby v horní cestě. Panel správy má šířku 418 bodů. Dlouhý obsah se posouvá samostatně, potvrzení zůstává u dolního okraje.

## Diagnostika spojení

Stav spojení v horní liště otevírá Diagnostiku. Při výpadku nabídnou Nástroje ruční pokus o připojení, jakmile je dostupný. V diagnostice lze zobrazit historii, průběh odezvy a stav obnovy tokenu. [Test rozložení](../../tests/4OpenAdmin.Avalonia.Tests/ConnectionPanelTests.cs) vykresluje oba stavy v obou velikostech okna.

## Přehled služeb

Hlavní výzva uvádí službu, příčinu, doporučený postup a až poté vedlejší problém. Řádek připojí počet dalších problémů. Oprava nastavení restartu má zlaté zvýraznění jen tehdy, když jde o hlavní problém služby. U změněného dopadu zásahu se místo původního potvrzení zobrazí „Obnovit náhled“. Snímky pro porovnání generují testy `simultaneous-860`, `simultaneous-detail-1200` a `impact-Restart-860`.

Čtyři tlačítka se souhrnnými počty slouží jako filtry. Pod nimi je místo pro nejdůležitější problém a další krok. Každý řádek má značku typu, název, hostitele nebo krátké vysvětlení problému a jeden slovně vyjádřený provozní stav. Pod šířkou seznamu 842 bodů se skryje sloupec skupiny a čas odpovědi. Hráči a odezva zůstávají vidět.

Z kanálu, mapy, procesů a zvonečku otevřete tentýž detail. U karet Přehled, Výkon, Závislosti a Historie ponechte stálé tlačítko Spravovat. Před graf umístěte upozornění s doporučeným krokem. Při výpadku měření zachovejte mezeru v křivce i výplni. V topologii ukazuje šipka směr vlivu. Zlatooranžová zvýrazňuje vazbu k ověření, stav vysvětluje text na kartě.

U služby v režimu Docker zobrazte v detailu název cíle a dostupné akce podle stavu a oprávnění. V panelu řaďte dostupné provozní režimy před ruční zásahy. Zastavení je poslední, s červenou ikonou. Při změně stavu nabídněte potvrzení v témže panelu. Porovnejte [snímky z testovací relace](../../tests/4OpenAdmin.Avalonia.Tests/ServicePanelTests.cs) `panel-overview-1200`, `panel-manage-860`, `panel-restart-860`, `panel-wait-860` a `panel-expired-860`. V náhledu zachovejte podtržítka v názvu služby a ukažte dopad na hráče. [Testy](../../tests/4OpenAdmin.Avalonia.Tests/DockerActionTests.cs) vykreslují běh, náhled restartu a zastavenou službu v oknech 860 × 650 a 1200 × 800.

## Ilustrace a ikony

U tlačítek s textem ponechte popisek v `Content`. Šablona `ContentTemplate="{d:IconLabel RefreshIcon}"` přidá vektorovou ikonu z `Theme/Palette.axaml` a převezme barvu popisku včetně aktivního stavu. V nabídce použijte `IconLabelExtension.Glyph`. U samostatných ikon nastavte i `AutomationProperties.Name`.

Do `ToolTip.Tip` napište, co kliknutí udělá. U zásahů rozlište náhled a potvrzení. U přihlašovacích polí používejte pevný text bez hodnoty pole. V úzkém okně zkontrolujte celé popisky, viditelnost ikon i přístup z klávesnice. [Testy ikon a nápověd](../../tests/4OpenAdmin.Avalonia.Tests/IconAndTooltipTests.cs) pokrývají také rozbalenou nabídku a oba motivy přihlášení.

Pro moduly vznikly čtyři nové ilustrace podle původního banneru. Jsou uložené v jednom obrázku `Assets/Modules.png` v mřížce 2 × 2. Příslušné výřezy definuje ImageBrush v `Theme/Palette.axaml`. Text záhlaví je samostatný a zůstává čitelný díky tmavému přechodu zleva. Obrázky se načítají z knihovny aplikace i bez přístupu k internetu.

| Modul | Motiv | Prostředek | Vektorová ikona |
|---|---|---|---|
| Služby | Město v horách | Citadel | ServerIcon |
| Předměty | Truhla s poklady | Treasury | GemIcon |
| Oznámení | Poštovní sokol | Courier | HornIcon |
| Operace | Otevřená kronika | Archive | BookIcon |

Jednobarevné ikony používají mřížku 24 × 24 a zaoblené tahy o síle 1,7. Ikony záložek doprovází jejich název. Pro World, Map a Relay používáme samostatné značky.

## Barvy a písmo

| Prostředek | Barva | Použití |
|---|---|---|
| Night | #0B1522 | Pozadí okna a vstupních polí |
| Rail | #0E1B2A | Seznam operátorů |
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

Řádek s fokusem má světlejší pozadí. Enter otevře stejný detail jako šipka řádku a přesune fokus na tlačítko Zpět. Escape vrátí fokus na původní službu. Po seřazení seznamu musí zůstat zvýrazněná stejná služba. Porovnejte snímky `keyboard-list-860` a `keyboard-detail-1200`.

### Topologie a detail

Na kartě Závislosti oddělte souhrnný počet spojení Worldu od stavu vazby na konkrétní Mapu. U měření zobrazte název Worldu a čas. Při změně spojení zobrazte čekání na měření, při skutečně naměřené nule zobrazte 0.

U vybrané služby musí být rozpoznatelný směr vazeb, skupina a dopad zásahu. Šipky vedle názvu mění službu. Šipky vedle počtu stran přepínají zobrazené vazby. Otevření uzlu samo o sobě neprovádí zásah.

![Druhá stránka vazeb World 02 a dopad jeho zastavení na automatické restarty Map](../../docs/images/connections.png)

Obě ukázky pocházejí z testovací relace ve verzi 0.1.10. Při další změně porovnejte také `monitor-offline.png`, `performance.png`, `service-history.png` a `review-small.png`. Ověřte ovládání klávesnicí, účet pouze se čtením a potvrzení po změně zprávy. Skutečné škálování ve Windows vyžaduje [samostatnou kontrolu](../../docs/ROADMAP.md).

## Upozornění

Zlatý zvoneček má ve všech modulech stejné místo vpravo nahoře. Odznak a tečka v řádku značí nepřečtené zprávy. Ikona, popisek a barva samostatně vyjadřují stav. Panel nepřerušuje práci operátora, otevírá se na vyžádání. Při potvrzení zásahu má přednost kontrola náhledu. Escape zavře nejprve panel a vrátí fokus zvonečku.

## Výběr instance

V profilu se seznamem instancí patří výběr **Instance** nad uživatelské jméno do stejného formuláře. Zkontrolujte `login-instance-960.png` a `login-instance-460.png` včetně dostupnosti tlačítek bez posouvání. Bez seznamu v profilu zkontrolujte výběr po ověření účtu na `select-agent-960.png` a `select-agent-460.png`. Přihlašovací údaje už při tomto výběru nejsou vidět. V obou případech zůstává otevřené jediné přihlašovací okno.

## Instance

Na snímcích `instance-services-860.png` a `instance-services-1380.png` porovnejte zařazení dvou Map, živý stav Patch a popisek **Pouze registrace**. Přechod do **Historie kontrol** nemá otevřít další okno. Na `instance-history-860.png` a `instance-history-1380.png` zkontrolujte návrat k seznamu služeb i při vyhledávání podle ID.

Horní karta zobrazuje stav z posledního hlášení. Historie používá minulý čas a u problémů popisuje další krok. Identifikátory lze rozbalit a kopírovat. Pro šířky 860 a 1380 porovnejte snímky `nodes`, `nodes-pending`, `nodes-search`, `nodes-journal` a `nodes-offline` s příponou šířky, například `nodes-860.png`. Zkontrolujte čitelnost posledního hlášení, vysvětlení blokované kontroly a dostupnost řádků pomocí posouvání.

## Provozní konzole

Jedna instance má jednu konzoli přes celou šířku okna. Při připojení vypište služby ve skupinách podle herního serveru. Trvale ponechte viditelný jediný příkazový řádek a spodní lištu se stavem spojení, počty služeb, hráčů a upozornění. Cíl zásahu je součástí příkazu. Název služby ve výpisu zkraťte jen tehdy, když je jednoznačný.

Terminál používá tmavé pozadí, písmo s pevnou šířkou a souvislý výpis bez čar. Čas a značky jako `[EXEC]`, `[WARN]` a `[DONE]` odlište barvou. Zprávu zalomte, celý zdroj a ID ponechte v detailu. Zelená příkazová výzva navazuje na poslední řádek. Spodní lišta má výšku 32 bodů. Vlevo jsou spojení, připravené služby a hráči. Vpravo mají klávesy samostatné rámečky o výšce 20 bodů s výraznějším spodním okrajem. Mezi Ctrl a F ponechte samostatné plus. V běžném stavu zobrazte F8 Pause, Ctrl+F Search a F1 Help. Při výpadku nebo problému mají přednost čas posledního snímku a počet dotčených služeb. Pauzu označte F8 Resume s počtem nových řádků. Esc Close zavře aktivní prvek, Esc Cancel zruší náhled. U příkazu zobrazte kód a platnost ve výpisu, zbývající sekundy ve spodní liště. Názvy služeb v tabulce odlište azurovou barvou. Zelená potvrzuje ověřený stav. Varování a chyby rozlište i textem `[WARN]` a `[ERROR]`. Příkazy a výstup terminálu jsou anglicky. Pro kontrolu výjimek použijte také `console-degraded`, `console-verification`, `console-invalid` a `console-empty`. Zkontrolujte `console-terminal`, `console-preview`, `console-running`, `console-help`, `console-warning`, `console-paused`, `console-clear` a `console-home` při šířkách 860 i 1 200 bodů.

## Průběh zásahu

Průběh zapisujte přímo do výpisu. Zachovejte označení původní instance, skupiny a služby. Oddělte výsledek příkazu od ověření dostupnosti služby. Kontrolujte také snímky `console-restricted-860` a `console-readonly-860`.
