# 4OpenLab · GameWorld v2 v terminálu

Tato zkouška vytvoří na jednom Linuxu dočasný svět `lab/europe`. Výchozí režim má dva prázdné hostitele. Přepínač `--journey` přidá dvě testovací postavy, obchod, odměnu a vlastní dočasný PostgreSQL 17. Při ukončení smaže své kontejnery, databázi, certifikáty, historii i koncepty YAML. Nepřipojujte produkční data. Zkouška nepoužívá herního klienta.

## Co potřebujete

- Linux x86-64, Python 3.10 nebo novější, Docker CLI a místní Docker Engine s podporou API v1.45 na `/var/run/docker.sock`. Uživatel musí mít oprávnění k Dockeru. Používejte důvěryhodný počítač a ověřené soubory.
- Terminál podporující xterm a funkční klávesy. Doporučená velikost je 120 sloupců a 40 řádků.
- Docker při prvním spuštění načte potřebné obrazy, pokud je dosud nemá. Pro přípravu bez pozdějšího přístupu k registru lze předem spustit příkazy níže. PostgreSQL vyžadují `--journey` a obě samostatné zkoušky obnovy. Samostatná sada obsahuje .NET runtime obou aplikací. Na hostiteli nepotřebujete .NET SDK ani Docker Compose.

```sh
docker --host unix:///var/run/docker.sock pull --platform=linux/amd64 mcr.microsoft.com/dotnet/runtime-deps@sha256:60f122b04983d628ade272415da828786a987d929162c9e73c7e7baf6a8c2871
docker --host unix:///var/run/docker.sock pull --platform=linux/amd64 postgres@sha256:af0fdbc877fc571fd90e131fc083cd84b6ab35e2123a34192592c016cffb8428
```

## Spuštění samostatné sady

Před rozbalením porovnejte výsledek `sha256sum release.pem` s otiskem získaným od vydavatele nezávislou cestou. Při neshodě nepokračujte. V čistém adresáři ověřte podpis pomocí OpenSSL. Rozbalujte jen při výsledku `Verified OK`.

```sh
openssl dgst -sha256 -verify release.pem -signature 4OpenLab-linux-amd64.tar.gz.sig 4OpenLab-linux-amd64.tar.gz &&
tar -xzf 4OpenLab-linux-amd64.tar.gz &&
cd 4OpenLab &&
python3 -B run.py --standalone --interactive
```

Při práci ze zdrojového repozitáře spusťte z jeho kořene `python3 -B scripts/GameHostLab/run.py --interactive`. Tato varianta využívá místní .NET SDK 10. Volitelný přepínač `--source` vybírá zdroj NuGet.

## Samostatná sada bez přístupu k registru

Vydání s obrazy obsahuje tři archivy pro Linux x86-64, jejich podpisy, podepsaný soubor `SHA256SUMS` a veřejný klíč. Na cílovém počítači potřebujete předem nainstalovaný Python, Docker, OpenSSL a běžné nástroje Linuxu. Porovnejte výsledek `sha256sum release.pem` s nezávisle získaným otiskem vydavatele. Při neshodě nepokračujte.

V novém adresáři se soubory vydání ověřte celou sadu ještě před prvním importem. Ověřený seznam musí uvádět právě tři archivy použité níže. Při jakékoli chybě zastavte postup.

```sh
set -e
openssl dgst -sha256 -verify release.pem -signature SHA256SUMS.sig SHA256SUMS
sha256sum --check SHA256SUMS
for file in 4OpenLab-linux-amd64.tar.gz 4OpenLab-runtime-linux-amd64.tar.gz 4OpenLab-postgres-linux-amd64.tar.gz
do
  openssl dgst -sha256 -verify release.pem -signature "$file.sig" "$file"
done
docker --host unix:///var/run/docker.sock image load -i 4OpenLab-runtime-linux-amd64.tar.gz
docker --host unix:///var/run/docker.sock image load -i 4OpenLab-postgres-linux-amd64.tar.gz
tar -xzf 4OpenLab-linux-amd64.tar.gz
cd 4OpenLab
python3 -B run.py --standalone --offline --journey --interactive
```

Obrazy jsou uložené bez značek. Po skončení zůstanou v místním Dockeru. Na stroji bez registru přidávejte `--offline` i ke všem následujícím příkazům s `--standalone`. Program ověří místní ID konfigurace a platformu obrazu. ID konfigurace se liší od otisku indexu v registru. Při chybějícím obrazu se běh zastaví před vytvořením kontejnerů. Při volání `docker create` je zakázané automatické stažení. Při spuštění `run.py` bez `--journey` stačí po ověření celé sady importovat pouze obraz runtime.

## Zkouška se dvěma postavami

Pro interaktivní režim se dvěma testovacími postavami spusťte z rozbaleného adresáře následující příkaz.

```sh
python3 -B run.py --standalone --journey --interactive
```

Herní hostitel A před oznámením připravenosti přesune dvě postavy přes hranici pevných oblastí. Provede obchod za 30 mincí a uloží odměnu za úkol. Ověřte v konzoli přes `world-population 1` počet 2 a přes `world-population 2` počet 0. Po restartu A zkontrolujte obsazenost znovu. Měření přichází každých pět sekund. Po `exit` skript porovná otisk obnoveného pohybu a stav všech 16 tabulek. V interaktivní zkoušce můžete skončit i bez restartu.

Pro automatickou kontrolu nejprve použijte `--journey` bez dalších voleb. Schválí restart A přes Agenta a ověří nový vzorek po obnově. Druhý příkaz navíc přeruší pouze novou dočasnou PostgreSQL po potvrzení zápisů. Ověří obnovu z transakčního protokolu, následný restart A, ztracenou odpověď Agenta, nové přihlášení s MFA a návrat Population po výpadku. B v obou případech zůstane spuštěný.

