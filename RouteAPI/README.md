# Vmvt.RouteAPI

ASP.NET Core Minimal API (.NET 10) maršrutų aprašymas objektais: iš `RouteDefinition` → `RouteGroup` → `Route` sukuriami endpoint'ai ir Swagger dokumentacija. Taip pat: vienodas klaidų atsakymo formatas, JSON nustatymai, CORS, `X-Forwarded-*` antraštės ir užklausos parametrų pagalbininkai.

## Paketai

| Paketas | Swagger | Paskirtis |
|---|---|---|
| `Vmvt.RouteAPI.Swagger` | Taip (`/swagger`) | Kūrimas ir testavimas |
| `Vmvt.RouteAPI` | Ne | Gamybinė aplinka |

Abiejų paketų API vienodas; OpenAPI kodas ir jo priklausomybės (`Microsoft.AspNetCore.OpenApi` dokumentams, `Swashbuckle.AspNetCore.SwaggerUI` sąsajai) yra tik `Vmvt.RouteAPI.Swagger` pakete.

### 🛠️ Instrukcija (*.csproj)

Testinėje aplinkoje (`Debug`) naudojamas paketas su Swagger, gamybinėje (`Release`) – be jo:

```xml
<ItemGroup Condition="'$(Configuration)'=='Debug'">
	<PackageReference Include="Vmvt.RouteAPI.Swagger" Version="0.2.1" />
</ItemGroup>
<ItemGroup Condition="'$(Configuration)'=='Release'">
	<PackageReference Include="Vmvt.RouteAPI" Version="0.2.1" />
</ItemGroup>
```

Papildomai galima pridėti `Local` konfigūraciją, naudojančią VMVT-LT/NuGet.NET kodą tiesiogiai (kelias nurodomas santykinai nuo jūsų projekto):

```xml
<ItemGroup Condition="'$(Configuration)'=='Local'">
	<ProjectReference Include="..\..\..\NuGet.NET\RouteAPI\Library\RouteAPI.csproj" />
</ItemGroup>
```

