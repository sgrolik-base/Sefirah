# Izolované kontroly logiky

Konzolový testovací projekt kompiluje přímo produkční `ExternalLinkParser.cs`, `PhoneNumberUtils.cs`, `ContactHelper.cs`, `PendingExternalActivation.cs`, `ExternalDialCoordinator.cs`, `DialSubmission.cs` a model výsledku, s balíčkem `libphonenumber-csharp` 9.0.29. Nemění ani nespouští Sefirah. Nejde o testy uživatelského rozhraní, aktivace Windows, telefonování, odesílání SMS, kontaktů v databázi ani instalace aplikace.

Z kořene repozitáře na tomto PC (PowerShell, balíček již v cache):

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dotnet restore tests\Sefirah.LogicChecks\Sefirah.LogicChecks.csproj --source "$env:USERPROFILE\.nuget\packages" --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'Offline restore selhal' }
& $dotnet run --project tests\Sefirah.LogicChecks\Sefirah.LogicChecks.csproj --no-restore
```

Exit 0 = všechny kontroly prošly; nenulový exit = chyba. Testy ověřují současné chování, nikoliv plnou shodu se specifikací. Kompilace vytváří pouze obvyklé ignorované `bin/obj` testovacího projektu. Regionální parsování závisí na nastavení OS; test sémantického párování proto používá mezinárodní čísla.

Aktuální sada má 71 behaviorálních kontrol. Používá skutečné produkční pomocné třídy s fake hodinami a transportem; nespouští skutečný viewmodel ani Windows API. Původní porovnávání textu zdroje historie bylo odstraněno; vazby UI jsou ověřeny source review a buildem, nikoli vydávány za runtime test.