# 4OpenAdmin · Vizuální styl 0.1.3

Desktopová aplikace používá Avalonia 11.3.23 a .NET 10. Spuštění sestaveného balíčku v grafickém prostředí zajišťuje příkaz `dotnet 4OpenAdmin.Avalonia.dll`. Po ověření [profilu prostředí](../../DISCOVERY.md) se zobrazí jméno prostředí a pole pro jméno a heslo. TControl.Host 2.0.0-preview.5 podle nastavení účtu vyžádá kód MFA v dalším kroku. Pokud je stejný účet aktivní v konzoli, nejprve se z ní odhlaste.

## Rozložení

Na přihlášení je původní ilustrace 4Open z `.github/assets/4Open-README.png`. Soubor v `Assets/4Open.png` je její nezměněná kopie. Navigace zobrazuje výřez se zlatým logem. Pod ním jsou čtyři moduly a ve spodní části stav spojení, adresa serveru a čas posledního snímku. Oprávnění vyhodnocuje TControl. Nedostupné moduly zůstávají rozpoznatelné v navigaci.

Přihlašovací okno má velikost 720 × 720, minimálně 460 × 540. Panel široký 420 používá pole vysoká 44 a hlavní tlačítko vysoké 46. Stav, chybová zpráva a zrušení mají vyhrazený prostor pod tlačítkem. Řazení klávesou Tab začíná jménem a heslem. Ve Windows zjišťuje okno Caps Lock ze stavu klávesnice. Jinde jej odhaduje z velikosti zadaných latinských písmen a stavu Shift.

Výchozí velikost hlavního okna je 1140 × 754, minimální 860 × 650 v logických jednotkách. Navigace má šířku 204 a záhlaví výšku 174. Pracovní prostor má vnější odsazení 24. Delší obsah má vlastní svislý posuvník.

## Ilustrace a ikony

Pro moduly vznikly čtyři nové ilustrace podle původního banneru. Jsou uložené v jednom obrázku `Assets/Modules.png` v mřížce 2 × 2. Příslušné výřezy definuje ImageBrush v `Theme/Palette.axaml`. Text záhlaví je samostatný a zůstává čitelný díky tmavému přechodu zleva. Obrázky se načítají z knihovny aplikace i bez přístupu k internetu.

| Modul | Motiv | Prostředek | Vektorová ikona |
|---|---|---|---|
| Služby | Město v horách | Citadel | CastleIcon |
| Předměty | Truhla s poklady | Treasury | GemIcon |
| Oznámení | Poštovní sokol | Courier | HornIcon |
| Operace | Otevřená kronika | Archive | BookIcon |

Jednobarevné ikony používají mřížku 24 × 24 a zaoblené tahy o síle 1,7. Ikony v navigaci vždy doprovází název modulu. Ornamenty vyznačují horní rohy pracovních panelů a nevstupují do plochy tlačítek.

## Barvy a písmo

| Prostředek | Barva | Použití |
|---|---|---|
| Night | #091522 | Pozadí okna a vstupních polí |
| Rail | #0C1928 | Boční navigace |
| Surface | #122335 | Pracovní panely |
| Raised | #192D42 | Záhlaví tabulek, řádek pod kurzorem |
| Gold | #F3C478 | Aktivní ikona, ozdobné detaily |
| Ivory | #FFE6B4 | Nadpisy a vybraný modul |
| Body | #EAF0F5 | Obsah tabulek a formulářů |
| Muted | #B0C1D4 | Nápověda, popisky a čas |
| Jade | #7CE2BE | Připojeno, plný bod |
| Amber | #FFBC82 | Odpojeno, prázdný bod a upozornění |

Nadpisy používají patkové písmo Georgia s náhradami Noto Serif a DejaVu Serif. Rozhraní používá vložené písmo Inter. Záhlaví má velikost 32, nadpisy panelů 20, obsah 14 a popisky 13. Barvu stavu vždy doplňuje text. Zlaté tlačítko označuje hlavní akci. U oznámení je vyhrazeno potvrzení po kontrole textu a cílů. Stav Odesláno potvrzuje zápis do spojení s herní službou. Zobrazení zprávy hráčům nelze ověřit.

## Přidání modulu

Barvy, geometrie a obrazové výřezy patří do `Theme/Palette.axaml`. Pravidla ovládacích prvků a stavů jsou v `Theme/Controls.axaml`. Nové záhlaví převezme styl `banner`, pracovní panel `frame` a hlavní tlačítko `primary`. Následující příklad používá existující motiv.

```xml
<Grid RowDefinitions="Auto,*">
  <ContentControl Classes="banner" Background="{StaticResource Archive}"
                  Content="Operace" Tag="Historie a výsledky oznámení"/>
  <ContentControl Grid.Row="1" Classes="frame" Margin="24">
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
