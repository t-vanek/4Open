# 4OpenAdmin a TControl • Stav migrace

Aktuální verze 4OpenAdmin Avalonia 0.1.8, klient 0.2.0-preview.8 a TControl.Host 2.0.0-preview.8 podporují monitoring, náhled a potvrzení zásahů, historii vlastních operací a samostatné hledání v auditu. Historie a audit rozšiřují rozhraní v2 bez dalších příkazů TCP.

- [Historický přehled 55 zpráv k preview.5](4OpenAdmin-stav-migrace-preview5.csv)
- [Instalace, Discovery a přihlášení](../DISCOVERY.md)
- [Nastavení TControl.Host](../../../Servers/TControlSvr.Net/TControl.Host/README.md)
- [Vizuální styl desktopu](../src/4OpenAdmin.Avalonia/STYLE.md)

K preview.5 platilo následující rozdělení. Z 41 původních vstupů správce má osm protějšek v rozhraní v2. Samostatný vstup pro čtení byl záměrně vyřazen. K přenesení zbývá 32 vstupů. Dalších 14 řádků tabulky popisuje zprávy herních služeb. Dostupnost v API a dostupnost v desktopu jsou uvedeny zvlášť.

## Navržené pořadí dalších prací

1. Ověřit stránkování předverzí nad reprezentativní databází TGlobal.
2. Po ověření dat zpřístupnit předverze v Avalonii.
3. Přidat správu operátorů a MFA, moderaci hráčů, časové plány a herní události.
4. Přenést specializované herní příkazy, distribuci souborů a aktualizace. Dokončit kontrolu kompatibility.
5. Ověřit Windows, reálnou topologii TGlobal, herní služby, zátěž po dobu 24 hodin a návrat k předchozí verzi před odstavením původního rozhraní.

## Historické podklady

V adresáři [history](history/) jsou původní návrhy a analýzy. Jejich čísla etap vyjadřují tehdejší plán. Preview.4 a preview.5 nakonec přinesly Discovery a přihlášení přímo v Avalonii včetně samostatného kroku MFA. Platné kontrakty jsou v [TControl.Contracts](../../../Servers/TControlSvr.Net/TControl.Contracts/).

- [Původní plán vývoje](history/TControl-plan-vyvoje.md)
- [Architektura TControl v2](history/TControl-2-navrh.md)
- [Návrh klientské knihovny](history/4OpenAdmin-API.md)
- [Migrace z Happy](history/Happy-migrace.md)
- [Analýza Discovery](history/4OpenAdmin-discovery-analyza.md)
