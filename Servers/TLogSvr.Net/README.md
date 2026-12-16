# TLog.Server · provozní sběr v profilu 4open

Tato služba běží samostatně na .NET 10. Původní služba C++ zůstává v adresáři ../TLogSvr. Rozsah nového sběru je omezený na číselné provozní údaje. Historická databáze TLogu, vyhledávání podle účtů a úplný obsah herních událostí zůstávají mimo tento profil.

## Přenos

- Port 4716/UDP je dostupný jen uvnitř sítě Compose. Login a Patch posílají každých 30 sekund zprávu s označením 4OL1, jedním bajtem typu služby (2 nebo 5) a počtem klientských spojení UInt32 v pořadí little endian. Provoz přihlášení ani aktualizací nečeká na TLog.
- Příjemce umí přečíst také číselné ID zdroje a kód akce ze starší zprávy LP_LOG pro Windows x86. Kontroluje rozsah délky, deklarovanou velikost a typ zprávy. Nepřebírá text, klíče, adresy ani binární obsah události. Ověření provedl test s vytvořeným paketem. Skutečné odesílatele C++ a další varianty zarovnání je třeba ověřit před použitím.
- Číselná pole jdou do strukturovaného konzolového logu. Profil Dockeru používá ovladač local s nejvýše pěti soubory po 10 MB. UDP nezaručuje původ ani doručení. Počítadla slouží k diagnostice. Nelze je používat k autorizaci nebo jako trvalý audit.
- Port 4717/TCP vyžaduje vzájemně ověřené TLS s Orchestratorem. Přenáší součty přijatých a odmítnutých datagramů od spuštění. Restart je vynuluje. Dostupnost procesu sama nepotvrzuje doručování zpráv.

## Spuštění a kontrola

Vygenerujte [konfiguraci profilu 4open](../../Tools/4OpenAdmin/docs/README.md) a použijte dvojici souborů Compose. Ve správě služeb otevřete Globální služby a TLog. Při běžícím Login a Patch by počet přijatých zpráv měl růst přibližně po 30 sekundách. Příjem UDP ani port pro kontrolní spojení nevystavujte veřejně.

Z kořene repozitáře spusťte `dotnet test Servers/TLogSvr.Net/TLogSvr.slnx -c Release`. Testy používají dočasné certifikáty a místní TCP i UDP.
