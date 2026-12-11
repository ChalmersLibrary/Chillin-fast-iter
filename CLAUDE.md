# Pågående migreringar

Projektet genomgår två migreringar i följd:

1. **Umbraco-borttagning** — klar, se [TODO-remove-umbraco.md](TODO-remove-umbraco.md) (alla punkter ikryssade).
   Behåll filen som historik och referens för arkitekturbeslut tagna under arbetet.
2. **.NET Framework-borttagning** — pågående, se [TODO-remove-dotnet-framework.md](TODO-remove-dotnet-framework.md).
   Målet är att migrera från .NET Framework 4.6.1 (`System.Web`/IIS) till modern .NET. Detta är ett
   väsentligt större ingrepp än Umbraco-borttagningen.

   **Motivet är att komma bort från Windows.** Appen ska kunna byggas, köras och testas direkt på
   Linux — så att ingen Windows-VM behövs lokalt och en Linux-devcontainer kan användas. Driften
   flyttar med: Azure App Service byter från Windows- till **Linux-plan**, vilket ger samma OS i
   utveckling och drift. Appen körs på **en instans** (ingen SignalR-backplane, filbaserad
   medlemslagring OK).
   Filen är indelad i faser (0a–11) som ska tas i ordning, och inleds med en tabell **Fastställda
   designbeslut** (target framework, lagring, driftmiljö, mail, skalning). De besluten är avstämda med
   användaren och ska inte omprövas utan ny avstämning. Notera särskilt att **databasen tas bort helt**
   — EF6 och SQL Server ersätts av en JSON-fil per order, se fas 7.

   **Fas 0a är inte migreringsarbete** utan latenta defekter som upptäcktes vid inventeringen — bl.a. att
   log4net är helt okonfigurerat sedan Umbraco-borttagningen och att två maskin-till-maskin-endpoints
   blockeras av det globala `[Authorize]`. De görs tidigt för att de är billiga och oberoende, inte för
   att de är akuta.

   **Brytpunkten efter fas 2** är den punkt där appen för första gången går att köra i webbläsare
   (Kestrel i Linux-containern). Där sattes Chromium upp (numera körs
   webbläsartesterna med Playwright i [e2e/](e2e/README.md)), och därifrån ska webbläsarkontroll
   användas löpande genom fas 3–8 — inte sparas till slutet.

   **Fas 10c** är fynden från helgranskningen 2026-12-10 (latenta fel i lagring, mail/jobb, säkerhet,
   Claudeborgen). Tas i ordning före fas 11; säkerhetspunkterna är medvetet kortfattade eftersom repot
   är publikt.

   **Fas 11** är avstämningslistan för genomtestningen före driftsättning, inklusive de punkter från
   Umbraco-borttagningen som ännu är markerade "ej verifierat i webbläsare".

## Driftläge

Ingenting av Umbraco-borttagningen är driftsatt. Hela arbetet ligger på grenen `test` (dit
`remove-umbraco`, `remove-dotnet-framework` och `claudeborgen` slogs ihop; de grenarna togs bort
2026-12-10); `master` är fortfarande den driftsatta Umbraco-versionen. Backporta därför **inte**
rättningar till `master` — allt hör hemma på `test`. Umbraco-borttagningen och .NET Framework-borttagningen
driftsätts tillsammans, efter en samlad genomtestning (fas 11).

Praktisk konsekvens: fel som hittas i den här kodbasen är latenta, inte pågående driftincidenter. Beskriv
dem som sådana. Omvänt betyder det att appen aldrig har körts skarpt i sitt nuvarande skick — bygge och
grön testsvit säger mycket lite om att den faktiskt fungerar, vilket är varför fas 11 finns.

Testtäckningen i [Chalmers.ILL.Tests](Chalmers.ILL.Tests) är bristfällig. Innan en punkt i endera TODO-listan
görs klar: lägg till eller verifiera ett characterization-test som täcker nuvarande beteende för den
berörda ytan (kontroller/flöde), om det saknas. Testet ska verifiera beteende (t.ex. via HTTP-anrop/output)
snarare än interna implementationsdetaljer (Umbraco-typer, `System.Web`-typer, etc.), så att det överlever
omskrivningen.

## Arbetsrutiner

