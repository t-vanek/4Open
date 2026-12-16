# 4OpenAdmin 0.5.2 · Přihlášení v Avalonii

## Pro operátora

Spusťte `4OpenAdmin.Avalonia.exe` v balíčku Windows x64 nebo `dotnet 4OpenAdmin.Avalonia.dll` v přenosném balíčku. Potřebujete grafické prostředí a aktuální .NET 10 Runtime. Aplikace načte profil, ověří server a zobrazí formulář se jménem prostředí. Zkontrolujte název prostředí. Pokud je nad jménem pole **Instance**, zvolte požadovanou instanci. Potom zadejte vlastní jméno a heslo a stiskněte **Přihlásit se** nebo Enter. Podržením tlačítka s okem můžete heslo dočasně zobrazit. Při zapnutém MFA se po přijetí hesla zobrazí druhý krok. Do 90 sekund zadejte aktuální šestimístný kód z ověřovací aplikace a stiskněte **Ověřit kód**. Platnost jednotlivých kódů se tím neprodlužuje. Klávesou Escape zrušíte probíhající ověřování. Po odhlášení se znovu načtou profily a ověří server. Desktop neotevírá prohlížeč, WebView ani místní port.

Je-li k dispozici několik prostředí bez výchozí volby, vyberte jedno podle názvu a stiskněte **Ověřit server**. Při chybě zkontrolujte VPN a připojení. Ověření lze zrušit a spustit znovu. Po neúspěšném přihlášení zadejte heslo a nový kód znovu. Při přechodu z konzole ke stejné instanci nejprve ukončete relaci příkazem `disconnect`.

V [režimu více instancí](docs/INSTANCES.md) spusťte další 4OpenAdmin pro každou další instanci. Export hostitele obsahuje pole `Instances` s názvy dostupnými před přihlášením. Při jeho vynechání nabídne aplikace povolené instance ve stejném okně po ověření účtu. Jedinou povolenou otevře rovnou. Přístup kontroluje Orchestrator. Stránka **Instance** obsahuje registrované služby a historii kontrol. Živý stav poskytuje agent zatím pouze pro Patch. Následující postupy pro zásahy se týkají původní konfigurace bez výběru instance.

## Služby

Čtyři počty nahoře platí pro celé prostředí. Kliknutím zrušíte předchozí filtry a zobrazíte vybraný seznam. **V provozu** ukazuje služby s ověřenou odpovědí a bez hlášeného problému. **Výpadky** zahrnují ztrátu spojení a překročení limitu odpovědi. **K řešení** ukazuje problémy, u kterých správce může něco udělat. Výpadek může patřit do obou výběrů. Zastavená služba s vypnutým restartem se sama o sobě nepočítá jako výpadek.

Kliknutí na název sloupce přepíná vzestupné, sestupné a výchozí pořadí podle skupiny a ID. **Odpověď** se řadí podle stáří měření. Pomlčka patří vždy za známé hodnoty. **Seskupit služby** umožňuje členění podle skupiny, provozu, typu, hostitele nebo stavu odpovědi. Řazení se uplatní v každé sekci zvlášť. **Zrušit filtry** zachová řazení i seskupení. Ctrl+F přejde na hledání.

**Neověřené** ukazuje zbývající služby bez potvrzené zdravé odpovědi. Při ztrátě spojení je seznam historický. K ovládání je třeba čerstvý snímek a odpovídající oprávnění. Přes **Další akce** se dostanete ke správě restartu a zastavení. U Worldu porovnejte dopad na proces a na automatický restart jednotlivých členů. Esc zruší náhled. V úzkém okně se po zavření detailu vrátíte do seznamu.

Nad seznamem najdete nejdůležitější aktuální problém i při zapnutých filtrech. **Otevřít službu** zobrazí detail, **Vše k řešení** ukáže problémové služby napříč skupinami. V řádku služby je stručný popis problému. Další krok je v detailu. Při neuloženém nastavení restartu použijte **Přejít k opravě** a zvolte **Opravit uložení restartu**. Akce vyžaduje oprávnění a nové potvrzení.

Po potvrzení zůstanete na stránce **Služby**. Průběh i výsledek najdete nahoře. Přes **Zobrazit zásah** otevřete příslušnou operaci. Pokud se změna podařila jen částečně, ověřte jednotlivé kroky před dalším pokynem. Po přečtení výsledku hlášení zmizí, aktuální závada u služby zůstane vidět až do změny stavu.

V **Topologii** přepínejte služby šipkami u názvu. Vlevo jsou vazby vybrané služby, vpravo služby, které může ovlivnit. Kliknutím na kartu otevřete **Závislosti**. Klávesou Esc se vrátíte. Neověřená registrace Mapy ve Worldu sama o sobě neznamená výpadek. Simulace neprovádí zásahy a nemění nastavení AutoStartu.

