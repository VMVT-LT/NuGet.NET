using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vmvt.EntraLogin.Models;

namespace Vmvt.EntraLogin;

/// <summary>EntraID autorizacijos modelis</summary>
public class EntraAuth {
	/// <summary>EntraID prisijungimo konfigūracija</summary>
	public EntraCfg Config { get; }
	private HttpClient HClient { get; set; }
	//	private JsonSerializerOptions JsonConv { get; set; } = new();

	private LdapAuth? _ldap;
	private LdapAuth Ldap => _ldap ??= new(Config.Ldap);

	private ConcurrentDictionary<Guid, EntraException> Errors { get; set; } = [];

	/// <summary>Gauti klaidos pranešimą</summary>
	/// <param name="_ref">Klaidos sąsajos numeris</param>
	/// <param name="rem">pašalinti klaidą</param>
	/// <returns></returns>
	public EntraException? GetError(Guid _ref, bool rem = true) {
		CleanErrors(Errors.Count >= MaxPendingEntries);
		var found = rem ? Errors.TryRemove(_ref, out var err) : Errors.TryGetValue(_ref, out err);
		return found ? err : null;
	}


	private ConcurrentDictionary<string, AuthLock> LockList { get; set; } = new();
	private ConcurrentDictionary<Guid, AuthRequest> AuthList { get; set; } = new();
	private ConcurrentDictionary<string, AuthRequest> LdapList { get; set; } = new();
	private DateTime NextSessionClean { get; set; } = DateTime.UtcNow;
	private ConcurrentDictionary<string, UserSession> SessionList { get; set; } = new();

	private string GraphUser => $"https://{Config.Graph.Host}/{Config.Graph.Version}/{Config.Graph.GetUser}";
	private string GraphGroups => $"https://{Config.Graph.Host}/{Config.Graph.Version}/{Config.Graph.GetGroups}";
	private string GraphPhoto(PhotoSize size) => $"https://{Config.Graph.Host}/{Config.Graph.Version}/{Config.Graph.GetPhoto.Replace("{size}", $"{(int)size}x{(int)size}")}";
	private string AuthCallback => $"{Config.Endpoints.Host}{Config.Endpoints.Callback}";
	private string AuthToken => $"https://{Config.Auth.Host}/{Uri.EscapeDataString(Config.Auth.Tenant)}{Config.Auth.UrlToken}";
	private string AuthCsrfCookieName => $"{Config.Session.CookieName}_AUTH";

