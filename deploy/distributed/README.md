# 4Open · Distribuovaná správa z terminálu

Tento pilot je samostatný režim `Infrastructure__Enabled=true`. Pro jednu instanci propojuje 4OpenAdmin.Console, 4OpenOrchestrator a více 4OpenAgentů. Původní režim se zapíná samostatně. Na stejné služby nepřipojujte oba režimy současně.

## Editor YAML

4OpenAdmin.Console vyžaduje .NET 10 a interaktivní terminál. Na Linuxu lze pracovat přes SSH s přiděleným terminálem. Použijte okno alespoň 53 × 9 znaků a terminál s podporou ANSI, například Windows Terminal nebo xterm. Editor je součástí programu, nepotřebuje nainstalované nano.

Z adresáře rozbaleného Adminu otevřete místní soubor i bez serveru.

```sh
dotnet 4OpenAdmin.Console.dll --edit-yaml europe.yaml
```

Po založení správy se připojte ke svému HTTPS serveru. Konzole se zeptá na jméno, heslo a šestimístný kód MFA. Heslo ani druhý faktor se nevypisují a nepatří do argumentů programu. Používá se stávající přihlášení 4Open s PKCE a obnovou tokenů.

```sh
dotnet 4OpenAdmin.Console.dll --infrastructure https://localhost:7443
```

| Příkaz v relaci | Výsledek |
|---|---|
| `status` | Připojení uzlů, stav kontejnerů, výsledek poslední operace a kontrola služeb |
| `wait` nebo `wait ID` | Průběh poslední nebo konkrétní operace, včetně čísla kroku, služby, uzlu a důvodu selhání |
| `edit` | Aktuální YAML s komentáři, na prázdném serveru výchozí šablona |
| `edit 12` | Revize 12 nad současným základem. Uložení na server vyžaduje nový plán |
| `edit europe.yaml` | Místní soubor s možností nasadit ho z editoru |
| `history` | Posledních 100 zaznamenaných událostí |
| `export` nebo `export 12` | Výpis aktuálního nebo staršího YAML |
| `preview europe.yaml` | Rozdíl bez zásahu |
| `apply europe.yaml` | Náhled a výzva k potvrzení |
| `restart probe` | Restart přes Agenta po potvrzení |
| `maintenance on` | Náhled uzavření Loginů, uložení a odstavení Map a zastavení Worldů |
| `maintenance warmup` | Náhled spuštění Worldů a Map se zavřeným přihlášením |
| `maintenance off` | Kontrola hlášení a registrací před otevřením přihlášení |
| `rollback 12` | Náhled návratu ke starší definici, po schválení nová revize |
| `exit` | Odhlášení z konzole. Přijatou změnu dokončí server |

Příkaz můžete uvést rovnou za URL, například `dotnet 4OpenAdmin.Console.dll --infrastructure https://localhost:7443 edit`. V režimu bez serveru uložíte soubor na disk, ke kontrole vůči živým uzlům použijte připojenou relaci.

| Klávesy | Funkce |
|---|---|
| Ctrl+G, F1 | Nápověda |
| Šipky, Home, End, PgUp, PgDn | Pohyb a posouvání |
| Tab, Shift+Tab | Dvě mezery, zmenšení odsazení |
| Ctrl+W, Ctrl+T | Hledání, přechod na řádek |
| Ctrl+K, Ctrl+U | Vyjmout řádek, vložit řádek |
| F7, F8 | Zpět, znovu |
| Ctrl+O, F2 | Uložit místní soubor po potvrzení cesty |
| F3 | Uložit kopii pod novým jménem |
| F4 | Místně ověřit text `GameWorld` v2 bez uložení a odeslání |
| F5 | V připojeném editoru `edit` ověřit `GameInstance` v1 a zobrazit plán na serveru |
| F6 | Po přečtení plánu opsat zobrazený kód a potvrdit Enterem |
| Esc | Zrušit výzvu nebo zahodit náhled |
| Ctrl+X, F10 | Opustit editor. Při neuložené změně se editor zeptá |

