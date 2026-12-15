# 4OpenAdmin · Automatické vyhledání serveru a přihlášení

**Doporučení pro první verzi** je dodat ke klientovi jeden důvěryhodný profil prostředí se stabilním DNS jménem TControl. Při spuštění klient ověří server a rovnou otevře jeho přihlašovací formulář. Operátor nebude vyplňovat IP adresu, port ani URL. V síti s jedním prostředím nepotřebuje ani seznam serverů.

Analýza vychází z Avalonia 0.1.1, 4OpenAdmin.Client 0.2.0-preview.3 a TControl.Host 2.0.0-preview.3. Návrh předpokládá, že správce instalace zná očekávanou identitu prostředí. Přístup do konkrétní sítě a její DNS nebyly ověřeny.

## Co už funguje

| Součást | Zjištění |
|---|---|
| `4OpenAdmin.Avalonia/Workspace.cs` | Výchozí adresa je `https://localhost:7443`. Login kontroluje HTTPS a volá AdminSessionV2.SignInAsync. |
| `4OpenAdmin.Avalonia/Program.cs` | Po otevření okna se spouští časovač. Automatické přihlášení potřebuje samostatnou jednorázovou akci. |
| `4OpenAdmin.Client/BrowserLogin.cs` | Klient otevírá systémový prohlížeč, používá PKCE S256, kontrolu state a registrovaný návrat na `http://127.0.0.1:49174/callback/`. |
| `TControl.Host/Identity.cs` | Server vykresluje formulář pro účet, heslo a MFA. Mimo Development vyžaduje nastavení Identity__Issuer. |
| `4OpenAdmin.Client/AdminSessionV2.cs` | Po přihlášení se otevírá jedna osobní relace přes SignalR na `/admin/v2`. |
| `docker-compose.yml` a `Servers/TControlSvr.Net/Dockerfile` | Služba controlsvr v současném Compose spouští původní TControl.Server na portu 3615. Pro tuto funkci je třeba provozovat TControl.Host v2 přes HTTPS. Zachovat jediného správce prostředí. |

Na izolované instanci TControl.Host v režimu Development s dočasným certifikátem a SQLite vrátil dotaz na `/.well-known/openid-configuration` HTTP 200. Metadata obsahovala issuer, autorizační a tokenový endpoint, S256 a scope control. Cesta k administračnímu hubu v dokumentu není. OIDC Discovery tak pomůže ověřit přihlašovací rozhraní na již známé adrese. Samo neurčí, který server v síti je správný.

## Výběr způsobu vyhledání

| Prostředí | Doporučený zdroj | Co musí zajistit správce |
|---|---|---|
| Jedna instalace v LAN nebo VPN | Důvěryhodný profil se stabilním DNS jménem | Na zařízení distribuovat název, očekávaný issuer a port. Při změně IP upravit DNS. |
| Více prostředí | Spravovaný seznam důvěryhodných profilů | Každé prostředí má vlastní název a issuer. Výchozí profil lze nastavit výslovně. |
| Organizace s vlastní DNS správou a proměnlivými adresami služeb | Volitelný DNS SRV v předem určené zóně | Zveřejnit např. `_4openadmin._tcp.ops.example.org` a definovat, které identity smí klient přijmout. SRV udává cíl i port. |
| Malá síť bez spravovaného DNS | Volitelné mDNS/DNS-SD | Zajistit důvěryhodný certifikát a nezávislé ověření identity. Multicast obvykle nepřechází mezi VLAN ani přes VPN. |

Vlastní UDP broadcast, procházení adresního rozsahu ani centrální registr nejsou pro první verzi potřebné. Pokud neexistuje žádná předem známá důvěryhodná identita, lze zobrazit nalezené kandidáty. Pro automatické otevření přihlášení musí být důvěra založena například instalátorem nebo správcem zařízení.

## Průběh po spuštění

1. Avalonia zobrazí původní artwork 4Open a krátké hlášení „Ověřuji server…“. Akci lze zrušit.
2. Klient načte důvěryhodné profily. Je-li nastaven výchozí profil, ověří ho. Při více profilech bez výchozí volby zobrazí názvy prostředí. Dostupnost testovacího prostředí nesmí způsobit přeskočení nedostupné produkce.
3. Pro zvolený profil načte OIDC metadata přes HTTPS s kontrolou certifikátu, bez automatického přesměrování a bez přihlašovacích údajů. Pro první pokus navrhuji časový limit tři sekundy.
4. Porovná issuer s očekávanou hodnotou profilu, včetně koncového lomítka. Ověří původ a očekávané cesty obou endpointů, scope control a PKCE S256. I platný certifikát cizí domény nestačí. Klient nepřijme cizí adresu nabídnutou přes síť.
5. U ověřeného cíle jednou spustí stávající přihlášení. Bez mezikroku se zobrazí formulář TControl v systémovém prohlížeči. Po návratu aplikace přejde na přehled služeb.
6. Zrušení, odhlášení nebo chyba zobrazí možnost „Přihlásit znovu“ a „Změnit prostředí“. Automatické otevření prohlížeče se neopakuje ve smyčce. Při nedostupnosti nabídnout „Zkusit znovu“ a kontrolu VPN. Chybný certifikát nebo issuer musí přihlášení zastavit.
7. Obnova relace vždy používá původní server. Změna prostředí znamená nové přihlášení. Tokeny, doklady pro obnovení ani neuzavřené operace se nepřenášejí mezi prostředími.

## Rozdělení implementace

- **4OpenAdmin.Client** bude obsahovat načtení profilů, výběr prostředí a kontrolu OIDC metadat. Navržené rozhraní `IControlServerResolver` oddělí rozhodování od GUI. První verze může zachovat veřejnou metodu `AdminSessionV2.SignInAsync(Uri, CancellationToken)`.
- **Avalonia** odstraní pole adresy z běžného pohledu. V rozšířeném nastavení lze spravovat schválené profily podle oprávnění. Operátor uvidí název cíle před zadáním údajů.
- **TControl.Host** již vystavuje potřebná OIDC metadata. Doporučeným navazujícím krokem je upravit serverový formulář do stejného stylu 4Open a uvést název prostředí. Zachovat ochranu CSRF a CSP. Vlastní stránku popisující kompatibilitu TControl lze přidat později, pokud je nutné ověřit verzi hubu ještě před přihlášením.
- **Konzole** může sdílet stejný výběr prostředí. Stávající `--server` zůstane pro diagnostiku. Pro tuto změnu není třeba měnit databázi, Wolverine ani herní protokol.

## Testy před vydáním

- Jediný důvěryhodný profil otevře prohlížeč právě jednou. Druhé otevření okna, zrušení a odhlášení nespustí přihlašovací smyčku.
- Dvě prostředí bez výchozí volby vyžadují výběr podle názvu. Při výpadku produkce se klient nepřepne na testovací server.
- Změna IP při zachovaném DNS jménu, issueru a platném certifikátu nevyžaduje úpravu klienta.
- Chybný certifikát, rozdílný issuer, cizí endpoint, přesměrování nebo nekompatibilní metadata přihlášení zastaví.
- Při nedostupné VPN, chybě DNS nebo obsazeném návratovém portu 49174 klient vysvětlí konkrétní problém a nabídne opakování.
- Po ověření účtu vznikne jedna relace pro čtení i zápis. Obnova při výpadku nepředá token jinému serveru.