	private string GetEffectiveScope() {
		var scopes = (Config.Auth.Scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (scopes.Length == 0) return "openid";
		return scopes.Contains("openid", StringComparer.OrdinalIgnoreCase)
			? string.Join(' ', scopes)
			: $"openid {string.Join(' ', scopes)}";
	}

	/// <summary>EntraID Autorizacijos sukūrimas</summary>
	/// <param name="cfg">Konfigūracijos objektas</param>
	public EntraAuth(EntraCfg cfg) {
		Config = cfg;
		HClient = new() { Timeout = new TimeSpan(0, 0, 30) };
		//		JsonConv.Converters.Add(new FirstConverter());
	}


	/// <summary>Pagrindinis vartotojo prisijungimo iniciavimas</summary>
	/// <param name="ctx"></param>
	/// <param name="ret">Atgalinio nukreipimo adresas</param>
	/// <param name="prompt">"Prompt" prisijungimo reikalavimas "login\\select\\consent\\ldap"</param>
	public void Init(HttpContext ctx, string? ret = null, string? prompt = null) => Init(ctx, ret, prompt?.ToPrompt());

	/// <summary>Pagrindinis vartotojo prisijungimo iniciavimas</summary><param name="ctx"></param>
	public void Init(HttpContext ctx) => Init(ctx, null, (AuthPrompt?)null);

	/// <summary>Pagrindinis vartotojo prisijungimo iniciavimas</summary><param name="ctx"></param><param name="ret">Atgalinio nukreipimo adresas</param>
	public void Init(HttpContext ctx, string? ret) => Init(ctx, ret, (AuthPrompt?)null);

	/// <summary>Pagrindinis vartotojo prisijungimo iniciavimas</summary>
	/// <param name="ctx"></param>
	/// <param name="ret">Atgalinio nukreipimo adresas</param>
	/// <param name="prompt">"Prompt" prisijungimo reikalavimas</param>
	public void Init(HttpContext ctx, string? ret = null, AuthPrompt? prompt = null) {
		try {
			if (Config.Ldap.ForceLdap || (prompt == AuthPrompt.Ldap && Config.Ldap.AllowLdap))
				InitLdap(ctx, ret).GetAwaiter().GetResult();
			else
				InitEntra(ctx, ret, prompt);
		}
		catch (EntraException ex) { HandleError(ctx, ex); }
		catch (Exception ex) {
			HandleError(ctx, new EntraException(221, "Init", "Prisijungimo iniciavimo klaida", ex) { Fallback = true });
		}
	}


	/// <summary>Inicijuoti Ldap prisijungimą</summary>
	/// <param name="ctx"></param>
	/// <param name="ret"></param>
	private async Task InitLdap(HttpContext ctx, string? ret) {
		try {
			Logout(ctx);
			var auth = new AuthRequest() {
				IP = LockIP(ctx),
				Return = ValidReturn(ret),
				Timeout = DateTime.UtcNow.AddSeconds(Config.Auth.Timeout),
				CsrfToken = Extensions.RandomStr(32)
			};
			LdapList[auth.State] = auth;
			CleanLdap();
			SetAuthCsrfCookie(ctx, auth, SameSiteMode.Lax);
			if (string.IsNullOrEmpty(Config.Endpoints.LdapForm)) {
				ctx.Response.ContentType = "text/html";
				await ctx.Response.WriteAsync(LdapAuth.LoginForm.Replace("{state}", auth.State).Replace("{post}", Config.Endpoints.LdapPost));
			}
			else ctx.Response.Redirect(Config.Endpoints.LdapForm.AddQueryParam("state", auth.State));
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(222, "Init.Ldap", "Prisijungimo iniciavimo klaida", ex) { Fallback = true };
		}
	}


	/// <summary>Inicijuoti Entra prisijungimą</summary>
	/// <param name="ctx"></param>
	/// <param name="ret">Atgalinio nukreipimo adresas</param>
	/// <param name="prompt">"Prompt" prisijungimo reikalavimas "login\\select\\consent\\ldap"</param>
	private void InitEntra(HttpContext ctx, string? ret, AuthPrompt? prompt = null) {
		try {
			Logout(ctx);
			var pr = prompt ?? (ctx.Request.Cookies.ContainsKey(Config.Session.CookieName) ? null : AuthPrompt.Select);
			ctx.Response.Redirect(GetLoginUrl(ctx, ret, pr, LockIP(ctx)));
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(223, "Init.Entra", "Prisijungimo iniciavimo klaida", ex) { Fallback = true };
		}
	}

	private void HandleError(HttpContext ctx, EntraException err) {
		//TODO: Count fallback and move to "Ldap"
		CleanErrors(Errors.Count >= MaxPendingEntries);
		if (Errors.Count < MaxPendingEntries) Errors[err.Ref] = err;

		if (Config.ErrorHandler is not null) {
			try {
				if (ctx.GetAuth(out var usr)) err.Session = usr;
			}
			catch { /* Avoid double-faulting if StrictIP/StrictUA throws in GetAuth */ }
			Config.ErrorHandler(err).Wait();
		}
		else {
			string? serialized = null;
			if (Config.Debug && err.DataObject is not null) {
				var safeData = err.DataObject is Exception ex
					? new { ex.Message, ex.StackTrace, ex.Source }
					: err.DataObject;
				try { serialized = JsonSerializer.Serialize(safeData); } catch { serialized = null; }
			}
			Console.WriteLine($"Error: {err.Source} ({err.Code}) - {err.Message}{(serialized is not null ? "\n" + serialized : "")}");
		}
		ctx.Response.Redirect($"{Config.Endpoints.Error}{err.Ref}");
	}

	/// <summary>Sukurti EntraID prisijungimo nuorodą</summary>
	/// <param name="ctx"></param>
	/// <param name="ret">Peradresavimo po autorizacijos adresas</param>
	/// <param name="prompt">Prisijungimo kartojimas</param>
	/// <param name="ip">Kliento IP</param>
	/// <returns></returns>
	private string GetLoginUrl(HttpContext ctx, string? ret = null, AuthPrompt? prompt = null, string? ip = null) {
		var codeVerifier = ToBase64Url(RandomNumberGenerator.GetBytes(32));
		var codeChallenge = ToBase64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

		//Sukuriama nauja autorizacija
		var auth = new AuthRequest() {
			IP = ip,
			Timeout = DateTime.UtcNow.AddSeconds(Config.Auth.Timeout),
			Prompt = prompt?.IsRequested() ?? false,
			Return = ValidReturn(ret),
			CodeVerifier = codeVerifier,
			Nonce = Extensions.RandomStr(32),
			CsrfToken = Extensions.RandomStr(32)
		};
		//Senų prisijungimų išvalymas
		CleanAuth();
		//Pridedamas naujas prisijungimas
		AuthList[auth.ID] = auth;
		SetAuthCsrfCookie(ctx, auth, SameSiteMode.None);

		//Prisijungimo nuoroda
		return $"https://{Config.Auth.Host}/{Uri.EscapeDataString(Config.Auth.Tenant)}{Config.Auth.UrlAuth}?" +
			$"client_id={Uri.EscapeDataString(Config.Auth.ClientId)}" +
			$"&redirect_uri={Uri.EscapeDataString(AuthCallback)}" +
			$"&response_mode=form_post&response_type=code" +
			$"&scope={Uri.EscapeDataString(GetEffectiveScope())}" +
			$"&state={auth.ID}" +
			$"&nonce={Uri.EscapeDataString(auth.Nonce)}" +
			$"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
			$"&code_challenge_method=S256" +
			$"{prompt?.ToPrompt()}";
	}

	/// <summary>Autorizacijos procesas</summary>
	/// <param name="ctx">Vartotojo užklausa su formos parametrais</param>
	/// <param name="ct"></param>
	/// <returns></returns>
	/// <exception cref="EntraException"></exception>
	public async Task Auth(HttpContext ctx, CancellationToken ct = default) {
		try {
			try {
				var ip = LockIP(ctx);
				var form = (await ReadForm(ctx, ct)).GetAuthForm();
				AuthRequest? auth;

				if (form.Ldap) {
					if (!Config.Ldap.AllowLdap && !Config.Ldap.ForceLdap)
						throw new EntraException(231, "Entra.Auth", "Prisijungimo būdas negalimas", null);
					if (!LdapList.TryRemove(form.State!, out auth))
						throw new EntraException(232, "Entra.Auth", "Nerasta prisijungimo užklausa", null);
				}
				else {
					if (!AuthList.TryRemove(form.Request!.Value, out auth))
						throw new EntraException(233, "Entra.Auth", "Nerasta prisijungimo užklausa", null);
				}

				if (auth.Timeout < DateTime.UtcNow)
					throw new EntraException(234, "Entra.Auth", "Baigėsi užklausos prisijungimo laikas", null);
				if (ip != auth.IP)
					throw new EntraException(235, "Entra.Auth", "Pasikeitė vartotojo adresas", null);
				ValidateAuthCsrfCookie(ctx, auth, form.Ldap ? SameSiteMode.Lax : SameSiteMode.None);


				var ret = auth.Return;

				if (form.ErrCode is not null && Config.ErrorHandler is not null) {
					await Config.ErrorHandler(new EntraException(236, "Entra.Auth", "Vartotojo prisijungimo klaida", new { Error = form.ErrCode, Descr = form.ErrDescr }));
				}

				if (form.Redirect == AuthPrompt.Ldap) {
					await InitLdap(ctx, ret); return;
				}
				else if (form.Redirect is not null) {
					ret = GetLoginUrl(ctx, auth.Return, form.Redirect, ip);
				}
				else if (form.Ldap) {
					var usr = await Ldap.Login(form.User!, form.Pass!);
					if (string.IsNullOrWhiteSpace(usr.Login))
						throw new EntraException(237, "Entra.Auth", "Nerastas vartotojo prisijungimo vardas", null);
					AddCookie(ctx, usr.ToSession(Config));
				}
				else {
					UserSession? sess = null;
					try {
						var at = await GetLoginToken(form.Code!, auth.CodeVerifier, ct);
						ValidateIdToken(at.IdToken, auth);
						var usr = await GetUser(at.AT!, true, ct);
						if (string.IsNullOrWhiteSpace(usr.Login))
							throw new EntraException(238, "Entra.Auth", "Nerastas vartotojo prisijungimo vardas", null);
						sess = usr.ToSession(Config);
						sess.GraphToken = CreateGraphToken(at);
					}
					catch (Exception) {
						if (auth.Prompt) throw;
						//Pabandom persiloginti
						ret = GetLoginUrl(ctx, auth.Return, AuthPrompt.Select, ip);
					}
					// SessionHandler klaida nekartojama - iškart į klaidos puslapį
					if (sess is not null) AddCookie(ctx, sess);
				}
				ctx.Response.Redirect(ret);
			}
			catch (EntraException) { throw; }
			catch (Exception ex) {
				throw new EntraException(239, "Entra.Auth", "Neteisingai suformuotas atsakymas", ex);
			}
		}
		catch (EntraException ex) { HandleError(ctx, ex); }
	}

	/// <summary>Prisijungimo forma, ne didesnė nei Auth.MaxForm</summary>
	private async Task<IFormCollection> ReadForm(HttpContext ctx, CancellationToken ct) {
		var max = Config.Auth.MaxForm;
		if (max > 0) {
			if (ctx.Request.ContentLength > max) throw FormTooLarge();
			if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = max;
		}
		try { return await ctx.Request.ReadFormAsync(ct); }
		catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge) { throw FormTooLarge(); }
	}

