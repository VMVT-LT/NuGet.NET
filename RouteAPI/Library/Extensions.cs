using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
#if DEBUG
using Microsoft.OpenApi;
#endif
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vmvt.RouteAPI;


/// <summary>Plėtiniai</summary>
public static partial class Extensions {
	/// <summary></summary><param name="app"></param><param name="routes"></param>
	public static void UseRouteEndpoints(this WebApplication app, List<RouteDefinition> routes) {
#if DEBUG //Disable Swagger
		// OpenAPI dokumentai: /swagger/{Tag}_{Version}/swagger.json (pavadinimo raidžių dydis nesvarbus)
		app.MapOpenApi("/swagger/{documentName}/swagger.json");
		app.UseSwaggerUI(c => {
			foreach (var i in routes.DistinctBy(DocName)) c.SwaggerEndpoint($"/swagger/{i.Path}/swagger.json", i.Name + " " + i.Version);
			c.InjectStylesheet("/swagger-custom.css");
		});
#endif

		foreach (var i in routes) {
			var eps = 0;
			foreach (var j in i.Routes) {
				foreach (var k in j.Routes) {
					var m = app.Attach(k); eps++;
					if (k.Filter is not null) m.AddEndpointFilter(k.Filter);


#if DEBUG //Disable Swagger
					// .NET 10: Produces(200, null) dokumentuoja Void vietoje funkcijos grąžinamo tipo
					if (k.Response is not null || k.Status != 200) m.Produces(k.Status, k.Response);

					// Route metaduomenis (Code, Deprecated, Params) OpenAPI operacijai pritaiko RouteOperationTransformer
					m.WithTags(j.Name).WithGroupName($"{i.Path}").WithMetadata(k);
					if (!string.IsNullOrEmpty(k.Summary)) m.WithSummary(k.Summary);
					if (!string.IsNullOrEmpty(k.Description)) m.WithDescription(k.Description);

					if (k.ByteStream ?? false) m.Accepts<byte[]>("application/octet-stream");
					if (k.Errors?.Count > 0) { m.Errors([.. k.Errors]); }
#endif
				}
			}
			Console.WriteLine($"Endpoint: {i.Name} {i.Path} / {eps}");
		}

#if DEBUG //Disable Swagger
		// text/css: naršyklė nepritaiko stilių failo, jei atsakymo tipas text/plain
		app.MapGet("swagger-custom.css", () => Results.Text(".model-container { margin: 5px 10px !important; }\r\n.model-box { padding: 5px 10px !important; }\r\n.swagger-ui .info { margin:20px 10px !important; }\r\n" +
			".swagger-ui .opblock-body:has(.try-out__btn.cancel) .responses-inner > table.responses-table,\r\n.swagger-ui .opblock-body:has(.try-out__btn.cancel) .responses-inner > div > h4 { display: none; }\r\n", "text/css"))
			.ExcludeFromDescription();
#endif
	}

	/// <summary></summary><param name="services"></param><param name="routes"></param><returns></returns>
	public static IServiceCollection AddSwagger(this IServiceCollection services, List<RouteDefinition> routes) {

#if DEBUG //Disable Swagger
		// Apibrėžtys su tuo pačiu Path sudaro vieną dokumentą (pavadinimas ir aprašymas – pirmosios)
		foreach (var i in routes.DistinctBy(DocName)) {
			var schema = new RouteSchemaTransformer();
			services.AddOpenApi(DocName(i), o => {
				// Dokumento pavadinimas laikomas mažosiomis raidėmis, o endpoint'o grupės pavadinimas lieka toks, koks yra Path
				o.ShouldInclude = d => d.GroupName is null || string.Equals(d.GroupName, i.Path, StringComparison.OrdinalIgnoreCase);
				o.CreateSchemaReferenceId = schema.SchemaId;
				o.AddDocumentTransformer((doc, ctx, ct) => {
					doc.Info = new() { Title = i.Name, Version = i.Version, Description = i.Description };
					// "servers" paliekamas tik su PathBase (be schemos ir serverio vardo): Swagger UI kviečia adresą, iš kurio atidarytas, todėl veikia ir už reverse proxy
					var pathBase = doc.Servers?.FirstOrDefault()?.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.TrimEnd('/') : "";
					doc.Servers = pathBase.Length > 0 ? [new() { Url = pathBase }] : null;
					// Grupės rikiuojamos pagal abėcėlę: šia tvarka jas rodo Swagger UI
					if (doc.Tags is not null) doc.Tags = new SortedSet<OpenApiTag>(doc.Tags, Comparer<OpenApiTag>.Create((a, b) => TagOrder.Compare(a.Name, b.Name) is var c && c != 0 ? c : string.CompareOrdinal(a.Name, b.Name)));
					RouteSchemaTransformer.NullLast(doc);
					return Task.CompletedTask;
				});
				// Eilės tvarka svarbi: XML komentarai taikomi po schemų pataisų (pavyzdžiams reikia tipo) ir prieš Route nustatymus
				o.AddSchemaTransformer(schema);
				o.AddSchemaTransformer(new XmlSchemaTransformer());
				o.AddOperationTransformer(new XmlOperationTransformer());
				o.AddOperationTransformer(new RouteOperationTransformer());
			});
		}
#endif
		return services;
	}

#if DEBUG //Disable Swagger
	/// <summary>OpenAPI dokumento pavadinimas (Microsoft.AspNetCore.OpenApi pavadinimus laiko mažosiomis raidėmis)</summary>
	private static string DocName(RouteDefinition route) => $"{route.Path}".ToLowerInvariant();