**Historie** ukazuje nejvýše 30 změn stavu nebo popisu problému pozorovaných během přihlášení včetně úvodního stavu. Nová instance Orchestratoru nebo odhlášení tento místní záznam vymaže. Pro evidenci provedených akcí otevřete **Moje zásahy**.

Na kartě **Výkon** zvolte 5, 15 nebo 60 minut. Mezera v grafu označuje chybějící měření nebo změnu spojení. Historie se sbírá v paměti po dobu relace. CPU, RAM a zatížení sítě se vztahují k místnímu hostiteli.

**Předměty** a **Oznámení** mají samostatný výběr skupiny. Před odesláním zkontrolujte adresáty i počty dostupných cílů. Nepodporované znaky nahraďte podle upozornění pod textem zprávy.

## Dohledání zásahu

Vyberte službu a otevřete **Moje zásahy**. V přehledu **Operace** najdete vlastní zásahy i po přihlášení z jiného počítače. Výchozí interval je 24 hodin. Zvolit lze také 7 nebo 31 dní. Volitelné datum ve formátu RRRR-MM-DD určuje poslední zahrnutý den v UTC. Zobrazené časy jsou místní. Po změně filtrů použijte **Použít filtry**. Filtr **Vyžaduje kontrolu** zahrnuje částečné, neúspěšné a nejisté výsledky.

Zastavení Worldu najdete také přes službu Map zahrnutou v plánu. V detailu vyberte člena skupiny a zkontrolujte provedené kroky, uložení restartu a nový snímek. Tlačítko **Zobrazit** otevře službu. Případná oprava vyžaduje nový náhled a potvrzení. Při ztrátě odpovědi klient ověřuje výsledek podle uloženého ID. Příkaz se znovu neodesílá. Místní stav **Výsledek neověřen** znamená, že se klientovi nepodařilo získat výsledek. V části **Hledat podle ID** lze použít i ID mimo časový filtr.

**Oznámení** a **Audit** mají vlastní oprávnění. Audit zahrnuje i jiné účty. Při hledání konkrétní operace vyplňte zároveň ID operátora. Rozbalením řádku získáte úplná ID i původní kódy. Záznam `Handled` potvrzuje zpracování volání, skutečný výsledek je u zásahu.

## Jednorázové nastavení pro správce

1. Nasaďte [4OpenOrchestrator 0.5.2](../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md). Při nové instalaci nebo přechodu z 0.5.0 spusťte po záloze před prvním startem `--init-db`. Úplné schéma 0.5.1 zůstává stejné. Příkaz vytvoří registr instancí a služeb. Doplní tabulky rezervací a schválených uzlů. Stávající soubor profilů zůstává platný. Před aktualizací nechte doběhnout frontu, zastavte hostitele a zálohujte databázi správy. Při přechodu ze starší verze než preview.8 spusťte nový host s `--init-db` pro doplnění `ServiceHistoryIndex` a indexů auditu. Na preview.7 lze vyhledat vlastní operaci podle ID a zobrazit nejvýše 100 posledních událostí auditu. Na preview.6 zůstane ovládání služeb vypnuté. Při připojení k preview.5 bude ověření stavu služeb omezené. Starší služba FourOpen.Orchestrator.Core na TCP 3615 toto přihlášení nepodporuje. Pro jedno prostředí provozujte jediného správce. Nastavte HTTPS, důvěryhodný certifikát a veřejné jméno služby v `Identity__Issuer`. Zkontrolujte, že DNS funguje také přes VPN.
2. V prostředí se stejnou konfigurací jako hostitel vytvořte profil. Níže uvedená doména je pouze příklad. Výstup obsahuje název a issuer. Neobsahuje klíče, hesla ani připojení k databázi.

```bash
Identity__Issuer=https://control.example.org/ dotnet FourOpen.Orchestrator.Host.dll --export-profile "4Open • Produkce" > 4openadmin.profiles.json
```

3. Ověřte vytvořený soubor a bezpečně jej přeneste vedle `4OpenAdmin.Avalonia.dll`. Zápis povolte jen správci. Profil určuje, kam aplikace může odeslat přihlašovací údaje. V řízené instalaci můžete místo toho nastavit `FOUROPENADMIN_PROFILES` na absolutní cestu k souboru v UTF-8. Chybějící nebo neplatný explicitní soubor přihlášení zastaví. Aktuální pracovní adresář se k vyhledání profilu nepoužívá.
4. Spusťte aplikaci na stanici operátora. Pokud není nastavena proměnná ani nainstalovaný soubor, klient ověřuje pouze vývojový `https://localhost:7443/`. Vzdálený server bez důvěryhodného profilu nevyhledává. Není zapotřebí procházet podsíť ani používat mDNS.