	private static EntraException FormTooLarge() => new(274, "GetAuthForm", "Per didelė prisijungimo užklausa", null);

	/// <summary>Atsijungti nuo sistemos</summary>
	/// <param name="ctx"></param>
	/// <param name="r">Atsako adresas</param>
	public void Logout(HttpContext ctx, string? r = null) {
		Logout(ctx);
		ctx.Response.Redirect(ValidReturn(r, Config.Endpoints.PostLogout));
	}
	private void Logout(HttpContext ctx) {
		if (ctx.Request.Cookies.TryGetValue(Config.Session.CookieName, out var ssid)) {
			SessionList.TryRemove(ssid, out var sess);
			if (Config.SessionHandler is not null && sess is not null)
				Config.SessionHandler(SessionLogType.Logout, sess).Wait();
			ctx.Response.Cookies.Delete(Config.Session.CookieName);
		}
	}


	/// <summary>Gauti prieigos raktą</summary>
	/// <param name="code">Autorizacijos kodas</param>
	/// <param name="codeVerifier">PKCE kodo tikrinimo reikšmė</param>
	/// <param name="ct"></param>
	/// <returns></returns>
	private async Task<AccessToken> GetLoginToken(string code, string? codeVerifier, CancellationToken ct = default) {
		try {
			List<KeyValuePair<string, string>> formParams = [
				new("grant_type", "authorization_code"),
				new("scope", GetEffectiveScope()),
				new("redirect_uri", AuthCallback),
				new("client_id", Config.Auth.ClientId),
				new("client_secret", Config.Auth.ClientSecret),
				new("code", code),
			];
			if (!string.IsNullOrEmpty(codeVerifier))
				formParams.Add(new("code_verifier", codeVerifier));

			using var rsp = await HClient.PostAsync(AuthToken, new FormUrlEncodedContent(formParams), ct);
			var dt = await rsp.Content.ReadFromJsonAsync<AccessTokenResponse>(ct) ??
				throw new EntraException(241, "Entra.Token", "Prisijungimo klaida (OAuth2)") { Fallback = true };
			if (dt.Error is not null)
				throw new EntraException(242, "Entra.Token", "EntraID prisijungimo klaida", dt.Error);
			if (string.IsNullOrWhiteSpace(dt?.AT))
				throw new EntraException(243, "Entra.Token", "Nerastas prisijungimo raktas", dt);
			return dt;
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(244, "Entra.Token", "Prisijungimo klaida (OAuth2)", ex) { Fallback = true };
		}
	}