	/// <summary>Grupių tvarka – lietuvių abėcėlė, nepriklausomai nuo serverio kultūros; be ICU (InvariantGlobalization) – pagal simbolių kodus</summary>
	private static readonly StringComparer TagOrder = LtOrder();
	private static StringComparer LtOrder() {
		try { return StringComparer.Create(CultureInfo.GetCultureInfo("lt-LT"), false); }
		catch (CultureNotFoundException) { return StringComparer.Ordinal; }
	}
#endif

	/// <summary></summary><param name="app"></param><param name="route"></param><returns></returns>
	public static RouteHandlerBuilder Attach(this WebApplication app, Route route) => (route.Method switch {
		Method.Get => app.MapGet(route.Path, route.Handler),
		Method.Post => app.MapPost(route.Path, route.Handler),
		Method.Put => app.MapPut(route.Path, route.Handler),
		Method.Patch => app.MapPatch(route.Path, route.Handler),
		Method.Delete => app.MapDelete(route.Path, route.Handler),
		_ => app.Map(route.Path, route.Handler),
	}).EPFilter(route);



	/// <summary>Registruoti API atsakymo klaidas</summary>
	/// <param name="builder"></param><param name="err"></param><returns></returns>
	public static RouteHandlerBuilder Errors(this RouteHandlerBuilder builder, params int[] err) {
		foreach (var i in err) builder.Produces<ErrorResponse>(i);
		return builder;
	}

	/// <summary>Registruoti API atsakymo formatą</summary>
	/// <typeparam name="T">Formatas</typeparam><param name="builder"></param><returns></returns>
	public static RouteHandlerBuilder Response<T>(this RouteHandlerBuilder builder) => builder.Produces<T>(200);

	/// <summary>Registruoti API atsakymo formatą</summary>
	/// <typeparam name="T">Formatas</typeparam><param name="builder"></param>
	/// <param name="main">Pagrindinis atsakymo statusas</param>
	/// <param name="err">Klaidos kodai</param><returns></returns>
	public static RouteHandlerBuilder Response<T>(this RouteHandlerBuilder builder, int main = 200, params int[] err) => builder.Produces<T>(main).Errors(err);

	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static bool ParamTrue(this HttpContext ctx, string prm) => ctx.Request.Query.TryGetValue(prm, out var flg) && (string.IsNullOrEmpty(flg) || flg == "1" || (bool.TryParse(flg, out var b3) && b3));
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static bool ParamNull(this HttpContext ctx, string prm) => !ctx.Request.Query.TryGetValue(prm, out var flg) || string.IsNullOrEmpty(flg);
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><param name="_default"></param><returns></returns>
	public static int ParamInt(this HttpContext ctx, string prm, int _default = 0) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && int.TryParse(flg, out var num) ? num : _default;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static int? ParamIntN(this HttpContext ctx, string prm) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && int.TryParse(flg, out var num) ? num : null;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><param name="_default"></param><returns></returns>
	public static long ParamLong(this HttpContext ctx, string prm, long _default = 0) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && long.TryParse(flg, out var lng) ? lng : _default;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static long? ParamLongN(this HttpContext ctx, string prm) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && long.TryParse(flg, out var lng) ? lng : null;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><param name="_defult"></param><returns></returns>
	public static DateOnly ParamDate(this HttpContext ctx, string prm, DateOnly _defult = default) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && DateOnly.TryParse(flg, out var dt) ? dt : _defult;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static DateOnly? ParamDateN(this HttpContext ctx, string prm) => ctx.Request.Query.TryGetValue(prm, out var flg) && !string.IsNullOrEmpty(flg) && DateOnly.TryParse(flg, out var dt) ? dt : null;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><param name="_default"></param><returns></returns>
	public static string ParamString(this HttpContext ctx, string prm, string _default = "") => ctx.Request.Query.TryGetValue(prm, out var flg) ? flg.FirstOrDefault() ?? _default : _default;
	/// <summary></summary><param name="ctx"></param><param name="prm"></param><returns></returns>
	public static string? ParamStringN(this HttpContext ctx, string prm) => ctx.Request.Query.TryGetValue(prm, out var flg) ? flg.FirstOrDefault() : null;