**Zápis na disk nic nenasazuje.** Po potvrzení F6 se vrátíte do konzole. Sledujte `wait ID` podle vypsaného identifikátoru. Poté zkontrolujte `status` a `history`. Server změnu provede nezávisle na relaci správce. Při změně revize nebo relevantního inventáře je nutný nový náhled. Místní koncept si před načtením nové revize uložte pomocí F3.

Tento pilot spravuje `4open.io/v1`. Agent se připojuje na `/agents/v2` i pro tuto verzi YAML. Samostatnou laboratoř `GameWorld` a příkazy `world-*` popisuje [P4 ve zdrojovém repozitáři](../../docs/modularni-jadro/P4.md). Pokud máte také podepsanou sadu `4OpenLab-linux-amd64.tar.gz`, ověřte její podpis před rozbalením a postupujte podle přiloženého `4OpenLab/README.md`. Obě sady fungují nezávisle bez souborů z repozitáře.

## První server

Použijte Linux s Docker Engine API 1.44 nebo vyšším a Compose v2.24+, případně Docker Desktop v režimu linuxových kontejnerů pod WSL2. Instalační skript spusťte v Linuxu nebo uvnitř WSL2 na linuxovém souborovém systému. Potřebujete Python 3.10+ a OpenSSL 3. Pilot předpokládá přístup pomocných služeb k `/var/run/docker.sock`. Jeden Docker Engine odpovídá jednomu uzlu. Serverové obrazy v balíčku jsou pro Linux amd64.

### Ověření balíčku

Před rozbalením ověřte otisk veřejného klíče vydavatele nezávislou cestou. Pilotní klíč slouží jen pro toto sestavení. Veřejný klíč pro podepisování katalogu vznikne zvlášť při inicializaci.

```sh
sha256sum release.pem
openssl dgst -sha256 -verify release.pem -signature 4OpenAgent-linux-amd64-pilot.tar.gz.sig 4OpenAgent-linux-amd64-pilot.tar.gz
openssl dgst -sha256 -verify release.pem -signature 4OpenAdmin-pilot.tar.gz.sig 4OpenAdmin-pilot.tar.gz
tar -xzf 4OpenAgent-linux-amd64-pilot.tar.gz
tar -xzf 4OpenAdmin-pilot.tar.gz
cd 4OpenAgent
python3 bootstrap.py load
```

Příkaz `load` načte lokální tagy `open-local/agent:dev`, `open-local/helper:dev` a `open-local/host:dev` a ověří jejich ID. Použijte samostatný Docker Engine, pokud tyto tagy využívá jiná instalace. Balíček neobsahuje herní obrazy ani herní databáze.

### Sestavení ze zdrojů

Zvolte nový nebo prázdný výstupní adresář bez symbolických odkazů. Soukromý klíč uložte mimo něj. Skript zveřejní oba archivy společně až po ověření obou podpisů.

Při práci z repozitáře spusťte v adresáři `deploy/distributed` příkaz `bash build-local.sh` s .NET SDK 10. Kroky rozbalení a `load` potom vynechte. Pokud má Docker přístup k NuGet, lze po `init` použít také `docker compose --profile first build`. Vlastní podepsanou sadu sestavíte příkazem `bash release.sh /cesta/vystup /bezpecna/cesta/release.key` s vlastním soukromým klíčem ECDSA.

Pro sestavení bez změn místních značek Dockeru použijte na Linuxu .NET SDK 10, Python 3.10+ a OpenSSL 3. Poslední argument je ověřený otisk obrazu `mcr.microsoft.com/dotnet/aspnet:10.0` pro Linux amd64 nebo příslušného indexu. SDK potřebuje přístup k registru a balíčkům. U tohoto postupu nemusí na sestavovacím stroji běžet Docker.

```sh
bash release.sh /cesta/vystup /bezpecna/cesta/release.key --sdk-archive "$ASPNET_BASE_DIGEST"
```