	private void SetAuthCsrfCookie(HttpContext ctx, AuthRequest auth, SameSiteMode sameSite) {
		if (string.IsNullOrEmpty(auth.CsrfToken)) return;
		ctx.Response.Cookies.Append(AuthCsrfCookieName, auth.CsrfToken, CreateAuthCsrfCookieOptions(sameSite, delete: false));
	}

	private void ValidateAuthCsrfCookie(HttpContext ctx, AuthRequest auth, SameSiteMode sameSite) {
		ctx.Request.Cookies.TryGetValue(AuthCsrfCookieName, out var cookieToken);
		ctx.Response.Cookies.Delete(AuthCsrfCookieName, CreateAuthCsrfCookieOptions(sameSite, delete: true));

		if (string.IsNullOrEmpty(auth.CsrfToken) || string.IsNullOrEmpty(cookieToken))
			throw new EntraException(240, "Entra.Auth", "Neteisinga prisijungimo būsena (CSRF)", null);

		var expected = Encoding.UTF8.GetBytes(auth.CsrfToken);
		var actual = Encoding.UTF8.GetBytes(cookieToken);
		if (!CryptographicOperations.FixedTimeEquals(expected, actual))
			throw new EntraException(240, "Entra.Auth", "Neteisinga prisijungimo būsena (CSRF)", null);
	}

	private CookieOptions CreateAuthCsrfCookieOptions(SameSiteMode sameSite, bool delete) => new() {
		SameSite = sameSite,
		HttpOnly = true,
		Secure = true,
		Path = Config.Endpoints.Base,
		IsEssential = true,
		MaxAge = delete ? null : TimeSpan.FromSeconds(Config.Auth.Timeout)
	};

	private void ValidateIdToken(string? idToken, AuthRequest auth) {
		var requireTenantCheck = IsMultiTenantAlias(Config.Auth.Tenant) && !Config.Auth.AllowAnyTenant;
		if (string.IsNullOrWhiteSpace(idToken)) {
			if (requireTenantCheck)
				throw new EntraException(245, "Entra.Token", "Trūksta ID rakto tenanto patikrinimui", null);
			return;
		}

		var parts = idToken.Split('.');
		if (parts.Length != 3)
			throw new EntraException(246, "Entra.Token", "Neteisingas ID rakto formatas", null);

		using var doc = JsonDocument.Parse(FromBase64Url(parts[1]));
		var payload = doc.RootElement;

		var audValid = payload.TryGetProperty("aud", out var audProp) && (
			(audProp.ValueKind == JsonValueKind.String && string.Equals(audProp.GetString(), Config.Auth.ClientId, StringComparison.Ordinal)) ||
			(audProp.ValueKind == JsonValueKind.Array && audProp.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && string.Equals(x.GetString(), Config.Auth.ClientId, StringComparison.Ordinal)))
		);
		if (!audValid)
			throw new EntraException(247, "Entra.Token", "Neteisingas ID rakto gavėjas (aud)", null);

