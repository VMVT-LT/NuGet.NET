# Vmvt.Npgsql

Pagalbinė PostgreSQL biblioteka .NET 10 programoms, paremta [Npgsql](https://www.npgsql.org/): užklausos su parametrais, rezultatų susiejimas su objektais, puslapiavimas su paieška, greitas duomenų įkėlimas (`COPY`) ir programos nustatymai iš DB lentelės.

## 🚀 Diegimas

```bash
dotnet add package Vmvt.Npgsql
```

Pavyzdys: [Npgsql/Example](https://github.com/VMVT-LT/NuGet.NET/tree/main/Npgsql/Example).

## Prisijungimas

```csharp
using Vmvt.Npgsql;

// Numatytasis prisijungimas: naudojamas, kai DB nenurodomas
DB.Default = new("Host=localhost;Database=db;Username=user;Password=pass") { Debug = true };

// Papildomas prisijungimas su NpgsqlDataSourceBuilder nustatymais
var archive = new DB("Host=archive;Database=db;Username=user;Password=pass", bld => bld.EnableParameterLogging());
```

`DB` sukuria `NpgsqlDataSource` (prisijungimų telkinį), todėl kurkite jį vieną kartą programos pradžioje ir naudokite pakartotinai. `DB.Default` pradžioje rodo į `localhost` – priskirkite jį prieš pirmą užklausą.

| Savybė | Numatyta | Paskirtis |
|---|---|---|
| `Timeout` | `30` | Užklausos laiko limitas sekundėmis |
| `Debug` | `false` | Spausdinti užklausas ir parametrų reikšmes konsolėje (tik kūrimo aplinkai) |
| `CountReset` | `5000` | Kiek sekundžių talpinamas puslapiavimo įrašų skaičius (`Total`) |
| `CountCacheSize` | `5000` | Kiek skirtingų užklausų įrašų skaičių talpinama |

## Užklausos

```csharp
// Vykdyti; grąžina paveiktų įrašų skaičių
await DB.Exec("UPDATE example.table SET name=@name WHERE id=@id", ("@id", 1), ("@name", "Vardas"));

// Viena reikšmė: pirmo įrašo pirmas laukas (nėra įrašo ar NULL – default)
var total = await DB.ExecScalar<long>("SELECT count(*) FROM example.table");

// Objektas ir sąrašas
using var rd1 = DB.Default.Read("SELECT * FROM example.table WHERE id=@id", "@id", 1);
var item = await rd1.GetObject<Item>();

using var rd2 = DB.Default.Read("SELECT * FROM example.table WHERE grp=@grp", "@grp", "A");
var items = await rd2.GetList<Item>();
```

- `DB.Exec` ir `DB.ExecScalar` naudoja `DB.Default`; kitam prisijungimui – `db.Execute`, `db.ExecuteScalar<T>`, `db.Read`.
- `ExecScalar<T>` / `GetScalar<T>` tipas turi tiksliai atitikti DB grąžinamą tipą: `count(*)` – `long`, `integer` – `int`, `numeric` – `decimal`.
- Parametrai perduodami `(pavadinimas, reikšmė)` poromis, `Dictionary<string, object?>` arba viena pora `pavadinimas, reikšmė`. `null` siunčiamas kaip `NULL`, aibės (`HashSet<T>` ir kt.) – kaip masyvas (pvz. `id = ANY(@ids)`).

```csharp
using var rd3 = DB.Default.Read("INSERT INTO example.docs (id, data) VALUES (@id, @data)", "@id", 1);
rd3.AddJsonb("@data", new { title = "Pavadinimas" }); // jsonb parametras
await rd3.Execute();
```

### Objektų susiejimas

Stulpeliai susiejami su savybėmis pagal pavadinimą (raidžių dydis nesvarbus); kitokiam pavadinimui naudokite `[DbField("stulpelis")]`. `NULL` reikšmės praleidžiamos – savybė lieka numatytoji. PostgreSQL masyvai skaitomi į `List<T>` arba `T[]`, `jsonb` – į klasę per `System.Text.Json` (`DBConfig.JsonOpts`).

```csharp
public class Item {
	public int Id { get; set; }
	public string? Name { get; set; }
	[DbField("grp")] public string? Group { get; set; }
	[DbField("tags")] public List<string>? Tags { get; set; } // text[]
	[DbField("data")] public ItemData? Data { get; set; }     // jsonb
}
```

Skaitymas tiesiogiai iš `NpgsqlDataReader`:

```csharp
using var rd4 = DB.Default.Read("SELECT id, name FROM example.table");
await using var rdr = await rd4.GetReader();
while (await rdr.ReadAsync()) {
	var id = rdr.GetInt32(0);
	var name = rdr.GetStringN(1); // NULL → null
}
```

`NpgsqlDataReader` plėtiniai: `GetStringN`, `GetIntN`, `GetLongN`, `GetDecimalN`, `GetDateTimeN`, `GetDateOnly(N)`, `GetBool`, `GetRow`, `GetObject<T>`, `GetFieldId`.

## Puslapiavimas

```csharp
var pg = DB.Default.Paging<Item>("example.table");
pg.Fields = ["id", "name", "grp", "search"]; // leidžiami stulpeliai (rikiavimui ir filtrams)
pg.Select = ["id", "name", "grp"];           // grąžinami stulpeliai
pg.Sort = "id";
pg.Page = 1;
pg.Limit = 20;
pg.Search = "jonas";

DBPagingResponse<Item> res = await pg.Execute(); // { items, total, page, data }
```

- `Sort` turi būti `Fields` sąraše (raidžių dydis svarbus). Numatytoji reikšmė yra `"ID"`, todėl `Sort` beveik visada reikia nurodyti.
- `Where` – to paties tipo `T` objektas: kiekviena ne-`null` savybė tampa sąlyga `"stulpelis"=@stulpelis` (`int?` reikšmė `-1` – `IS NULL`), o jos stulpelis turi būti `Fields` sąraše. Ne-nullable savybės (pvz. `int Id`) sąlyga tampa visada, todėl filtruojamoms savybėms naudokite nullable tipus. Papildoma SQL sąlyga – `WhereAdd`, jos parametrai – `Params`.
- `Search` reikalauja `search` stulpelio (tekstas mažosiomis raidėmis, pvz. sugeneruotas stulpelis) ir `pg_trgm` plėtinio: kiekvienas žodis ieškomas su `LIKE`, rezultatai rikiuojami pagal `similarity()`. `StartsWith = true` – ieškoma nuo teksto pradžios, be `similarity()`.
- `Total` (bendras įrašų skaičius) talpinamas `DB.CountReset` sekundžių. Nustačius `Total = false`, skaičius neskaičiuojamas.
- `JsonField` – visas įrašas imamas iš vieno `jsonb` stulpelio.
- `DBPagingFilter<T>` – užklausos modelis API parametrams (`Top`, `Page`, `Order`, `Search`, `Desc`, `Filter`).

Rezultatą galima rašyti tiesiai į atsako srautą, nekuriant objektų sąrašo:

```csharp
ctx.Response.ContentType = "application/json";
await pg.WriteJson(ctx.Response.Body);         // { page, total, data: [...], items }
// await pg.WriteJsonArray(ctx.Response.Body); // { page, total, fields: [...], data: [[...]], items }
// await pg.WriteCSV(ctx.Response.Body);       // CSV su antrašte (COPY)
```

## Duomenų įkėlimas (COPY)

```csharp
using var imp = DB.Default.Import("example.table", ["id", "grp", "name"]);
imp.Truncate = true; // prieš įkeliant išvalyti lentelę
await imp.Insert(new object?[] { 1, "A", "Pirmas" });
await imp.Insert(new Dictionary<string, object?> { ["id"] = 2, ["grp"] = "A", ["name"] = "Antras" });
await imp.Complete(); // be Complete() įkėlimas atšaukiamas
```

- Stulpelių tipai nustatomi iš lentelės, reikšmės turi juos atitikti (pvz. `bigint` – `long`).
- `TRUNCATE` vykdomas atskirai, ne vienoje transakcijoje su įkėlimu: nepavykus įkėlimui, lentelė lieka išvalyta.

## Nustatymai iš DB

```csharp
public class Settings {
	public SmtpSettings? Smtp { get; set; }
}
public class SmtpSettings {
	public string? Host { get; set; }
	public int Port { get; set; }
}
```

```csharp
var settings = new AppConfig<Settings>(new DBConfig {
	Table = "app.config", Group = "grp", Key = "key", Values = ["val_text", "val_json"], Reload = 300
});
var cfg = await settings.Reload(); // talpinama Reload sekundžių; Reload(true) – atnaujinti iškart
var host = cfg.Smtp?.Host;
```

Lentelės eilutė (`grp`, `key`) susiejama su savybe `Settings.{grp}.{key}` (pvz. `Smtp` / `Port`); imama pirmoji ne-`NULL` reikšmė iš `Values` stulpelių. Tekstinė reikšmė ne-`string` savybei skaitoma kaip JSON (pvz. `"25"` → `int`). `Group` ir `Key` stulpeliai turi būti tekstiniai. `settings.Data` grąžina tą patį sinchroniškai.
