# Herní server v 4OpenAdmin 0.6.0

## Práce správce

Po přihlášení vyberte server z [přehledu instance](DOMAINS.md) nebo z karet **Herní servery**. Pro změnu serveru ve stejné instanci zvolte v cestě **Herní servery**. Název instance vrací na začátek.

- **Přehled** ukazuje počet hráčů podle Worldu a obsazenost podle přihlašovací databáze. Tyto zdroje se mohou při přihlášení, přechodu mezi kanály nebo odpojení krátce lišit. Na přehledu jsou až tři kanály, přednost mají ty s problémem.
- **Kanály** zobrazují všechny nabízené kanály včetně uspaných. Při nesouladu otevřete **Prověřit kanál** v záhlaví nebo stejné upozornění ve zvonečku. Porovnejte nastavení přihlášení s kanály obsluhovanými mapovými službami a ověřte vstup do hry. Jedna služba může obsluhovat více kanálů.
- **Herní mapy** ukazují přiřazení oblastí podle konfigurace. Číslo kanálu v konfiguraci samo o sobě neurčuje celou trasu hráče. Každá dlaždice uvádí číslo mapy a číslo mapové služby.
- **Služby** oddělují World a mapové služby konkrétního serveru od společných služeb přihlášení, aktualizací a záznamů. Výběrem služby přejdete přímo na detail s historií, závislostmi a povolenými akcemi. Pokud je zapnuté [řízení přes agenta](REMOTE-CONTROL.md), můžete po náhledu dopadu spustit, zastavit nebo restartovat vybranou službu.

**Nástroje** otevírají ostatní moduly a odhlášení. `Ctrl+F` přejde na hledání služeb. `Alt+↑` otevře rodiče v cestě a `Alt+←` vrátí předchozí obrazovku. [Příklady navigace](DOMAINS.md).

## Nasazení

Pro 0.6.0 aktualizujte také hostitele a spusťte `--init-db`. Při prvním zavádění údajů o kanálech aktualizujte TWorld.Server, 4OpenOrchestrator a desktop. Pro vzdálené zásahy použijte i agenta a pomocné služby 0.6.0. Pro místní profil s jednou skupinou 1 obsahuje `docker-compose.admin.yml` připojení k herní databázi a zapnutí nového hlášení. Znovu sestavte také World. Profil dědí připojení k TGlobal_gsp z hlavního Compose souboru.

Pro více instalací nastavte na Orchestratoru pro každé **NodeId** samostatný zdroj. Následující příklad odpovídá prvnímu uzlu v [ukázkovém nastavení hostitele](../../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/instances.example.json). Skutečné připojovací řetězce uložte do správy tajemství. Do profilů desktopu ani agenta nepatří.

```json
{
  "Control": {
    "ReportMapChannels": true
  },
  "Realms": {
    "1b198c0c-2a06-4ded-bba4-b68230959d09": {
      "Global": "<připojení k TGlobal_gsp pro tuto instanci>",
      "Games": {
        "1": "<připojení k herní databázi skupiny 1>"
      }
    }
  }
}
```

- Pro režim bez `Agents:Nodes` nahraďte GUID klíčem `Local`. Pokud chybí `Realms:Local:Global`, použije se `Control:Db:GlobalConnectionString`. Při výběru instance se globální spojení na žádnou instanci automaticky nepřenáší.
- Pro vlastní instalaci vyhraďte SQL účtu jen SELECT na `dbo.TGROUP`, `dbo.TCHANNEL`, `dbo.TCURRENTUSER` a ve správné herní databázi na `dbo.TMAPCHART`. Přesný název herní databáze ověřte v nastavení Login. Chybějící připojení k mapám neblokuje přehled hráčů.
- Ponechte explicitní vazby CT na služby příslušné instance podle [návodu k instancím](INSTANCES.md). Volba `Control:ReportMapChannels` zapíná dotaz CHN1. Starší World vrátí základní počty a další dotazy na stejném spojení používají MAP1. Bez seznamu kanálů se zobrazí neověřená obsluha.
- Po nasazení porovnejte jméno a kanály s nabídkou přihlášení. Ověřte v detailu mapové služby registraci a seznam hlášených kanálů. Při výpadku agenta mohou herní služby stále odpovídat.

## Původ a platnost údajů

Metoda `GetRealm` ověřuje přihlášení, oprávnění `services.read`, zvolenou instanci, povolenou skupinu a World v její projekci. Číslo skupiny se předává jako parametr typu tinyint. Odpověď obsahuje agregované počty a přiřazení, bez údajů o jednotlivých účtech. Desktop se ptá při zobrazení stránky každých 15 sekund. Po 30 sekundách vyřadí neaktuální katalog. Změna skupiny nebo relace zruší probíhající dotaz.

Graf ukládá do paměti jeden bod za minutu pro vybranou skupinu. Okna 24 hodin a 7 dní omezují dostupné vzorky. Graf začíná prvním skutečným měřením, přerušení zůstávají viditelná a odhlášení nebo změna generace relace měření vymaže. World musí mít zdravou odpověď odpovídající současnému spojení a vzorek nejvýše pět sekund starý.

Nesoulad se zobrazí jen při úplném čerstvém hlášení ze stejného Worldu, které odpovídá všem viditelným mapovým službám. Starší protokol, neúplný seznam, přerušené spojení či chybějící měření nemohou potvrdit nepřítomnost kanálu. Zvoneček ukazuje nesoulad právě vybrané skupiny po dobu platnosti podkladů. Žádné upozornění samo nevyvolá restart.
