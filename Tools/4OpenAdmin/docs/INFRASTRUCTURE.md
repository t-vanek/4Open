# Instance a infrastruktura v 4OpenAdmin 0.5.6

## Nasazení

Při přechodu z 0.5.4 postupujte podle [návodu pro domény](DOMAINS.md). Následující kroky platí pro starší instalace.

1. Aktualizujte 4OpenOrchestrator. Zachovejte nastavení instance, certifikáty a databázi správy.
2. Aktualizujte 4OpenAgenta na každé sledované instalaci. Ponechte mu jeho vlastní deník a identitu. Observer a World se při přechodu z 0.5.3 nemění.
3. Aktualizujte 4OpenAdmin.Client, konzoli a desktop. Znovu se přihlaste, aby klient načetl schopnosti nové relace.

Nové měření běží automaticky po připojení k podporovanému Orchestrátoru. Na Agentovi je lze vypnout nastavením `Agent__ReportInfrastructure=false` a restartem Agenta. Není potřeba přidávat oprávnění kontejneru, přístup k Docker socketu ani přípojné body hostitele. Schéma databáze se nemění.

## Ověření

V konzoli V2 použijte po přihlášení příkaz `status` a ověřte `SupportsInstance`. Příkaz `instance` vrátí aktuální stav jediné instance včetně registrovaných služeb a měření. Po spuštění počkejte na dvě hlášení a příkaz zopakujte. U dvou instancí zkontrolujte rozdílné `InstanceId` a shodu s výběrem v příslušném okně.

Po přihlášení vyberte v přehledu **Infrastruktura**. Konzole V2 nabízí i samostatné dotazy `overview` a `infrastructure`. Při omezení skupin na 0 zůstávají dostupné společné služby a zmizí herní servery.

## API

`GetInstance(Query)` odvozuje instanci z relace. Vyžaduje `services.read`, `agents.read`, povolenou skupinu 0 a při výběru instance také přístup k jejímu GUID. Klient nemůže dotaz přesměrovat na jinou instalaci. Orchestrátor vrací služby podle právě platných skupin operátora. Čtení nepřidává práva ke spouštění služeb ani k ruční kontrole.

```csharp
if (session is IInstanceReader { SupportsInstance: true } reader)
{
    var snapshot = await reader.GetInstanceAsync(cancellationToken);
    var inventory = snapshot.Instance;
    var system = snapshot.Infrastructure;
    // Stejná časová základna jako v odpovědi Orchestrátoru.
    if (system != null && session.ReadMonitoring().ServerNow < system.ExpiresAtUtc)
        Console.WriteLine($"{inventory.Name} · {system.Platform} · {system.AvailableProcessors} CPU");
}
```

`InstanceSnapshot` obsahuje inventář s jeho revizí, stav a verzi Agenta, údaje o Orchestrátoru, čas sestavení a volitelný vzorek infrastruktury. Při ztrátě spojení platnost ukončete ihned. Po změně relace zahoďte předchozí snímek. Starší Orchestrátor schopnost neinzeruje. Volání bez podpory vrací `InstanceUnavailable`. Při chybějícím registru vrací hostitel `NotReady`. Starší Agent dál hlásí podporované služby bez nového vzorku.

## Jak číst hodnoty

| Pole | Zdroj a význam |
|---|---|
| `Platform`, `SystemVersion`, `Architecture` | Systém, číselná verze jádra či OS a architektura podle .NET |
| `InContainer` | Indikace kontejneru podle prostředí .NET nebo příznaku Dockeru. Jde o pomocný údaj |
| `AvailableProcessors` | Logické procesory dostupné Agentovi podle .NET. Zohledňují omezení procesu |
| `UptimeSeconds` | Doba běhu systému v sekundách podle systémového čítače |
| `CpuPercent` | Vytížení z rozdílu dvou systémových čítačů Linuxu nebo Windows v rozsahu 0 až 100 |
| `TotalMemoryBytes`, `AvailableMemoryBytes` | Celková a dostupná fyzická paměť z /proc/meminfo nebo GlobalMemoryStatusEx |
| `VolumeBytes`, `FreeVolumeBytes` | Velikost svazku a místo dostupné Agentovi v adresáři deníku. Bez konfigurace deníku se měří svazek aplikace |
| `ReceiveBytesPerSecond`, `SendBytesPerSecond` | Součet příjmu a odesílání na aktivních rozhraních bez lokální smyčky, v bajtech za sekundu |
| `MeasuredAtUtc`, `ExpiresAtUtc` | Odhad času vzorku na hodinách Orchestrátoru podle stáří v hlášení a konec platnosti |

V Dockeru CPU a RAM odpovídají systémovým čítačům viditelným uvnitř kontejneru. Mohou popisovat celý hostitelský systém. Síť odpovídá rozhraním v síťovém prostoru Agenta. U virtuálních rozhraní se může část provozu započítat vícekrát. Hodnoty nelze přisuzovat jednotlivým herním službám.

Agent zahajuje samostatné měření při pravidelném hlášení každé dvě sekundy. Současně může běžet jen jeden odběr. Výpadek zdroje, první vzorek rychlosti, změna rozhraní nebo reset čítače vedou k hodnotě `null` u dotčené metriky. Nula je platné měření. Po pěti sekundách, při výpadku Agenta nebo po zrušení jeho registrace Orchestrátor vynechá celý vzorek. Uchovává pouze poslední hlášení aktuální relace. Přenos neobsahuje názvy rozhraní, IP adresy ani cesty k souborům.