Föredra **Edit-verktyget** framför Bash/PowerShell-kommandon när båda kan lösa uppgiften, eftersom
edits är förhandsgodkända och inte kräver användarinteraktion. Använd scripts bara när det inte finns
ett Edit-alternativ (t.ex. ta bort filer, köra byggen/tester), eller när antalet edits skulle bli
oskäligt stort.

**När du körs av claudeborgen-runnern** (ett samtal från startsidan, se
[claudeborgen/DESIGN.md](claudeborgen/DESIGN.md)) gäller runnerns regler i stället för stycket nedan:
committa och pusha inte själv, utan låt runnern göra det. Den bygger före push och kör testerna efter.

**Driftsätt snabbtestservern efter push** till `test`: `node claudeborgen/runner/deploy.mjs`. Det pushar commiten till Azure
Local Git, precis som runnern gör, och vägrar commitar som inte finns på GitHub. Om kommandot
säger att Azure-adressen saknas är devcontainern inte uppsatt för det än (se
[claudeborgen/DESIGN.md](claudeborgen/DESIGN.md), "Komma igång"). Säg det, men låt det inte stoppa
arbetet.

Committa och pusha alltid ändringar direkt när en avgränsad uppgift är klar och testerna är gröna
(se [Testrutiner](#testrutiner)) — utan att fråga om lov varje gång. Detta gäller enbart grenen
`test` (och runnerns tillfälliga grenar `claudeborgen/<id>`, som bara runnern hanterar); pusha aldrig
till `master` (se [Driftläge](#driftläge)). Skriv commit-
meddelanden på samma sätt som befintlig historik. Om testerna inte är gröna: committa inte, utan
rapportera felet istället.

## Testrutiner

Kör alltid testerna **innan** och **efter** kodändringar för att säkerställa att befintligt beteende
inte brutits. Båda projekten är SDK-style sedan fas 1a och targetar `net10.0` sedan fas 1b, så bygge
och tester körs med `dotnet`, förhandsgodkänt i `.claude/settings.local.json`:

**1. Bygg:**
```bash
dotnet build Chalmers.ILL.Tests/Chalmers.ILL.Tests.csproj /p:Configuration=Debug /v:minimal
```

**2. Kör tester (bara om bygget lyckades):**
```bash
dotnet test Chalmers.ILL.Tests/Chalmers.ILL.Tests.csproj /p:Configuration=Debug /v:minimal
```

**3. Claudeborgen** (`claudeborgen/`, se [claudeborgen/DESIGN.md](claudeborgen/DESIGN.md)) har egna
tester – paketets .NET-del och runnern:
```bash
dotnet test claudeborgen/dotnet/Claudeborgen.Tests/Claudeborgen.Tests.csproj /p:Configuration=Debug /v:minimal
node --test claudeborgen/runner/
```

Alla tester ska vara gröna innan arbetet rapporteras klart.

## Arkitekturnoter

Läget efter Umbraco-borttagningen och efter fas 2/6/7 av .NET Framework-borttagningen (dvs. det
aktuella läget på grenen, inte bara startpunkten för det arbete som återstår):

- **Hosting (fas 2):** ASP.NET Core minimal hosting, `Program.cs`, Kestrel — inget `System.Web`, IIS
  eller `Global.asax`/OWIN kvar. Controllers ärver `Microsoft.AspNetCore.Mvc.Controller`, inte
  `System.Web.Mvc.Controller`. `HttpContext.Current` är borta; kontext går via
  `Microsoft.AspNetCore.Http.HttpRequest`/`HttpResponse` (t.ex. `IMemberInfoManager`s signaturer).
- **DI (fas 6):** `Microsoft.Extensions.DependencyInjection`/`IServiceCollection` via
  `Bootstrapper.RegisterTypes`, inte Unity. `IUmbracoWrapper`/`UmbracoWrapper` är borttagna helt.
- **Konfiguration (fas 6):** `IChillinConfiguration` (`DefaultChillinConfiguration`, backad av
  `appsettings.json`/`appsettings.{Environment}.json`), inte `ConfigurationManager.AppSettings`/
  `App.config`/`Web.config`. `ChillinOrderConfiguration`/`IChillinOrderConfiguration` ligger kvar i
  namnrymden `Chalmers.ILL.UmbracoApi` men är **inte** Umbraco-typer — de är appkonfiguration
  (prevalues). `Bootstrapper.cs` importerar fortfarande `using Chalmers.ILL.UmbracoApi` av den
  anledningen.
- **Lagring (fas 7):** Den primära `IOrderItemManager` är `FileOrderItemManager`
  (`Chalmers.ILL/OrderItems/`) — en JSON-fil per order under `IChillinConfiguration.DataPath/orders/`,
  inte EF6/SQL Server. Databasen är borttagen helt (inget `DbContext`, inga migrationer). Skriv inte
  ny kod som förutsätter en databas. Bilagorna ligger likaså som filer under `DataPath/media/`
  (`FileMediaItemManager`), inte i Azure Blob Storage. Även log4net-loggen ligger under `DataPath`
  (`logs/ChillinTraceLog.txt`, se `Configuration/LogConfiguration.cs`).
- Datamodellen är redan ett dokumentaggregat: varje läsning hämtar hela ordern med `LogItemsList`,
  `AttachmentList` och `SierraInfo`. All sökning, statistik och bulkdata går via `IOrderItemSearcher`,
  aldrig via `DbContext`.
- **Sökning:** `LuceneOrderItemSearcher` — ett Lucene.NET-index på lokal disk (temp-katalogen) med
  en kopia under `DataPath/search-index/`, samma i drift och isolerat läge. Elasticsearch är
  borttaget helt; mallar och chillin-texter ligger som filer under `DataPath` (`FileTemplateService`,
  `FileChillinTextRepository`). Uppstart läser tillbaka kopian; saknas den, eller har `SchemaVersion`
  höjts (höj den när dokumentformatet ändras), byggs indexet om från orderfilerna i bakgrunden och
  `Status.Rebuilding` är sann tills det är klart — kod som behöver *alla* ordrar (schemalagda jobb)
  ska vänta på det. Skäl och mätningar: "Ersätt Elasticsearch med Lucene.NET" i TODO-filen
  (`/home` i App Service är en nätverksdisk med ~10 ms per filoperation). Endast en process åt
  gången kan ha indexet öppet (Lucenes `write.lock` på kopian).
- **Isolerat läge (fas 6/10):** `Chillin:Isolated=true` slår om ett antal DI-registreringar i
  `Bootstrapper.cs` till filbaserade fejkar (mail, låntagaruppslag, FOLIO) för en avskuren
  testserver utan riktiga integrationer. Se `IsolationGuard` och "Fastställda designbeslut" ovan.
- **Tidszon:** appen sätter själv svensk tid vid uppstart (`Chillin:TimeZone`, `AppTimeZone`), oavsett
  maskinens tidszon — orderdatan är serverns `DateTime.Now`. Lita inte på maskinens `TZ`.
- `INotifier.ReportNewOrderItemUpdate` har bara `OrderItemModel`-overloaden kvar; `IContent`-overloaden
  är borttagen.
- **Enkelinstans är en hård förutsättning, inte bara en skalningsdetalj** (se "Fastställda
  designbeslut" ovan). Två saker slutar fungera tyst om appen någonsin körs på fler än en instans:
  `Notifier` skickar SignalR-notiser via `Clients.All`, vilket bara når klienter anslutna till
  *samma* instans — utan en backplane (Azure SignalR Service/Redis) tappar användare på andra
  instanser realtidsuppdateringar utan att något fel loggas. Och den filbaserade lagringen (fas 7:
  `FileOrderItemManager`, `MemberFileStore`) låser bara inom processen — den tål inte flera
  instanser som skriver samtidigt, och har efter fas 7 ingen databas som annars hade hanterat det.
  Skriv inte kod som antar flera instanser (t.ex. distribuerad låsning) utan att först ha löst båda
  dessa.

## TODO-lista

När en punkt i [TODO-remove-umbraco.md](TODO-remove-umbraco.md) eller
[TODO-remove-dotnet-framework.md](TODO-remove-dotnet-framework.md) är genomförd, kryssa i den (`[ ]` → `[x]`)
direkt, som en del av den commit som avslutar punkten (se [Arbetsrutiner](#arbetsrutiner) om
commit/push).