Oba postupy vytvářejí stejný formát sady. Před instalací ověřte podpisy. Až `load` na cílovém stroji nahraje obrazy do Dockeru.

### Založení a obnovení

Pokud Docker předává kontejnerům nastavení proxy, přidejte do `NO_PROXY` i `no_proxy` pro Agenta místní jméno `orchestrator` a přesný název nebo adresu správy. Totéž platí pro adresu správy v prostředí konzole. Ostatní výjimky zachovejte. Provedení přímého spojení ověřte v konzoli příkazem `status`.

Příklad s `localhost` je pouze pro místní zkoušku. **Pro více uzlů už při prvním `init` nahraďte `localhost` dosažitelným privátním DNS jménem nebo IPv4 adresou.** Pro `localhost`, adresy 127.0.0.0/8 ani `0.0.0.0` skript pozvánku nevydá. Před `start` nastavte v `.env` podle potřeby `ADMIN_BIND` a `AGENT_BIND` na adresy privátního rozhraní. Výchozí je 127.0.0.1. Omezte firewall na klienty správy pro TCP 7443 a Agenty pro TCP 9443.

```sh
python3 bootstrap.py init --host localhost --node node-a
python3 bootstrap.py start
python3 bootstrap.py operator spravce
docker compose --profile first ps
docker compose logs --tail=10 agent
```

Příkaz `init` připraví identitu uzlu, certifikační autoritu, certifikáty, podepsaný katalog i klíče pro podepisování a šifrování v `runtime.init`. Dokončený adresář přejmenuje na `runtime`. Instalační příkazy spouštějte jednotlivě pod stejným účtem.

- Zůstal-li po přerušení `runtime.init`, zopakujte `init` se stejným hostitelem, jménem uzlu a totožným obsahem katalogu. Skript ověří deník a zachová již vytvořenou identitu. Při chybějících či změněných souborech zastavte postup a prověřte původní instalaci. Nemažte deník ani klíče.
- Existující `runtime` příkaz `init` nepřepíše. Po dokončeném založení prvního uzlu nebo přerušené inicializaci databáze pokračujte příkazem `start`.

Zadávejte heslo o 14 až 256 znacích v soukromém terminálu. Zobrazené URI `otpauth` patří výhradně do autentikátoru správce. Pokud byl účet vytvořen a zápis MFA se přerušil, spusťte v soukromém terminálu `docker compose --profile first run --rm --no-deps orchestrator --enroll-mfa spravce`. Příkaz nahradí předchozí faktor.

Na počítači správce ověřte otisk `runtime/host/ca.pem` a používejte důvěryhodnou CA. Pro místní test na Linuxu lze omezit důvěru na jediný proces.

```sh
SSL_CERT_FILE="$PWD/runtime/host/ca.pem" dotnet ../4OpenAdmin/4OpenAdmin.Console.dll --infrastructure https://localhost:7443
```

Pro první kontrolu zadejte v konzoli `edit smoke.yaml`, F5, F6 a zobrazený kód. Příkazem `status` zkontrolujte `probe`. Otevřete `edit`, změňte `Running` na `Stopped` a potvrďte nový plán. Odstranění položky ze seznamu vyvolá v náhledu akci `Remove`. Test používá přesný digest obrazu Kubernetes pause jako neherní testovací proces v roli Patch. Jeho stažení vyžaduje přístup k registru nebo předem dostupný obraz se správným RepoDigest. Příklad Europe s revizí 12 popisuje cílové rozložení se dvěma uzly a vyžaduje vlastní katalog.

## Připojení dalšího uzlu

Příkazy spouštějte v adresáři s `bootstrap.py`. Předem ověřte čas na obou strojích. Během **15 minut** od vydání pozvánky musí proběhnout žádost, schválení i ověření při `join`. Adresář `runtime/offline` ani soukromé klíče mezi stroji nepřenášejte.