```sh
python3 -B run.py --standalone --journey
python3 -B run.py --standalone --journey --crash-db --lost-reply
```

Postavy i pravidla úkolu jsou pevné testovací vstupy. Zkouška dokládá obnovu uloženého stavu na jednom počítači. Hráče mezi počítači nepřesouvá a žádný veřejný svět nenasazuje.

## Vyzkoušení konzole

Skript se přihlásí dočasným účtem s MFA. U výzvy `4open>` máte necelých deset minut. V jednom běhu můžete schválit jeden plán restartu nebo relaci ukončit bez restartu.

1. Zadejte `world-population 1` a `world-population 2`. První vzorek může pár sekund trvat. Známá nula označuje prázdný kanál. V režimu `--journey` hlásí první kanál dvě aktivní postavy. `Unknown` znamená nedostupný údaj.
2. Zadejte `world-edit`. Ctrl+G otevře nápovědu, Ctrl+W vyhledávání a F4 ověří i rozepsaný YAML. Esc vás vrátí do editoru. Ctrl+O uloží místní soubor. Příkaz nic nenasazuje.
3. Pro restart zachovejte přesný nainstalovaný text včetně komentářů a konců řádků. Změněný dokument můžete zkontrolovat a uložit. Server jeho nasazení nepovolí.
4. Vyberte jeden z následujících postupů.
   - **Oba hostitelé.** F5 vyžádá náhled. Zkontrolujte revizi, operátora, cíle a platnost 30 sekund. PgDn zobrazí konec plánu. Esc náhled zavře. Pro provedení stiskněte F6 a opište zobrazený kód.
   - **Pouze host-b.** V editoru uložte výchozí text přes Ctrl+O do `/tmp/Europe.yaml`, zavřete editor Ctrl+X a zadejte `world-restart /tmp/Europe.yaml host-b`. Zkontrolujte, že náhled uvádí jen požadovaný cíl. Potvrďte zobrazeným kódem.
5. Pomocí `world-history` zjistěte UUID plánu. Dosaďte jej do `world-status ID`. Při ztrátě odpovědi použijte `world-verify ID`, který pouze ověří doklad o výsledku. Zadejte `exit` pro ukončení.

## Opakovatelné kontroly

Z adresáře rozbalené sady spusťte každý požadovaný scénář zvlášť. Každý vytvoří nové prostředí.

```sh
python3 -B run.py --standalone --console
python3 -B run.py --standalone --console --lost-reply
python3 -B run.py --standalone --single-host host-a
python3 -B run.py --standalone --single-host host-b
```

Při `--console` proběhne také pomalé čtení, výpadek Population, nová registrace a samostatný start s poškozeným snímkem reportéru. Při `--lost-reply` první Agent po uložení výsledku skončí před odesláním odpovědi. Ověření po obnově nesmí operaci zopakovat ani restartovat druhého hostitele.

Nejdřív krátce běží izolovaný vydavatel dočasných certifikátů. Režimy s konzolí potom používají osm kontejnerů. Běží v nich řídicí proces, konzole, tři Agenti, dva herní hostitelé a Population. Při `--journey` přibude devátý kontejner s databází bez TCP. Z aplikačních kontejnerů její místní socket a omezený databázový účet dostane pouze hostitel A. Základní běh bez konzole a Population má pět kontejnerů. Žádnému se nepředává socket Dockeru. Zkušební skript a místní adaptér na Linuxu přístup k Dockeru mají. Řídicí proces předává operace Agentům. Adaptér dovolí každému hernímu Agentovi nejvýše jeden pokus o restart určeného kontejneru. Agent služby Population může jen číst.

## Samostatné zkoušky obnovy

V rozbaleném adresáři `4OpenLab` lze spustit dvě další zkoušky se stejnou dvojicí obrazů. Obě vlastní kontejnery zakládají a odstraňují samy. Nepoužívají žádnou existující herní databázi.

```sh
python3 -B check_interruption.py --standalone --offline
python3 -B check_restore.py --standalone --offline --faults
```

První skript přeruší hostitele uprostřed pohybu, obchodu, úkolu, doručení a potvrzení zprávy. Ověří, že PostgreSQL vrátí rozpracovanou transakci a nový start odmítne neúplný scénář. Druhý skript pořídí zálohu po skončení zápisů, odstraní původní databázi a obnoví svět do nového prázdného PostgreSQL na stejném počítači. Ověří i práva účtu a zachování všech dokladů. Volba `--faults` přidá samostatnou kopii pro kontroly poškozené zálohy, změny oprávnění, záměny ID a chybějících záznamů. Záloha existuje jen v paměti po dobu zkoušky.

## Vlastní sestavení

V kořeni repozitáře použijte .NET SDK 10, Python, OpenSSL 3 a vlastní podpisový klíč ECDSA uložený mimo zdrojový strom. Výstupní adresář musí být nový. Skript vytvoří archiv, oddělený podpis a veřejný klíč.

```sh
python3 -B scripts/GameHostLab/package.py /cesta/nove-vydani /bezpecna/cesta/release.key
```

Pro vydání včetně obou obrazů přidejte k příkazu `--offline`. Před sestavením stáhněte obě výše uvedené reference na stroji s Dockerem pro Linux x86-64. Export vyžaduje místní obraz s odpovídajícím otiskem registru. Fungování exportu bylo ověřeno s Docker Engine 29 a klasickým úložištěm obrazů. Jiný formát vrstev nebo chybějící údaje o obrazu zastaví sestavení. Zdrojová sestava stále potřebuje závislosti .NET. Režim bez registru se vztahuje na provoz rozbalené laboratoře.