	/// <summary>Kliento IP (config: </summary><param name="ctx"></param><returns></returns>
	public static string GetIP(this HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "0.0.0.0";

	/// <summary></summary><param name="num"></param><param name="max"></param><returns></returns>
	public static int Limit(this int num, int max) => num > max ? max : num;


	/// <returns>Gauti klaidos informaciją</returns>
	public static ErrorResponse? GetError(this HttpContext ctx) => ctx.Items.TryGetValue("Err", out var e) && e is ErrorResponse err ? err : null;

	/// <summary>Standartinis atsakas</summary>
	public static async Task Ok(this HttpResponse rsp) => await rsp.WriteAsJsonAsync(Ok200);
	/// <summary>Nerasto resurso klaida</summary>
	public static async Task Ok(this HttpResponse rsp, string msg) => await rsp.WriteAsJsonAsync(new DefaultResponse(200, msg));
	private static DefaultResponse Ok200 { get; } = new(200, "Sucess");

	[GeneratedRegex(@"\s+")] private static partial Regex RgxMultiSpace();  /// <summary>Akcento pašalinimas</summary><param name="text"></param><returns></returns>
	public static string RemoveAccents(this string text) {
		var str = text.Normalize(NormalizationForm.FormD);
		var sb = new StringBuilder(capacity: str.Length);
		for (int i = 0; i < str.Length; i++) {
			char c = str[i];
			if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
		}
		return sb.ToString().Normalize(NormalizationForm.FormC);
	}

	/// <summary>Simbolių pašalinimas</summary><param name="text"></param><param name="exclude">Nešalinami simboliai</param><returns></returns>
	public static string RemoveNonAlphanumeric(this string text, char[]? exclude = null) {
		if (string.IsNullOrEmpty(text)) return text;
		var sb = new StringBuilder();
		foreach (char c in text) {
			//if (exc is not null && exc.Contains(c)) sb.Append(c); else 
			sb.Append(char.IsLetterOrDigit(c) || (exclude?.Contains(c) == true) ? c : ' ');
		}
		return RgxMultiSpace().Replace(sb.ToString(), " ").Trim();
	}

	/// <summary>Žodžių pašalinimas</summary><param name="text"></param><param name="words"></param><returns></returns>
	public static string RemWords(this string text, List<string> words) {
		var sp = text.Split(" "); var ret = new List<string>();
		foreach (var i in sp) if (!words.Contains(i)) ret.Add(i);
		return string.Join(" ", ret);
	}


	/// <summary></summary><param name="lst"></param><param name="val"></param><returns></returns>
	public static string AddN(this List<string> lst, params string?[] val) {
		var ls = val.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray(); var ret = "";
		if (ls.Length > 0) { ret = string.Join(" ", ls); lst.Add(ret); }
		return ret;
	}

	/// <summary>Tikrinti ar užklausa yra "json" tipo</summary>
	/// <param name="ctx"></param>
	public static bool IsJson(this HttpContext ctx) => ctx.Request.HasJsonContentType() || ctx.Request.Headers.Accept.Any(h => h?.Contains("application/json") ?? false);


	private static RouteHandlerBuilder EPFilter(this RouteHandlerBuilder rhb, Route rte) {
		if (rte.Before is not null || rte.After is not null) {
			rhb.AddEndpointFilter(async (ivc, next) => {
				if (rte.Before is not null) {
					try { if (!await rte.Before(ivc.HttpContext)) return Results.Empty; }
					catch (Exception ex) {
						Console.WriteLine($"{ex.Message}\n{ex.StackTrace}");
						throw new InvalidOperationException("Fatal configuration error detected in endpoint before filter.");
					}
				}
				var result = await next(ivc);
				if (rte.After is not null) {
					try { await rte.After(ivc.HttpContext); } catch (Exception ex) { Console.WriteLine($"ERROR: {ex.Message}\n{ex.StackTrace}"); }
				}
				return result;
			});
		}
		return rhb;
	}

	private static readonly ConcurrentDictionary<Type, PropertyInfo[]> _propCache = new();
	private static readonly ConcurrentDictionary<(Type Type, string PropName), Action<object, HttpContext>?> _paramCache = new();
	/// <summary>Sukurti objektą iš gautų parametrų</summary>
	/// <typeparam name="T">Objekto tipas</typeparam>
	/// <param name="ctx"></param><returns></returns>
	public static T FillParams<T>(this HttpContext ctx) where T : new() {
		var ret = new T(); var type = typeof(T);
		var prop = _propCache.GetOrAdd(type, t => [.. t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite)]);
		foreach (var pi in prop) {
			var propName = pi.Name;
			_paramCache.GetOrAdd((type, propName), key => {
				var pi = key.Type.GetProperty(key.PropName, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance);
				if (pi == null || !pi.CanWrite) return null;
				return pi.PropertyType switch {
					var t when t == typeof(int) || t == typeof(int?) => (o, c) => pi.SetValue(o, c.ParamIntN(key.PropName)),
					var t when t == typeof(long) || t == typeof(long?) => (o, c) => pi.SetValue(o, c.ParamLongN(key.PropName)),
					var t when t == typeof(DateOnly) || t == typeof(DateOnly?) => (o, c) => pi.SetValue(o, c.ParamDateN(key.PropName)),
					var t when t == typeof(bool) || t == typeof(bool?) => (o, c) => pi.SetValue(o, c.ParamNull(key.PropName) ? null : c.ParamTrue(key.PropName)),
					var t when t == typeof(string) => (o, c) => pi.SetValue(o, c.ParamStringN(key.PropName)),
					_ => null
				};
			})?.Invoke(ret, ctx);
		}
		return ret;
	}