1. Na `node-b` ověřte a rozbalte sadu Agenta, spusťte `python3 bootstrap.py load`. Vzdálený uzel nepoužívá `init`.
2. Na prvním serveru `node-a` spusťte `python3 bootstrap.py invite node-b`. Důvěrnou cestou doručte na `node-b` kopii `runtime/node-b.invitation`. Originál ponechte pro schválení.
3. Na `node-b` spusťte `python3 bootstrap.py request /cesta/node-b.invitation`. Vraťte pouze `runtime/request.json`. Vypsaný otisk SHA-256 žádosti o certifikát (CSR) sdělte správci nezávislým kanálem.
4. Na `node-a` spusťte `python3 bootstrap.py approve /cesta/request.json`. Na výzvu v soukromém terminálu zadejte nezávisle získaný otisk CSR. Bez terminálu jej předejte pomocí `--csr-sha256 OTISK_CSR`. Skript ověří pozvánku, podpis CSR, jméno uzlu i katalog. Po schválení spotřebuje pozvánku a vypíše otisk vydaného certifikátu. Uschovejte ho pro výměnu nebo odvolání.
5. Zkopírujte na `node-b` jen adresář `runtime/responses/node-b` včetně podadresáře `catalog`. Porovnejte výstup `openssl x509 -in /cesta/node-b/agent.pem -outform DER | sha256sum` s otiskem z `approve` bez ohledu na velikost písmen. Při shodě spusťte `python3 bootstrap.py join /cesta/node-b`. Ověří se autorita a vydavatel podle pozvánky, podpis katalogu i vazba certifikátu na místní klíč.

Po změně schválených otisků nechte doběhnout rozpracované operace a na `node-a` znovu vytvořte pouze Orchestrátor. Tím načte `runtime/host.env` a ostatní Agenti se znovu připojí.

```sh
docker compose --profile first up -d --force-recreate --no-deps --no-build orchestrator
```

Na `node-b` spusťte `python3 bootstrap.py worker`. Agent se připojí odchozím spojením. V Adminu ověřte `status`.

**Po přerušení.** Před zápisem otisku do `runtime/host.env` opakujte `approve` se stejnou žádostí, platnou pozvánkou a katalogem. Po zápisu použijte vydanou odpověď. Přerušený `join` opakujte s původní odpovědí. Po vypršení pozvánky lze dokončit jen instalaci s platným podepsaným deníkem v `runtime/join.pending`. Jinak prověřte stav obou uzlů. `request` existující identitu nepřepíše.

### Výměna certifikátu vzdáleného Agenta

Výměnu proveďte ještě za platnosti stávajícího certifikátu. Zachovejte adresář `runtime`, identitu uzlu i svazky `authority`, `journal` a `ownership`. Vyhraďte čas na krátké přerušení správy.

1. Na `node-b` spusťte `python3 bootstrap.py rotate-request`. Přeneste na první server pouze `runtime/rotation-request.json`. Žádost je podepsaná dosavadním klíčem a platí 15 minut.
2. Ověřte oba otisky nezávisle na souboru. `Previous` je SHA-256 současného certifikátu v kódování DER. Porovnejte jej s posledním schváleným otiskem pro `node-b`. Otisk nové žádosti `CSR SHA256` získejte samostatným kanálem z uzlu. Za `DOSAVADNI_OTISK` a `OTISK_CSR` dosaďte vždy 64 hexadecimálních znaků bez dvojteček.
3. Na `node-a` spusťte `python3 bootstrap.py rotate-approve /cesta/rotation-request.json --previous DOSAVADNI_OTISK --csr-sha256 OTISK_CSR`. U nové instalace se původní certifikát odvolá již v tomto kroku. Správa uzlu se proto přeruší, dokud Orchestrátor nenačte nový otisk z `runtime/host.env` a Agent nový klíč. Na `node-b` vraťte pouze vypsaný veřejný certifikát z `runtime/rotations`.
4. Na `node-b` spusťte `python3 bootstrap.py rotate-install /cesta/vydany.pem` se skutečnou cestou k certifikátu. Porovnejte nový otisk s výstupem `rotate-approve`. Při shodě na `node-a` znovu vytvořte Orchestrátor příkazem výše a na `node-b` pouze Agenta.