Pavyzdys: [RouteAPI/Example](https://github.com/VMVT-LT/NuGet.NET/tree/main/RouteAPI/Example).

## 🚀 Naudojimas

```csharp
using Vmvt.RouteAPI;

var api = new RouteApi(UserRoutes.Route()) {
	AllowCors = ["https://app.example.lt"],
	ErrorHandler = async (ctx, err) => await ctx.Response.E500()
};

var app = api.Build(builder => {
	// builder.Services ir builder.Configuration nustatymai
});
app.Run();

public static class UserRoutes {
	public static RouteDefinition Route() => new("Vartotojai") {
		Tag = "users",
		Version = "v1",
		Description = "Vartotojų API",
		Routes = [
			new RouteGroup("Vartotojai")
				.Map(new("/api/users", GetUsers) {
					Summary = "Vartotojų sąrašas",
					Response = typeof(List<string>)
				})
				.Map(new("/api/user", GetUser) {
					Summary = "Vartotojas pagal id",
					Params = [new("id") { Type = RouteParamType.Integer, Required = true }],
					Errors = [400]
				})
		]
	};

	static List<string> GetUsers() => ["Jonas", "Ona"];

	static async Task GetUser(HttpContext ctx) {
		var id = ctx.ParamInt("id");
		if (id <= 0) { await ctx.Response.E400("Nenurodytas id"); return; }
		await ctx.Response.WriteAsJsonAsync(new { id, name = "Jonas" });
	}
}
```

### Route savybės

| Savybė | Paskirtis |
|---|---|
| `Path`, `Handler`, `Method` | Kelias, apdorojimo funkcija ir HTTP metodas (numatytasis `Method.Get`) |
| `Summary`, `Description`, `Code` | Swagger aprašymas ir `operationId` |
| `Response`, `Status` | Atsako tipas ir statusas (numatyta `200`) |
| `Errors` | Klaidų kodai, aprašomi `ErrorResponse` schema |
| `Params` | Parametrų aprašymas (`RouteParam`: `Type`, `Location`, `Required`, `Default`, `Format`) |
| `Deprecated`, `ByteStream` | Pažymėti pasenusiu; priimti `application/octet-stream` turinį |
| `Before`, `After` | `Func<HttpContext, Task<bool>>` prieš ir po apdorojimo. `Before` grąžinus `false`, apdorojimas nevykdomas – atsakymą turi suformuoti pati `Before` funkcija |
| `Filter` | Endpoint filtras (`AddEndpointFilter`), pvz. teisėms tikrinti |

`Summary`, `Description`, `Code`, `Response`, `Status`, `Errors`, `Params`, `Deprecated` ir `ByteStream` naudojami tik Swagger dokumentacijai (`Vmvt.RouteAPI.Swagger` pakete). Parametrų reikšmės skaitomos apdorojimo funkcijoje, pvz. `ctx.ParamInt("id")`.

`Params` dokumente:

- kelio parametras (`RouteParamLoc.Path`) visada privalomas;
- `Default` rašoma parametro tipu (`"1"` → `1`); tipui netinkanti reikšmė lieka tekstu;
- `RouteParamType.Array` elementai aprašomi kaip tekstas;
- jei apdorojimo funkcija pati turi parametrą tuo pačiu vardu (raidžių dydis nesvarbus) ir vieta, `Params` aprašymas jį pakeičia, o ne dubliuoja. Iš funkcijos parametro paveldimas vardo užrašymas, XML komentaro aprašymas (jei `Description` nenurodytas) ir privalomumas.

### Maršrutai iš modulių

```csharp
var api = new RouteApi();                    // vardų sritis "Vmvt.RouteAPI.Modules"
// var api = new RouteApi("Imone.Moduliai"); // arba kita vardų sritis
```

Programos kataloge įkeliami `{vardų sritis}.*.dll` failai. Maršrutai surenkami iš viešų klasių, turinčių `public static RouteDefinition Route()` metodą; ir rinkinio (*assembly*) pavadinimas, ir klasės vardų sritis turi prasidėti nurodyta vardų sritimi. Apibrėžtys su ta pačia `Tag` ir `Version` sujungiamos į vieną Swagger dokumentą.

### Swagger

`Vmvt.RouteAPI.Swagger` pakete dokumentus generuoja `Microsoft.AspNetCore.OpenApi` (OpenAPI 3.1), o Swagger UI pasiekiamas adresu `/swagger`. Kiekviena `RouteDefinition` yra atskiras dokumentas `/swagger/{Tag}_{Version}/swagger.json`. XML komentarai (`summary`, `remarks`, `param`, `response`, `example`) įtraukiami iš visų programos katalogo `*.xml` failų, todėl projekte įjunkite `<GenerateDocumentationFile>true</GenerateDocumentationFile>`.

Maršrutų apibrėžtys turi būti sąraše prieš kviečiant `Build()` (arba `AddSwagger`, jei jis kviečiamas tiesiogiai): vėliau pridėtoms apibrėžtims dokumentas nesukuriamas.

## Klaidos ir atsakymai

Klaidos atsakymas – `ErrorResponse`:

```json
{ "code": 404, "status": "Not Found", "message": "Resursas kurio ieškote neegzistuoja", "ref": "3f2b8c1e-...", "details": ["..."] }
```

```csharp
await ctx.Response.E400("Neteisingi duomenys", "Laukas 'id' privalomas"); // žinutė + details
await ctx.Response.E401();
await ctx.Response.E403();
await ctx.Response.E404();
await ctx.Response.E500();
await ctx.Response.Error(409, "Įrašas jau egzistuoja");
await ctx.Response.Ok("Išsaugota"); // DefaultResponse su kodu 200
```

`RouteApi` nustatymai:

- `ErrorHandler` – neapdorotos išimtys. Numatytasis atsakymas yra tekstas `Error...`, todėl rekomenduojama `async (ctx, err) => await ctx.Response.E500()`.
- `StatusHandler(ctx, klaida)` – kviečiamas kiekvienam ne 2xx atsakymui (3xx – tik jei užregistruota klaida), pvz. žurnalui. Kai jis nurodytas, JSON užklausoms (`Content-Type` ar `Accept`), kurių atsakymas dar neprasidėjo, automatiškai įrašomas `ErrorResponse`.
- `AllowCors` – leidžiami šaltiniai (su `AllowCredentials`, visomis antraštėmis ir metodais).
- `JsonOpts` – savi JSON nustatymai vietoje numatytųjų.

Numatytieji JSON nustatymai: *camelCase*, `null` laukai praleidžiami, raidžių dydis nesvarbus, `enum` – tekstu, `DateTime` – `yyyy-MM-ddTHH:mm:ssZ` (rašant laikas į UTC nekonvertuojamas, todėl naudokite UTC reikšmes), `DateOnly` – `yyyy-MM-dd`, `(int, string)` – `[kodas, "tekstas"]`.

`DateTime` skaitymas: laikas su zona (`Z` arba poslinkiu, pvz. `+02:00`) paverčiamas UTC (`DateTimeKind.Utc`), be zonos lieka toks, koks nurodytas (`DateTimeKind.Unspecified`). Neteisinga `DateTime` ar `DateOnly` reikšmė, taip pat tuščias tekstas, yra JSON klaida (`JsonException`), kaip ir kitas neteisingas JSON. `DateOnly` reikšmėje laikas be zonos atmetamas (`2026-12-22T10:00:00` → `2026-12-22`), o laikas su zona (`Z` arba poslinkiu) yra klaida.

## Konfigūracija

`appsettings.json`:

```json
{
  "NetForwarders": [ "10.0.0.0/8" ]
}
```

`NetForwarders` – tinklai (*reverse proxy*), iš kurių priimamos `X-Forwarded-For` ir `X-Forwarded-Proto` antraštės.

`Build()` kviečia `WebApplication.CreateBuilder()` be komandinės eilutės argumentų: adresus ir kitus nustatymus nurodykite `appsettings.json` arba aplinkos kintamaisiais (pvz. `ASPNETCORE_URLS`). Kestrel `Server` antraštė nesiunčiama.

## Pagalbiniai metodai

- Užklausos parametrai (`HttpContext`): `ParamInt`, `ParamIntN`, `ParamLong(N)`, `ParamDate(N)`, `ParamString(N)`, `ParamTrue` (`?flag`, `?flag=1`, `?flag=true`), `ParamNull`.
- `FillParams<T>()` – užpildo `T` savybes (`int`, `long`, `DateOnly`, `bool`, `string`) iš užklausos parametrų.
- `GetIP()`, `IsJson()`, `GetError()`.
- Tekstas: `RemoveAccents()`, `RemoveNonAlphanumeric()`, `RemWords()`.