## Více prostředí a DNS SRV

Soubor `4openadmin.profiles.example.json` obsahuje dva příklady. Do instalace vložte pouze skutečně používané profily a vlastní názvy služeb. Pro automatické vybrání jednoho z více profilů přidejte vedle pole `Profiles` položku `"DefaultProfile": "4Open • Produkce"`. Názvy musí být jedinečné i bez rozlišení velikosti písmen. Při výpadku produkce se klient nepřepne na test.

Bez `SrvDomain` profil obsahuje právě jednu adresu v `Issuers`. Používejte kanonickou HTTPS adresu s malými písmeny v názvu serveru, bez cesty, parametrů a explicitního portu 443. Jiné porty uveďte. Při změně IP stačí aktualizovat DNS.

Při nastaveném `SrvDomain` se klient dotazuje na `_4openadmin._tcp.<SrvDomain>.`. Například pro testovací prostředí z ukázky lze použít následující záznamy.

```dns
_4openadmin._tcp.ops.example.org. 300 IN SRV 10 5 7443 test-a.example.org.
_4openadmin._tcp.ops.example.org. 300 IN SRV 10 1 7443 test-b.example.org.
```

Použijte pouze cíle téže služby v jednom prostředí. Klient vybírá mezi předem povolenými dvojicemi jména a portu podle priority a váhy. Odlišný cíl neobdrží údaje. Výběr se během relace nemění. Časový limit pro objevení a ověření je tři sekundy. Při chybě se klient sám nepokouší přihlásit k dalšímu cíli.

## Bezpečnost a kompatibilita

Klient kontroluje certifikát a metadata `/.well-known/openid-configuration` včetně přesného issueru, cest k autorizaci a výměně kódu, S256 a rozsahů openid, offline_access a control. Nepovoluje přesměrování HTTP. Pokud starší hostitel vrátí HTML místo nativní výzvy, heslo se neodešle.

Jde o vlastní přihlašovací rozhraní mezi 4OpenAdmin a FourOpen.Orchestrator.Host. Desktop zpracovává heslo a MFA v paměti. Maskovaná pole mají vypnutou historii úprav a po odeslání nebo změně prostředí se vyprázdní. Hodnoty se neukládají do profilu ani do aplikačního logu. Okamžité přepsání všech kopií řetězců v paměti .NET nelze zaručit. Vypněte záznam těl požadavků a citlivých hlaviček i na případném proxy serveru.

Klient získá výzvu s CSRF tokenem přes `GET /connect/authorize` s hlavičkou `X-4OpenAdmin-Native: 2`. Údaje odešle přes HTTPS na stejný server s odpovídající cookie. Platí kontroly účtu, MFA a limit pokusů. Pro registrovaný druhý faktor server po ověření hesla vrátí HTTP 202 a náhodný jednorázový identifikátor. Druhý požadavek obsahuje kód, identifikátor a původní parametry autorizace. Heslo se neposílá znovu. Chybný kód spotřebuje výzvu. Při vypršení výzvy nebo restartu serveru je nutné nové přihlášení. Autorizační odpověď OpenIddict zpracuje přímo v paměti, ověří registrované URI a state a vymění jednorázový kód s PKCE S256. Na návratovou adresu nic neposílá. Otevře jednu osobní relaci SignalR pro čtení a povolené změny. Obnova používá tokeny pouze v paměti.

Samostatná konzole podporuje `--discover`, `--discover --profile "4Open • Produkce"` a `--server https://control.example.org/`. V konzoli zůstává interaktivní přihlášení přes systémový prohlížeč. Pro používání Avalonie není konzole potřeba.

## Ovládání služeb

Po výběru řádku otevřete náhled a zkontrolujte cíl, skupinu, dotčené služby i čas měření. Platí 30 sekund. Při ztrátě spojení nebo změně cíle vytvořte nový náhled. Zastavení Worldu potlačí automatické restarty spravovaných členů skupiny. Po spuštění Worldu je povolte jednotlivě podle plánu údržby. Globální AutoStart má samostatné tlačítko dole v navigaci.

Výsledek najdete v Operacích. Po ztrátě odpovědi klient ověřuje původní ID. Pokud zápis na disk selhal jen u některých služeb, vyberte příslušnou službu a použijte **Opravit uložení restartu**. Při nejistém výsledku ověřte stav před dalším příkazem. Identifikátory čekajících operací se ukládají v místním profilu uživatele pod `4OpenAdmin/Pending` odděleně podle adresy serveru a účtu.