```sh
docker compose up -d --force-recreate --no-deps --no-build agent
```

Nový otisk začne Orchestrátor používat až po opětovném vytvoření kontejneru. V Adminu ověřte `status`. Před změnou otisku v `runtime/host.env` lze žádost obnovit pomocí `rotate-request` se stejným připraveným klíčem. Po změně použijte již vydaný certifikát. Přerušený `rotate-install` dokončete se stejným souborem, pokud zůstal adresář `runtime/offline/rotation`.

### Odvolání vzdáleného Agenta

Při plánovaném vyřazení nejprve dokončete odstranění nebo přesun dotčených služeb. Nedostupný uzel blokuje plány, které vyžadují jeho inventář, včetně nedokončeného odstranění. Odvolání samo nezastaví kontejnery ani nesmaže data.

Na `node-a` použijte aktuální schválený otisk certifikátu daného uzlu. Po úspěšném `revoke` vždy znovu vytvořte Orchestrátor, aby načetl zúžený seznam schválených uzlů.

```sh
python3 bootstrap.py revoke node-b --previous DOSAVADNI_OTISK
docker compose --profile first up -d --force-recreate --no-deps --no-build orchestrator
```

Nový `init` vytvoří `runtime/host/revoked-pins` a do `runtime/host.env` zapíše `Infrastructure__RevokedPinsFile=/credentials/revoked-pins`. S tímto nastavením nový Orchestrátor odmítne odvolaný certifikát při příští kontrole i na otevřeném spojení. Již vydaný krok tím nezruší. Při nejasném výsledku zkontrolujte deník a skutečný stav služby. Pokud nastavený seznam chybí nebo je poškozený, Orchestrátor odmítne přístup všem Agentům.

**U starší instalace bez tohoto nastavení začne odvolání platit až po opětovném vytvoření Orchestrátoru.**

Jméno odvolaného uzlu **nelze znovu použít**. Zachovejte záznam `runtime/offline/node-b.retired`. Pokud se postup přerušil po jeho zápisu a původní otisk stále figuruje v `runtime/host.env`, zopakujte stejný příkaz `revoke`. Výměna a odvolání jsou určené pouze pro vzdálené Agenty.

## Správa katalogu a služeb

Příklad `catalog.example.json` obsahuje povolené prostředí, instanci, odkaz na databázi, sady balíčků, typ služby, povolené uzly a přesné OCI reference. Pro herní obrazy přidejte příslušné položky. Uchovejte i použité historické sady. Novou verzi vydávejte pod novým názvem. Příkaz `python3 bootstrap.py sign katalog.json` podepíše katalog. Doručte `catalog.json` a `catalog.sig` všem uzlům, zachovejte ověřený `publisher.pem` a obnovte dotčené kontejnery příkazem `docker compose --profile first up -d --force-recreate --no-build` na prvním uzlu a bez `--profile first` na ostatních. Katalog se načítá při startu.

- `Network` označuje lokální uživatelskou síť typu bridge. Bez ní je síť vypnutá. Přidejte `CreateNetwork: true` v JSON pro automatické vytvoření. Síť bridge nepropojuje dva Docker hostitele.
- `DataVolume` se připojí do `/var/lib/4open`. `CreateDataVolume` povolí jeho vytvoření. Jmenované svazky se při výměně ani odstranění služby nemažou.
- `ConfigVolume` musí obsahovat již připravený `appsettings.Production.json` a případné certifikáty. Připojuje se pouze pro čtení do `/run/4open-config`. Nastavení databáze a spojení Mapy s Worldem připravte v tomto svazku. Do YAML ani katalogu neukládejte hesla. `connectionRef` kontroluje identitu odkazu, přihlašovací údaje nevyhledává.
- `ClientPort` a `PublishedPort` zpřístupní jeden TCP port na všech rozhraních hostitele. Používejte je pouze pro povolené koncové body a chraňte je firewallem. Řídicí porty nepublikujte veřejně.
- Lokální metriky nastavte v `runtime/agent.env` pod `Agent__Monitors__JMENO__` s položkami `Host`, `Port`, `Protocol`, `Type`, `Tls__CertificatePath`, `Tls__ServerName` a `Tls__ServerSha256`. Připojte ke stejné privátní síti pouze Agenta a spravované služby. Služba důvěřuje otisku certifikátu Agenta s rolí Control. Pro Login, Patch a Log zvolte na obou koncích `CT` nebo `4Open`, na službě přes `Monitoring__Protocol` a `Monitoring__Service`. World a Map používají CT. Jeden cíl obsluhuje jediná cesta.

