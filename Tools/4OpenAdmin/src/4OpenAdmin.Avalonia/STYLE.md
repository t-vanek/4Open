# 4OpenAdmin · Vizuální styl 0.1.10

Desktopová aplikace používá Avalonia 11.3.23 a .NET 10. Spuštění sestaveného balíčku v grafickém prostředí zajišťuje příkaz `dotnet 4OpenAdmin.Avalonia.dll`. Po ověření [profilu prostředí](../../DISCOVERY.md) se zobrazí jméno prostředí a pole pro jméno a heslo. TControl.Host 2.0.0-preview.9 podle nastavení účtu vyžádá kód MFA v dalším kroku. Pokud je stejný účet aktivní v konzoli, nejprve se z ní odhlaste.

## Rozložení

Na přihlášení je původní ilustrace 4Open z `.github/assets/4Open-README.png`. Soubor v `Assets/4Open.png` je její nezměněná kopie. Navigace zobrazuje výřez se zlatým logem. Pod ním jsou čtyři moduly a ve spodní části prostředí, stav spojení a AutoStart. Oprávnění vyhodnocuje TControl. Nedostupné moduly zůstávají rozpoznatelné v navigaci.

Přihlašovací okno má velikost 720 × 720, minimálně 460 × 540. Panel široký 420 používá pole vysoká 44 a hlavní tlačítko vysoké 46. Stav, chybová zpráva a zrušení mají vyhrazený prostor pod tlačítkem. Řazení klávesou Tab začíná jménem a heslem. Ve Windows zjišťuje okno Caps Lock ze stavu klávesnice. Jinde jej odhaduje z velikosti zadaných latinských písmen a stavu Shift.

Výchozí velikost hlavního okna je 1200 × 800, minimální 860 × 650 v logických jednotkách. Navigace má šířku 160, 178 nebo 198. Záhlaví má výšku 104, v nízkém okně 82. Vnější odsazení začíná na 16. Pod šířkou 980 bodů pracovního prostoru se seznam služeb a detail střídají. Delší obsah má vlastní svislý posuvník.

## Přehled služeb

Čtyři tlačítka se souhrnnými počty slouží jako filtry. Pod nimi je místo pro nejdůležitější problém a další krok. Každý řádek má značku typu, název, hostitele nebo krátké vysvětlení problému a jeden slovně vyjádřený provozní stav. Pod šířkou seznamu 842 bodů se skryje sloupec skupiny a čas odpovědi. Hráči a odezva zůstávají vidět.

Detail má při zobrazení vedle seznamu šířku 420 až 470 bodů. Karty Přehled, Výkon, Závislosti a Historie oddělují zásahy od diagnostiky. V topologii ukazuje šipka směr vlivu. Zlatooranžová zvýrazňuje vazbu k ověření, stav vysvětluje text na kartě.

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

Z adresáře Tools/4OpenAdmin lze uložit snímky rozhraní s testovacími daty pomocí Avalonia Headless a Skia.

```bash
mkdir -p ./frames
ADMIN_TEST_FRAMES="$PWD/frames" dotnet test tests/4OpenAdmin.Avalonia.Tests -c Release
```

Projděte obě velikosti okna, účet pouze se čtením, výpadek spojení a potvrzení po změně zprávy. Filtr služeb pracuje nad posledním snímkem. Vyhledání předmětu vyžaduje živé spojení.

## Upozornění

Zlatý zvoneček má ve všech modulech stejné místo vpravo nahoře. Odznak a tečka v řádku značí nepřečtené zprávy. Ikona, popisek a barva samostatně vyjadřují stav. Panel nepřerušuje práci operátora, otevírá se na vyžádání. Při potvrzení zásahu má přednost kontrola náhledu. Escape zavře nejprve panel a vrátí fokus zvonečku.
