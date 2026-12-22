# Vmvt.EntraLogin

Microsoft Entra ID prisijungimas ASP.NET Core Minimal API programoms (.NET 10) su atsarginiu vietinio AD (LDAP) prisijungimu. Biblioteka pati valdo prisijungimo eigą ir vartotojų sesijas.

- Entra ID: OAuth2 *authorization code* srautas su PKCE, `nonce`, CSRF slapuku ir ID rakto (`aud`, `exp`, `iss`, `tid`) patikrinimu.
- Vartotojo duomenys, vadovas ir grupės gaunami iš MS Graph; grupės susiejamos su rolėmis (`GroupList`).
- LDAP: pagrindinis (`ForceLdap`) arba atsarginis prisijungimas, kai Entra ID nepasiekiamas.
- Sesijos laikomos programos atmintyje, slapuke saugomas tik atsitiktinis sesijos raktas.
- Pakartotinių bandymų iš to paties IP ribojimas, vartotojo nuotrauka iš MS Graph.

## 🚀 Diegimas

```bash
dotnet add package Vmvt.EntraLogin
```

Veikiantis pavyzdys: [EntraLogin/Example](https://github.com/VMVT-LT/NuGet.NET/tree/main/EntraLogin/Example).

## Entra ID programos registracija

1. *App registrations* sukurkite programą ir jai sukurkite *Client secret*.
2. *Authentication* → *Web* platformai pridėkite nukreipimo adresą `Endpoints.Host` + `Endpoints.Callback`, pvz. `https://app.example.lt/auth/login`.
3. *API permissions* suteikite MS Graph teises pagal `Auth.Scope` (numatyta `User.Read User.Read.All`; `User.Read.All` reikia administratoriaus sutikimo).

## Konfigūracija

`appsettings.json`:

```json
{
  "Config": {
    "Auth": {
      "Tenant": "00000000-0000-0000-0000-000000000000",
      "ClientId": "00000000-0000-0000-0000-000000000000",
      "ClientSecret": "<client secret>"
    },
    "Endpoints": {
      "Host": "https://app.example.lt",
      "Callback": "/auth/login",
      "Return": "/",
      "Error": "/auth/error/"
    },
    "Ldap": {
      "AllowLdap": true,
      "Host": "dc.example.lt",
      "Port": 636,
      "BaseDN": "OU=Users,DC=example,DC=lt"
    },
    "GroupList": [
      { "ID": "00000000-0000-0000-0000-000000000001", "AD": "App-Admins", "Name": "Administratoriai", "Roles": [ "admin" ] }
    ]
  }
}
```

`ClientSecret` nelaikykite repozitorijoje: naudokite *user secrets* arba aplinkos kintamąjį `Config__Auth__ClientSecret`.

Pagrindiniai nustatymai (visi aprašyti `EntraCfg` klasėje):

| Nustatymas | Numatyta | Paskirtis |
|---|---|---|
| `Auth.Tenant` | – | Tenant GUID. Su `common` / `organizations` būtina nurodyti `Auth.AllowedTenants` arba `Auth.AllowAnyTenant: true` |
| `Auth.Scope` | `User.Read User.Read.All` | MS Graph teisės (`openid` pridedamas automatiškai) |
| `Auth.Timeout` | `300` | Kiek sekundžių laukiama prisijungimo atsakymo |
| `Endpoints.Host` | `http://localhost:5502` | Programos adresas; kartu su `Callback` sudaro nukreipimo adresą |
| `Endpoints.Callback` | `/auth/login` | Kelias, į kurį Entra ID ir LDAP forma siunčia atsakymą (POST) |
| `Endpoints.Return` | `/` | Kur nukreipti po prisijungimo, kai `r` nenurodytas |
| `Endpoints.Error` | `/klaida?err=` | Klaidos puslapis; prie adreso prirašomas klaidos `Ref` (GUID) |
| `Endpoints.PostLogout` | `/auth/login?p=select` | Kur nukreipti po atsijungimo |
| `Endpoints.Base` | `/` | Slapukų kelias (`Path`) |
| `Endpoints.AllowLocalhost` | `false` | Leisti grįžimo adresą `r` į `localhost` (pvz. UI kūrimui su testiniu API) |
| `Session.Expire` | `1800` | Sesijos trukmė sekundėmis |
| `Session.Extend` | `300` | Po kiek sekundžių sesija pratęsiama, išduodant naują raktą |
| `Session.Keep` | `86400` | Slapuko galiojimas sekundėmis; kol slapukas yra, Entra ID neprašo iš naujo pasirinkti paskyros |
| `Session.StrictUA` / `StrictIP` | `true` / `false` | Nutraukti sesiją, jei pasikeitė naršyklė / IP adresas |
| `Session.SameSite` | `Strict` | Sesijos slapuko `SameSite`; `None`, jei API kviečiamas iš kitos svetainės |
| `Lock.Report` | `10` | Prisijungimo užklausų (GET ir POST) iš vieno IP skaičius; viršijus – klaida 261, kol `Lock.CleanDelay` (300 s) nebus naujų bandymų |
| `Graph.PhotoSize` | `P96` | Nuotraukos dydis; `None` – nuotrauka negaunama, MS Graph raktas nesaugomas |
| `GroupList` | – | Grupių susiejimas su rolėmis. Nenurodžius į `Groups` įrašomos visos vartotojo grupės, o rolės nepriskiriamos |
| `Debug` | `false` | Kai `ErrorHandler` nenurodytas, konsolėje spausdinamos ir klaidos detalės |

## Naudojimas

```csharp
using Vmvt.EntraLogin;
using Vmvt.EntraLogin.Models;

var builder = WebApplication.CreateBuilder(args);

var cfg = builder.Configuration.GetSection("Config").Get<EntraCfg>() ?? new();
builder.Services.AddEntraService(cfg); // EntraAuth registruojamas kaip singleton

var app = builder.Build();

// Prisijungimo pradžia: r – grįžimo kelias, p – login / select / consent / ldap
app.MapGet("/auth/login", (HttpContext ctx, EntraAuth entra, string? r = null, string? p = null) => entra.Init(ctx, r, p));
// Entra ID ir LDAP formos atsakymas (kelias turi sutapti su Endpoints.Callback)
app.MapPost("/auth/login", (HttpContext ctx, EntraAuth entra, CancellationToken ct) => entra.Auth(ctx, ct));
// Atsijungimas
app.MapGet("/auth/logout", (HttpContext ctx, EntraAuth entra, string? r = null) => entra.Logout(ctx, r));
// Klaidos informacija pagal Ref (Endpoints.Error = "/auth/error/")
app.MapGet("/auth/error/{guid}", (EntraAuth entra, Guid guid) => entra.GetError(guid)?.ToError());

app.Run();
```

Grįžimo adresas `r` priimamas tik kaip vietinis kelias (pvz. `/admin`), kitu atveju naudojamas `Endpoints.Return`. Su `Endpoints.AllowLocalhost: true` priimamas ir pilnas `http`/`https` adresas į `localhost`, `127.0.0.1` ar `[::1]` (bet kuris prievadas, pvz. `http://localhost:5173/gvts`); kad kitos svetainės užklausose būtų siunčiamas ir sesijos slapukas, reikia `Session.SameSite: "None"`. `GetError` klaidą grąžina vieną kartą; klaidos saugomos `Session.CleanErrors` (600) sekundžių.

### Prieigos tikrinimas

```csharp
// Tik prisijungusiems
app.MapGet("/api/members", (HttpContext ctx) => ctx.GetUser()?.Login)
	.AddEndpointFilter(EntraAuth.RequireLogin);

// Tik turintiems rolę (401 – neprisijungęs, 403 – neturi rolės)
app.MapGet("/api/admin", () => "Paslaptis")
	.AddEndpointFilter(EntraAuth.RequireRole("admin"));

// Sesija kaip parametras: null, jei vartotojas neprisijungęs
app.MapGet("/api/user", (UserSession? usr) => usr is null ? Results.Unauthorized() : Results.Ok(usr));

// Tikrinimas kode
app.MapGet("/api/me", (HttpContext ctx, EntraAuth entra) =>
	entra.GetAuth(ctx, out var usr) ? Results.Ok(usr.User) : Results.Unauthorized());
```

`UserSession` parametras neprisijungus nustato atsako statusą 401. Endpoint'as, skirtas ir anoniminiams vartotojams, turi grąžinti statusą aiškiai (pvz. `Results.Ok(...)`). Ne-nullable `UserSession` naudokite tik su `RequireLogin` / `RequireRole` filtru: neprisijungus jis gauna tuščią sesiją.

`UserSession` turinys: `Login`, `User` (vardas, pavardė, el. paštas, pareigos, padalinys ir kt.), `Manager`, `Roles`, `Groups`, `Session` (galiojimas, `Provider`: `EntraID` / `LDAP` / `Restore`) ir `Data` – programos duomenys (pvz. priskiriami `SessionHandler` metu), gaunami per `GetData<T>()`.

### Įvykių apdorojimas

Priskirkite prieš `AddEntraService`:

```csharp
// Sesijų įvykiai: Login, Extend, Expire, Logout, Remove
cfg.SessionHandler = (type, sess) => { Console.WriteLine($"{type}: {sess.Login}"); return Task.CompletedTask; };
// Sesijos, kurios nėra atmintyje (pvz. po programos perkrovimo), paieška pagal SSID
cfg.RestoreHandler = ssid => Task.FromResult<UserSession?>(null);
// Prisijungimo klaidos
cfg.ErrorHandler = err => { Console.WriteLine($"{err.Code} {err.Source}: {err.Message} ({err.Ref})"); return Task.CompletedTask; };
```

- Šios funkcijos vykdomos sinchroniškai užklausos metu, todėl turi būti greitos. `SessionHandler` klaida prisijungiant nutraukia prisijungimą (klaida 266).
- Pratęsiant sesiją išduodamas naujas `SSID`: `SessionHandler` gauna `Extend` su nauja sesija, o po kelių sekundžių – `Remove` su senąja. Sesijas DB saugokite pagal `SSID`.
- `RestoreHandler` grąžintoje sesijoje turi būti `Session.UserAgent` (ir `Session.UserIP`, kai `StrictIP`), kitaip sesija bus nutraukta.

### LDAP

- `Ldap.AllowLdap: true` – LDAP prisijungimas atidaromas adresu `/auth/login?p=ldap`. Entra ID grąžinus `server_error`, `temporarily_unavailable` ar `method_not_allowed`, vartotojas į LDAP formą nukreipiamas automatiškai.
- `Ldap.ForceLdap: true` – visada naudojamas tik LDAP.
- Numatytoji forma siunčia `user`, `pass` ir `state` POST užklausa į `Endpoints.LdapPost`; jei jis nenurodytas – į tą patį kelią, kuriuo forma atidaryta (`/auth/login`). Savą formą nurodykite `Endpoints.LdapForm`: į ją nukreipiama su `?state=...` parametru.
- Vartotojas jungiasi `userPrincipalName` (el. pašto formatu). `Port: 636` – LDAPS; kitais prievadais slaptažodis siunčiamas nešifruotas.
- `GroupList[].AD` – AD grupės CN; nenurodžius lyginama su `Name`.

### Vartotojo nuotrauka

```csharp
app.MapGet("/api/user/photo", async (HttpContext ctx, EntraAuth entra, CancellationToken ct) =>
	await entra.GetPhoto(ctx, null, ct) is { } photo ? Results.File(photo.Data, photo.ContentType) : Results.NotFound());
```

Nuotrauka gaunama tik Entra ID sesijoms, kol galioja prisijungimo metu gautas MS Graph prieigos raktas (paprastai apie valandą). Kitu atveju grąžinama `null`.

## Pastabos

- Slapukai žymimi `Secure`, todėl programa turi veikti per HTTPS (naršyklės išimtis – `localhost`).
- Sesijos laikomos vieno proceso atmintyje. Kelioms programos kopijoms ar išsaugojimui po perkrovimo naudokite `SessionHandler` ir `RestoreHandler`.
- Už *reverse proxy* įjunkite `UseForwardedHeaders`. IP adresas naudojamas `Lock`, `StrictIP` ir prisijungimo patikrai; be jo visi vartotojai turės proxy IP, ir `Lock` ims blokuoti prisijungimus.

## Klaidų kodai

`EntraException.Code` (perduodama `ErrorHandler`, grąžinama `GetError`):

| Kodai | Sritis |
|---|---|
| 221–223 | Prisijungimo pradžia (`Init`) |
| 231–240 | Prisijungimo atsakymas (`Auth`): užklausa nerasta ar pasibaigusi, pasikeitęs IP, CSRF |
| 241–250 | Prieigos ir ID raktas (OAuth2 / OIDC) |
| 251–260 | MS Graph |
| 261–262 | Pakartotiniai bandymai iš to paties IP |
| 263–267 | Sesija (263 – sesija nutraukta pasikeitus IP ar naršyklei) |
| 271–274 | Prisijungimo formos duomenys |
| 281–289 | LDAP |