## Řízená odstávka herní instance

Údržba se vztahuje na všechny spravované služby Login, Map a World jedné instance. Log a Patch zůstávají ve svém režimu. Předem ověřte, že YAML obsahuje všechny vstupní služby a že neexistuje jiný vstup do hry. Uzavření přihlášení zajišťuje zastavení kontejnerů Login. Mapy při ukončení odpojí hráče. Ohlášení odstávky hráčům a test s klientem zajišťuje správce.

Každý přechod má samostatný náhled a potvrzení kódem. Proveďte ho až po dokončení předchozího kroku a načtení čerstvého inventáře. Režim údržby se ukládá do deníku Orchestrátoru a přetrvá jeho restart. YAML zachovává požadované hodnoty `Running` a `Stopped`, komentáře i původní pořadí klíčů. Každé potvrzení přechodu posune revizi.

1. Zkontrolujte `status`, zálohy, aktuální přiřazení a dostupnost všech uzlů. Každá běžící Mapa musí hlásit `Map shutdown Ready`. Pro sledování Map a Worldů nakonfigurujte na Agentech privátní trasy CT s mTLS. Ověřte `Monitor Responding` a `ChannelsReported`. Režim `Observe` odstávku nedovoluje.
2. Zadejte `maintenance on`, přečtěte si plán a zadejte potvrzovací kód. Orchestrátor nejprve zastaví Loginy. Po čerstvém hlášení o jejich zastavení zadá jednotlivým Agentům krok `Drain`. Počká na potvrzení uložení všech běžících Map a teprve poté zastaví Worldy. Sledujte `wait` a `status`. Během údržby se automatické restarty pozastaví.
3. Po výsledku `Succeeded` můžete přes `edit` změnit sadu balíčků. V náhledu uvidíte skutečný cíl `Stopped`. Při výměně zastaveného kontejneru se neověřuje start nové verze. Uchovejte předchozí schválenou verzi a zálohu dat.
4. Zadejte `maintenance warmup` a potvrďte plán. Nejprve se spustí požadované Worldy a po jejich ověření příslušné Mapy. Služby s původním stavem `Stopped` zůstanou zastavené. Přihlášení je stále uzavřené. Zkontrolujte `wait`, `status`, funkčnost služeb a registrace. Pro další změny YAML se vraťte přes `maintenance on`.
5. Po kontrolách zadejte `maintenance off`. Orchestrátor před náhledem, při potvrzení a před vydáním každého příkazu ke spuštění Loginu vyžaduje čerstvá hlášení běžících Worldů a Map, odpovědi monitorů a shodu čísel a kanálů Map s registrací u Worldu. Ověřte `wait` a `status`. Stav `Off` se zapíše až po dokončení. Při více Loginech může být během otevírání část z nich už dostupná.

### Podmínky potvrzení uložení Mapy

Sestavte Mapu ze stejné revize zdrojů příkazem `docker build -f Servers/TMapSvr.Net/Dockerfile -t moje-mapa:aktualni Servers` v kořeni repozitáře. Vlastní sestavení publikujte do důvěryhodného registru a jeho digest schvalte v katalogu. Balíček správy herní obrazy neobsahuje. Pro přechod ze starších obrazů použijte samostatné servisní okno s ověřeným uložením dat. Starší Mapy bez potvrzení nelze zapojit do příkazu `maintenance on`. Pro běžící Mapu s podporou potvrzení je přímá výměna, odebrání, zastavení a restart blokována.