		if (!payload.TryGetProperty("exp", out var expProp) || !expProp.TryGetInt64(out var exp) ||
			exp + 60 < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
			throw new EntraException(248, "Entra.Token", "Baigėsi ID rakto galiojimo laikas", null);

		if (!string.IsNullOrEmpty(auth.Nonce)) {
			var nonce = payload.TryGetProperty("nonce", out var nonceProp) && nonceProp.ValueKind == JsonValueKind.String
				? nonceProp.GetString()
				: null;
			if (string.IsNullOrEmpty(nonce) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(nonce), Encoding.UTF8.GetBytes(auth.Nonce)))
				throw new EntraException(249, "Entra.Token", "Neteisingas ID rakto nonce", null);
		}

		var iss = payload.TryGetProperty("iss", out var issProp) && issProp.ValueKind == JsonValueKind.String ? issProp.GetString() : null;
		if (!Uri.TryCreate(iss, UriKind.Absolute, out var issUri) || issUri.Scheme != Uri.UriSchemeHttps)
			throw new EntraException(250, "Entra.Token", "Neteisingas ID rakto leidėjas (iss)", null);

		var tid = payload.TryGetProperty("tid", out var tidProp) && tidProp.ValueKind == JsonValueKind.String ? tidProp.GetString() : null;
		if (Guid.TryParse(Config.Auth.Tenant, out var expectedTid)) {
			if (!Guid.TryParse(tid, out var actualTid) || actualTid != expectedTid)
				throw new EntraException(245, "Entra.Token", "Neteisingas vartotojo tenantas (tid)", null);
		}
		else if (requireTenantCheck) {
			if (string.IsNullOrEmpty(tid) || Config.Auth.AllowedTenants is not { Count: > 0 } ||
				!Config.Auth.AllowedTenants.Any(t => string.Equals(t, tid, StringComparison.OrdinalIgnoreCase)))
				throw new EntraException(245, "Entra.Token", "Neleidžiamas vartotojo tenantas (tid)", null);
		}
	}

	private static bool IsMultiTenantAlias(string? tenant) =>
		string.Equals(tenant, "common", StringComparison.OrdinalIgnoreCase) ||
		string.Equals(tenant, "organizations", StringComparison.OrdinalIgnoreCase) ||
		string.Equals(tenant, "consumers", StringComparison.OrdinalIgnoreCase);

	private static string ToBase64Url(byte[] bytes) =>
		Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

	private static byte[] FromBase64Url(string value) {
		var padded = value.Replace('-', '+').Replace('_', '/');
		var mod = padded.Length % 4;
		if (mod > 0) padded = padded.PadRight(padded.Length + (4 - mod), '=');
		return Convert.FromBase64String(padded);
	}



	private async Task<T?> GraphGet<T>(string url, string at, CancellationToken ct) {
		try {
			using var req = new HttpRequestMessage(HttpMethod.Get, url);
			req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", at);
			using var rsp = await HClient.SendAsync(req, ct);
			return await rsp.Content.ReadFromJsonAsync<T>(ct);
		}
		catch (Exception ex) {
			throw new EntraException(251, "Graph.Get", "MS Graph klaida", ex) { Fallback = true };
		}
	}

	private async Task<GraphUser> GetUser(string at, bool groups = false, CancellationToken ct = default) {
		try {
			var ret = await GraphGet<GraphUser>(GraphUser, at, ct) ??
				throw new EntraException(252, "Graph.User", "Empty response");
			if (ret.Error is not null)
				throw new EntraException(253, "Graph.User", ret.Error.Message ?? "Klaida", ret.Error);
			if (groups) ret.Groups = await GetGroups(at, null, ct);
			return ret;
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(254, "Graph.User", ex.Message, ex);
		}
	}

	private async Task<List<GraphGroup>> GetGroups(string at, string? next = null, CancellationToken ct = default) {
		try {
			var ret = await GraphGet<GraphResponse<GraphGroup>>(next ?? GraphGroups, at, ct) ??
				throw new EntraException(255, "Graph.Groups", "Tuščias MS graph atsakymas", null);
			if (ret.Error is not null)
				throw new EntraException(256, "Graph.Groups", ret.Error.Message ?? "Nenustatyta klaida", ret.Error);
			if (ret.Data is null)
				throw new EntraException(257, "Graph.Groups", "Nerastos vartotojo grupės", ret) { Fallback = true };

			if (!string.IsNullOrEmpty(ret.NextUrl)) ret.Data.AddRange(await GetGroups(at, ret.NextUrl, ct) ?? []);
			return ret.Data;
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(258, "Graph.Groups", ex.Message, ex);
		}
	}

	private static readonly TimeSpan PhotoTimeout = TimeSpan.FromSeconds(5);

	private static readonly TimeSpan GraphTokenSkew = TimeSpan.FromSeconds(60);
	private GraphToken? CreateGraphToken(AccessToken at) {
		if (Config.Graph.PhotoSize == PhotoSize.None || string.IsNullOrEmpty(at.AT) || at.ExpiresIn <= GraphTokenSkew.TotalSeconds) return null;
		return new(at.AT, DateTime.UtcNow.AddSeconds(at.ExpiresIn) - GraphTokenSkew);
	}

	private async Task<UserPhoto?> FetchPhoto(UserSession usr, GraphToken token, PhotoSize size, CancellationToken ct = default) {
		if (size == PhotoSize.None || !Enum.IsDefined(size)) return null;
		try {
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(PhotoTimeout);
			using var req = new HttpRequestMessage(HttpMethod.Get, GraphPhoto(size));
			req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
			using var rsp = await HClient.SendAsync(req, cts.Token);
			if (rsp.StatusCode == HttpStatusCode.NotFound) return null; // Vartotojas neturi nuotraukos
			if (rsp.StatusCode == HttpStatusCode.Unauthorized) { usr.GraphToken = null; return null; } // Raktas nebegalioja (atšauktas)
			if (!rsp.IsSuccessStatusCode) {
				GraphError? err = null;
				try { err = (await rsp.Content.ReadFromJsonAsync<GraphResponse>(cts.Token))?.Error; } catch { /* Ne JSON atsakymas */ }
				throw new EntraException(259, "Graph.Photo", $"{err?.Message ?? "MS Graph klaida"} (HTTP {(int)rsp.StatusCode})", err);
			}
			var data = await rsp.Content.ReadAsByteArrayAsync(cts.Token);
			if (data.Length == 0) return null;
			var type = rsp.Content.Headers.ContentType?.MediaType;
			return new() {
				Size = size,
				ContentType = type is not null && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? type : "image/jpeg",
				Data = data
			};
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
		catch (Exception ex) {
			if (Config.ErrorHandler is not null) {
				try { await Config.ErrorHandler(ex as EntraException ?? new EntraException(260, "Graph.Photo", "Nepavyko gauti vartotojo nuotraukos", ex)); }
				catch { /* Klaidų apdorojimo klaida neturi nutraukti prisijungimo */ }
			}
			return null;
		}
	}



	private long _nextLockCleanTicks = DateTime.UtcNow.Ticks;
	private long _nextAuthCleanTicks = DateTime.UtcNow.Ticks;
	private long _nextLdapCleanTicks = DateTime.UtcNow.Ticks;
	private long _nextErrorCleanTicks = DateTime.UtcNow.Ticks;
	private const int MaxPendingEntries = 10_000;
	private static bool TryAcquireCleanSlot(ref long nextCleanTicks, int intervalSeconds) {
		var nowTicks = DateTime.UtcNow.Ticks;
		var prevTicks = Interlocked.Read(ref nextCleanTicks);
		if (nowTicks < prevTicks) return false;
		var nextTicks = DateTime.UtcNow.AddSeconds(intervalSeconds).Ticks;
		return Interlocked.CompareExchange(ref nextCleanTicks, nextTicks, prevTicks) == prevTicks;
	}
	private void CleanErrors(bool force = false) {
		if (!force && !TryAcquireCleanSlot(ref _nextErrorCleanTicks, Config.Lock.CleanInterval)) return;
		var dt = DateTime.UtcNow.AddSeconds(-Config.Session.CleanErrors);
		foreach (var i in Errors) if (i.Value.Date < dt) Errors.TryRemove(i.Key, out _);
	}
	private void CleanAuth(bool force = false) {
		if (!force && !TryAcquireCleanSlot(ref _nextAuthCleanTicks, Config.Lock.CleanInterval)) return;
		var now = DateTime.UtcNow;
		foreach (var i in AuthList) if (i.Value.Timeout < now) AuthList.TryRemove(i.Key, out _);
	}
	private void CleanLdap(bool force = false) {
		if (!force && !TryAcquireCleanSlot(ref _nextLdapCleanTicks, Config.Lock.CleanInterval)) return;
		var now = DateTime.UtcNow;
		foreach (var i in LdapList) if (i.Value.Timeout < now) LdapList.TryRemove(i.Key, out _);
	}
	private void CleanLocks(bool force, DateTime cutoff) {
		if (!force && !TryAcquireCleanSlot(ref _nextLockCleanTicks, Config.Lock.CleanInterval)) return;
		foreach (var i in LockList) if (i.Value.LastLock < cutoff) LockList.TryRemove(i.Key, out _);
	}

	private string LockIP(HttpContext ctx) {
		var ip = ctx.Connection.RemoteIpAddress?.ToString();
		if (string.IsNullOrEmpty(ip)) throw new EntraException(262, "Entra.Lock", "Nerastas IP adresas");

		var now = DateTime.UtcNow;
		var windowStart = now.AddSeconds(-Config.Lock.CleanDelay);

		CleanLocks(LockList.Count >= MaxPendingEntries, windowStart);

		var lck = LockList.GetOrAdd(ip, _ => new AuthLock { Start = now, LastLock = now });
		long count;
		lock (lck) {
			if (lck.LastLock < windowStart) { lck.Start = now; lck.Count = 0; }
			lck.LastLock = now; count = ++lck.Count;
		}

		if (Config.Lock.Report > 0 && count > Config.Lock.Report)
			throw new EntraException(261, "Entra.Lock", "Pakartotiniai prisijungimai", new { IP = ip, Count = count });

		return ip;
	}


	/// <summary>Vartotojo autorizacijos validavimas</summary>
	/// <param name="ctx"></param>
	/// <returns>T/F jeigu vartotojas prisijungęs</returns>
	public bool GetAuth(HttpContext ctx) => GetAuth(ctx, out _);

	/// <summary>Vartotojo autorizacijos validavimas</summary>
	/// <param name="ctx"></param>
	/// <param name="usr">Gaunamas vartotojas</param>
	/// <returns>T/F jeigu vartotojas prisijungęs</returns>
	public bool GetAuth(HttpContext ctx, out UserSession usr) {
		var ret = ctx.GetUser(); usr = ret ?? new();
		if (ret is not null) return true;
		if (NoSession(ctx)) return false;
		if (!ctx.Request.Cookies.TryGetValue(Config.Session.CookieName, out var ssid) || string.IsNullOrEmpty(ssid)) return SetNoSession(ctx);
		if (!SessionList.TryGetValue(ssid, out ret)) {
			// Išorinis sesijos iniciavimas
			if (Config.RestoreHandler is not null) ret = Config.RestoreHandler(ssid).Result;
			if (ret is not null) { ret.Session.Provider = "Restore"; SessionList[ret.SSID] = ret; }
			else return SetNoSession(ctx);
		}

		if (Config.Session.StrictIP && ret.Session.UserIP != ctx.Connection.RemoteIpAddress?.ToString()) return KillSession(ctx, ret, "Pasikeitė IP");
		if (Config.Session.StrictUA && ret.Session.UserAgent != ctx.Request.Headers.UserAgent.ToString()) return KillSession(ctx, ret, "Pasikeitė naršyklė");

		if (ret.Session.Expire < DateTime.UtcNow) { CleanSessions(true); return SetNoSession(ctx); }
		if (ret.GraphToken?.Expired == true) ret.GraphToken = null;
		if (ret.Session.Extend < DateTime.UtcNow) ret = ExtendSession(ctx, ret);
		ctx.Items["User"] = usr = ret; return true;
	}

	/// <summary>Gauti prisijungusio vartotojo nuotrauką</summary>
	/// <param name="ctx"></param>
	/// <param name="size">Nuotraukos dydis </param>
	/// <param name="ct"></param>
	/// <returns>Nuotrauka arba null</returns>
	public async Task<UserPhoto?> GetPhoto(HttpContext ctx, PhotoSize? size = null, CancellationToken ct = default) {
		if (!GetAuth(ctx, out var usr) || usr.GraphToken is not { } token) return null;
		if (token.Expired) { usr.GraphToken = null; return null; }
		return await FetchPhoto(usr, token, size ?? Config.Graph.PhotoSize, ct);
	}

	private static bool SetNoSession(HttpContext ctx) { ctx.Items["NoSession"] = true; return false; }
	private static bool NoSession(HttpContext ctx) => ctx.Items["NoSession"] is true;


	private bool KillSession(HttpContext ctx, UserSession sess, string message) {
		SessionList.TryRemove(sess.SSID, out _);
		ctx.Response.Cookies.Delete(Config.Session.CookieName, new CookieOptions {
			Path = Config.Endpoints.Base,
			HttpOnly = true,
			Secure = true,
			SameSite = Config.Session.SameSite
		});

		if (Config.SessionHandler is not null) {
			try { Config.SessionHandler(SessionLogType.Remove, sess).Wait(); }
			catch { /* Avoid crashing auth check on log failure */ }
		}

		if (Config.ErrorHandler is not null) {
			try {
				Config.ErrorHandler(new EntraException(263, "Entra.Block", message) { Session = sess }).Wait();
			}
			catch { /* Avoid crashing auth check on error hook failure */ }
		}
		return SetNoSession(ctx);
	}

	private string ValidReturn(string? ret, string? _default = null) {
		if (IsLocalPath(ret)) return ret!;
		if (Config.Endpoints.AllowLocalhost && LoopbackUrl(ret) is string url) return url;
		return _default ?? Config.Endpoints.Return;
	}

	private static string? LoopbackUrl(string? url) {
		if (string.IsNullOrEmpty(url)) return null;
		foreach (var ch in url) { if (char.IsControl(ch)) return null; }
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
		if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
		if (!uri.IsLoopback || uri.UserInfo.Length > 0) return null;
		return uri.AbsoluteUri;
	}

	private static bool IsLocalPath(string? url) {
		if (string.IsNullOrEmpty(url)) return false;
		foreach (var ch in url) { if (char.IsControl(ch)) return false; }
		if (url[0] != '/') return false;
		if (url.Length > 1 && (url[1] == '/' || url[1] == '\\')) return false;
		return Uri.TryCreate(url, UriKind.Relative, out _);
	}

	private UserSession ExtendSession(HttpContext ctx, UserSession sess) {
		try {
			sess.Session.Extend = sess.Session.Expire = DateTime.UtcNow.AddSeconds(10); //pratęsti atnaujinimą
			Task.Run(async () => { // Atidėdi senos sessijos pašalinimą
				try {
					await Task.Delay(8000); SessionList.TryRemove(sess.SSID, out _);
					if (Config.SessionHandler is not null) {
						await Config.SessionHandler(SessionLogType.Remove, sess);
					}
				}
				catch (Exception ex) {
					Console.WriteLine($"Background Session Removal Error: {ex.Message}");
				}
			});
			var ret = new UserSession() {
				User = sess.User,
				Manager = sess.Manager,
				Groups = sess.Groups,
				Roles = sess.Roles,
				Data = sess.Data,
				GraphToken = sess.GraphToken,
				SSID = Extensions.RandomStr(Config.Session.KeyLength),
				Session = new() {
					Extended = sess.Session.Extended + 1,
					Provider = sess.Session.Provider,
					Expire = DateTime.UtcNow.AddSeconds(Config.Session.Expire),
					Extend = DateTime.UtcNow.AddSeconds(Config.Session.Extend)
				}
			};
			AddCookie(ctx, ret);
			return ret;
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(265, "Entra.Session", "Nepavyko pratęsti sesijos", ex);
		}
	}

	private void CleanSessions(bool force = true) {
		if (force || NextSessionClean < DateTime.UtcNow) {
			NextSessionClean = DateTime.UtcNow.AddSeconds(Config.Session.CleanExpired);
			Task.Run(async () => {
				try {
					var date = DateTime.UtcNow;
					foreach (var sess in SessionList) {
						if (sess.Value.Session.Expire < date) {
							SessionList.TryRemove(sess.Key, out _);
							if (Config.SessionHandler is not null)
								await Config.SessionHandler(SessionLogType.Expire, sess.Value);
						}
						else if (sess.Value.GraphToken?.Expired == true) sess.Value.GraphToken = null;
					}
				}
				catch (Exception ex) {
					Console.WriteLine($"Background Session Cleanup Error: {ex.Message}");
				}
			});
		}
	}

	private void AddCookie(HttpContext ctx, UserSession sess) {
		try {
			ctx.Items["User"] = SessionList[sess.SSID] = sess;
			ctx.Response.Cookies.Append(Config.Session.CookieName, sess.SSID, new CookieOptions() {
				SameSite = Config.Session.SameSite,
				HttpOnly = true,
				Secure = true,
				Path = Config.Endpoints.Base,
				IsEssential = true,
				Expires = DateTime.UtcNow.AddSeconds(Config.Session.Keep)
			});

			sess.Session.UserIP = ctx.Connection.RemoteIpAddress?.ToString();
			sess.Session.UserAgent = ctx.Request.Headers.UserAgent.ToString();
			if (Config.SessionHandler is not null)
				try {
					Config.SessionHandler(sess.Session.Extended > 0 ? SessionLogType.Extend : SessionLogType.Login, sess).Wait();
				}
				catch (Exception ex) {
					throw new EntraException(266, "Entra.Session", "Nepavyko inicijuoti sesijos", ex);
				}
			CleanSessions();
		}
		catch (EntraException) { throw; }
		catch (Exception ex) {
			throw new EntraException(267, "Entra.Session", "Nepavyko inicijuoti sesijos", ex);
		}
	}

	/// <summary>Būtinas prisijungimas</summary>
	/// <param name="ctx"></param><param name="next"></param>
	public static async ValueTask<object?> RequireLogin(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) {
		if (!ctx.GetAuth(out _)) { ctx.HttpContext.Response.StatusCode = 401; return Results.StatusCode(401); }
		return await next(ctx);
	}

	/// <summary>Būtina vartotojo rolė</summary>
	/// <param name="roles">Rolių sąrašas</param>
	public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RequireRole(params string[] roles) {
		return async (ctx, next) => {
			if (ctx.GetAuth(out var usr)) {
				if (!usr.MatchRole(roles)) { ctx.HttpContext.Response.StatusCode = 403; return Results.StatusCode(403); }
			}
			else { ctx.HttpContext.Response.StatusCode = 401; return Results.StatusCode(401); }
			return await next(ctx);
		};
	}

}