	/// <summary>JsonOpts parametrų kopijavimas</summary>
	/// <param name="source"></param>
	/// <param name="target"></param>
	public static void CopyTo(this JsonSerializerOptions source, JsonSerializerOptions target) {
		foreach (var prop in typeof(JsonSerializerOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
			if (!prop.CanRead || !prop.CanWrite) continue;

			var value = prop.GetValue(source);

			// Do not overwrite required resolvers with null
			if ((prop.Name == nameof(JsonSerializerOptions.TypeInfoResolver) ||
				 prop.Name == nameof(JsonSerializerOptions.TypeInfoResolverChain)) && value == null) {
				continue;
			}

			prop.SetValue(target, value);
		}

		target.Converters.Clear();
		foreach (var converter in source.Converters) {
			target.Converters.Add(converter);
		}

	}
}

/// <summary>Datos formatavimas</summary>
public class CustomDateTimeConverter : JsonConverter<DateTime> {
	/// <summary>Laikas su zona (Z arba poslinkiu) skaitomas kaip UTC, be zonos – toks, koks nurodytas. Neteisinga data – JsonException (ne 0001-01-01)</summary>
	/// <param name="reader"></param><param name="typeToConvert"></param><param name="options"></param><returns></returns>
	public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
		// JsonException be teksto: System.Text.Json pats suformuoja pranešimą su lauko keliu
		DateTime.TryParse(reader.GetString(), null, DateTimeStyles.AdjustToUniversal, out var dt) ? dt : throw new JsonException();
	/// <summary></summary><param name="writer"></param><param name="value"></param><param name="options"></param>
	public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("yyyy-MM-ddTHH:mm:ssZ"));
}

/// <summary>Datos formatavimas</summary>
public class CustomDateOnlyConverter : JsonConverter<DateOnly> {
	/// <summary>Neteisinga data – JsonException (ne 0001-01-01)</summary>
	/// <param name="reader"></param><param name="typeToConvert"></param><param name="options"></param><returns></returns>
	public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
		// JsonException be teksto: System.Text.Json pats suformuoja pranešimą su lauko keliu
		DateOnly.TryParse(reader.GetString(), out var dt) ? dt : throw new JsonException();
	/// <summary></summary><param name="writer"></param><param name="value"></param><param name="options"></param>
	public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("yyyy-MM-dd"));
}

/// <summary>Skaičiaus+teksto serializavimas</summary>
public class CustomIntStringTupleConverter : JsonConverter<(int code, string message)> {
	/// <summary></summary><param name="reader"></param><param name="typeToConvert"></param><param name="options"></param><returns></returns>
	public override (int code, string message) Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) { throw new NotImplementedException(); }
	/// <summary></summary><param name="writer"></param><param name="value"></param><param name="options"></param>
	public override void Write(Utf8JsonWriter writer, (int code, string message) value, JsonSerializerOptions options) { writer.WriteStartArray(); writer.WriteNumberValue(value.code); writer.WriteStringValue(value.message); writer.WriteEndArray(); }
}