Obraz Mapy má štítek `io.4open.map-shutdown=save-queue-v1`. Controller při vytvoření Mapy předá `FOUROPEN_MAP_SHUTDOWN=save-queue-v1`. Zachovejte přímý vstupní bod procesu bez prostředníka, který by přepsal návratový kód. Při `Drain` Agent přes Docker API pošle SIGTERM konkrétnímu ID a čeká na ukončení. Nepoužívá vynucený SIGKILL. Mapa má na ukončení hostitele tři minuty, krok Agenta platí čtyři minuty.

Mapa počká na obsluhu odpojení, zpracování fronty událostí a dokončení `SaveAllCharDataAsync` se zapnutou SQL frontou. Kontroluje i nevyřízené záznamy. Kontejner s tímto protokolem potvrzuje úspěch návratovým kódem 0. Agent navíc kontroluje vlastnictví, generaci, obraz, stav procesu a chyby Dockeru. `Saved` označuje potvrzené ukončení, `Idle` vytvořený a dosud nespuštěný kontejner. Agent důvěřuje kódu schválené Mapy. Samostatnou kontrolu dat v SQL neprovádí.

Při `Unconfirmed`, `SaveUnconfirmed` či `Unknown` ponechte přihlášení zavřené. Ověřte deník, logy Mapy, stav SQL fronty a výsledek `docker inspect` na dotčeném uzlu. Zachovejte původní data a vlastníka fronty. Příkaz `acknowledge` sám o sobě nepotvrdí uložení. Po vyřešení příčiny a ověření stavu pokračujte novým náhledem. Přechody mezi fázemi jsou postupné a nevracejí již dokončené kroky na jiných uzlech.

## Aktualizace a návrat v konzoli

Použijte stejnou verzi Orchestrátoru, Agenta, pomocných služeb a Adminu. Před aktualizací správy nechte probíhající operaci doběhnout. Zálohujte deníky, konfiguraci a data. Pro každou novou verzi použijte novou sadu v podepsaném katalogu. Změnu připravíte přes `edit` úpravou `spec.packageSet`. F5 zobrazí plán, přesný digest obrazu a možnost návratu u každé výměny. F6 s kódem potvrzuje celý plán.

Při kombinaci výměny, zastavení nebo odebrání s novými obrazy zařadí Orchestrátor před první zásah kroky `Prepare`. Agenti na příslušných uzlech ověří OCI digest, lokální síť a svazky. Příprava může vytvořit povolené prostředky. Selhání přípravy ponechá stávající kontejnery beze změny. Před prvním zásahem musí mít Orchestrátor čerstvá hlášení dotčených uzlů se shodnými identitami a generacemi kontejnerů. Při výpadku uzlu počká, při změně identity plán ukončí jako `Stale`. Během aktivace Agent připravené prostředky znovu ověří místně.

Při `Replace` Agent nejprve vytvoří zastavený náhradní kontejner. Původní odstraní až po ověření požadovaného stavu náhrady. U běžící služby po startu počká dvě sekundy a při stavu Docker Health `starting` až dalších 60 sekund. Bez HEALTHCHECK dokládá kontrola jen běžící proces. Funkčnost hry ověřte samostatně.

- Pro automatický návrat musí být v obou podepsaných balíčcích shodné `DataSchema` a stejný `DataVolume` nebo oba bez svazku. Cílový balíček musí výslovně povolit původní sadu v `RollbackTo`. Tím vydavatel potvrzuje i kompatibilitu konfigurace. Zachovejte původní konfigurační svazek beze změn. Pilot neověřuje obsah databáze a neprovádí její migrace. Přímou výměnu s rozdílným `DataSchema` odmítne.
- Návrat vyžaduje ověřený běžící původní kontejner této služby. Při prokázaném selhání startu Agent obnoví jeho původní ID a ověří novou generaci. Stav `RolledBack` zastaví plán. Dříve provedené kroky na jiných službách zůstávají. Schválený YAML dál popisuje cílovou verzi, proto `status` ukáže `Drift`. Zkontrolujte skutečný stav a přes `rollback ČÍSLO_REVIZE` schvalte návrat k funkčnímu popisu.
- Bez povoleného návratu nebo při nejistém výsledku po zásahu se aktivace zastaví. Při `Unknown` ověřte na uzlu přes `docker ps -a` a `docker inspect` ID, běh procesů, svazky a jména s příponou `-previous` či `-next`. Souběžné záznamy pro stejnou službu zablokují další automatické zásahy. Než cokoli spustíte, vylučte druhý proces zapisující do stejných dat.
- `wait` si při spuštění zapamatuje ID. Esc ukončí sledování a server pokračuje. Pomocí `wait ID` se vrátíte i ke starší operaci po novém přihlášení. Při přímém volání má úspěšná operace návratový kód 0, neúspěch včetně návratu 1 a ukončení sledování klávesou Esc 2.

### Zkouška v odděleném prostředí

Na čistém zkušebním uzlu použijte při založení `python3 bootstrap.py init --host localhost --node node-a --catalog upgrade.example.json`. Pokračujte kroky `start` a `operator` výše. Použité obrazy musí být dostupné podle uvedených digestů. Testovací služba neobsahuje herní data.

1. Přes `edit smoke.yaml` nasaďte výchozí sadu a vyčkejte přes `wait`.
2. Přes `edit` změňte `packageSet` na `upgrade`. Po potvrzení ověřte přes `wait` výsledek `Succeeded`. Jde o výměnu kontejneru se stejným obrazem pod jinou sadou.
3. Přes `edit` změňte sadu na `broken`. Tento testovací obraz ihned skončí. Ověřte `RolledBack` přes `wait` a `Drift` přes `status`.
4. Pokud je funkční sada revizí 2, potvrďte `rollback 2`. V tomto příkladu plán nevyžaduje další restart.

## Provozní hranice

Orchestrátor neobsahuje připojení k Dockeru ani přímý řídicí konektor hry. Observer a Controller jsou oddělené lokální služby přístupné Agentovi přes unixové sockety. Obě mají vysoce privilegovaný přístup k Dockeru. Samotné připojení socketu jen pro čtení nezakazuje zápis přes API.

Každý plán platí dvě minuty a je vázán na správce, revizi, cíle a inventář. Nečerstvý uzel není způsobilý k nové práci. `Observe` eviduje stav, `Assisted` vyžaduje potvrzení a `Automatic` s pravidlem `Restart` dovolí jednu obnovu zastavené služby po schválení. Vyžaduje navíc výslovné oprávnění `agents.automation`. Chybějící či jiné obrazy se automaticky nenahrazují. Před výměnou Worldu nejprve zastavte jeho Mapy.

Výsledek `Succeeded` potvrzuje provedení kontejnerových kroků. Stav `ChannelsReported` znamená shodu čísla a kanálů ve výpisu Worldu. Identitu procesu Mapy s generací registrace tím nelze nezávisle prokázat. Při `Unknown` ověřte deník a skutečný stav. Až po vypršení kroku a ukončení původního zásahu lze rezervaci uzavřít příkazem `acknowledge ID`. Tím se krok znovu nespustí.

Pilot používá jedinou autoritu se SQLite pro řízení a žurnál revizí. Chraňte celý `runtime`, soukromé klíče uchovávejte mimo provozní stroje, kde je to možné. Zálohujte konzistentně svazky `authority`, `journal`, `ownership` a herní data. Běžné vypnutí provede `docker compose --profile first down` bez přepínače pro odstranění svazků.

První instalace a schvalování probíhají v místní konzoli. Přímé párovací API, automatická distribuce tajných hodnot, plné převzetí cizích kontejnerů, databázové migrace a obnova ze záloh, samoaktualizace správy, 4Open-Web, náhrada zápisů CT a migrace herního MW zůstávají mimo tento pilot. Provoz na Windows, přihlášení hráče a herní databáze vyžadují zvláštní ověření.
