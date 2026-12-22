using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

#if DEBUG
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
#endif

namespace Vmvt.RouteAPI;

/// <summary></summary>
/// <param name="name"></param>
public class RouteDefinition(string name) {
	/// <summary></summary>
	public string Name { get; set; } = name;
	/// <summary></summary>
	public string? Description { get; set; }
	/// <summary></summary>
	public string? Version { get; set; } = "v1";
	/// <summary></summary>
	public string? Tag { get; set; }
	/// <summary></summary>
	[JsonIgnore] public string? Path => (string.IsNullOrEmpty(Tag) ? "" : Tag + "_") + Version;
	/// <summary></summary>
	public List<RouteGroup> Routes { get; set; } = [];
	/// <summary></summary>
	public RouteDefinition Add(RouteGroup group) { Routes.Add(group); return this; }
}

/// <summary></summary>
/// <param name="name"></param>
public class RouteGroup(string name) {
	/// <summary></summary>
	public string Name { get; set; } = name;
	/// <summary></summary>
	public List<Route> Routes { get; } = [];
	/// <summary></summary>
	public RouteGroup Map(Route route) { Routes.Add(route); return this; }
}

/// <summary></summary>
public enum Method {
	/// <summary>HTTP GET</summary>
	Get,
	/// <summary>HTTP POST</summary>
	Post,
	/// <summary>HTTP PUT</summary>
	Put,
	/// <summary>HTTP PATCH</summary>
	Patch,
	/// <summary>HTTP DELETE</summary>
	Delete
}

/// <summary></summary>
/// <param name="path"></param>
/// <param name="hnd"></param>
/// <param name="method"></param>
public class Route(string path, Delegate hnd, Method method = Method.Get) {
	/// <summary>Maršruto kodas (operationId)</summary>
	public string? Code { get; set; }
	/// <summary></summary>
	public string? Description { get; set; }
	/// <summary></summary>
	public string? Summary { get; set; }
	/// <summary></summary>
	public Method Method { get; set; } = method;
	/// <summary></summary>
	public string Path { get; set; } = path;
	/// <summary></summary>
	public int Status { get; set; } = 200;
	/// <summary></summary>
	[JsonIgnore] public Type? Response { get; set; }
	/// <summary></summary>
	public List<int>? Errors { get; set; }
	/// <summary></summary>
	public bool? Deprecated { get; set; }
	/// <summary>Binary data</summary>
	public bool? ByteStream { get; set; }
	/// <summary>Parametrai</summary>
	[JsonIgnore] public List<RouteParam>? Params { get; set; }
	/// <summary>Pagrindinė funkcija</summary>
	[JsonIgnore] public Delegate Handler { get; set; } = hnd;
	/// <summary>Funkcija paleidžiama prieš pagrindinę užklausą</summary>
	[JsonIgnore] public Func<HttpContext, Task<bool>>? Before { get; set; }
	/// <summary>Funkcija paleidžiama po pagrindinės užklausos</summary>
	[JsonIgnore] public Func<HttpContext, Task<bool>>? After { get; set; }
	/// <summary>Maršruto filtras</summary>
	[JsonIgnore] public Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>>? Filter { get; set; }
}


/// <summary></summary>
public enum RouteParamType {
	/// <summary>null type</summary>
	Null = 1,
	/// <summary>boolean type</summary>
	Boolean = 2,
	/// <summary>integer type</summary>
	Integer = 4,
	/// <summary>number type</summary>
	Number = 8,
	/// <summary>string type</summary>
	String = 16,
	/// <summary>object type</summary>
	Object = 32,
	/// <summary>array type</summary>
	Array = 64,
}


/// <summary>Parametro vieta</summary>
public enum RouteParamLoc {
	/// <summary>Adreso parametrai</summary>
	Query,
	/// <summary>Užklausos antraštė</summary>
	Header,
	/// <summary>Adreso dalyje</summary>
	Path,
	/// <summary>"Cookie" reikšmė</summary>
	Cookie
}

/// <summary></summary>
/// <param name="name"></param>
public class RouteParam(string name) {
	/// <summary></summary>
	public string Name { get; set; } = name;
	/// <summary></summary>
	public string? Description { get; set; }
	/// <summary></summary>
	public RouteParamType Type { get; set; } = RouteParamType.Boolean;
	/// <summary></summary>
	public string? Format { get; set; }
	/// <summary></summary>
	public bool Required { get; set; }
	/// <summary></summary>
	public bool Deprecated { get; set; }
	/// <summary></summary>
	public string? Default { get; set; }
	/// <summary></summary>
	public RouteParamLoc Location { get; set; } = RouteParamLoc.Query;
#if DEBUG
	/// <summary></summary>
	/// <returns></returns>
	public OpenApiParameter GetParam() => new() {
		Name = Name,
		In = Location switch {
			RouteParamLoc.Header => ParameterLocation.Header,
			RouteParamLoc.Path => ParameterLocation.Path,
			RouteParamLoc.Cookie => ParameterLocation.Cookie,
			_ => ParameterLocation.Query
		},
		Description = Description,
		Required = Required || Location == RouteParamLoc.Path, // OpenAPI: kelio parametras visada privalomas
		Deprecated = Deprecated,
		Schema = new OpenApiSchema() {
			Type = (JsonSchemaType)Type, // RouteParamType reikšmės sutampa su JsonSchemaType
			Format = string.IsNullOrEmpty(Format) ? null : Format,
			Items = Type == RouteParamType.Array ? new OpenApiSchema() { Type = JsonSchemaType.String } : null, // OpenAPI: masyvui būtinas elementų tipas
			// Reikšmė rašoma parametro tipu ("1" -> 1); tipui netinkanti reikšmė lieka tekstu
			Default = string.IsNullOrEmpty(Default) ? null : Type switch {
				RouteParamType.Boolean when bool.TryParse(Default, out var b) => JsonValue.Create(b),
				RouteParamType.Integer when long.TryParse(Default, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => JsonValue.Create(l),
				RouteParamType.Number when decimal.TryParse(Default, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
				_ => JsonValue.Create(Default)
			}
		}
	};
#endif
}




/// <summary>Standartinis atsako modelis</summary>
public class DefaultResponse {
	/// <summary>Atsako kodas</summary>
	/// <example>200</example>
	public virtual int Code { get; set; }
	/// <summary>Atsako statusas</summary>
	/// <example>Status name</example>
	public virtual string Status { get; set; }
	/// <summary>Atsako aprašymas</summary>
	/// <example>Klaidos žinutė</example>
	public virtual string Message { get; set; }

	/// <summary></summary>
	public DefaultResponse() { Message = Status = string.Empty; }

	/// <summary></summary>
	/// <param name="code"></param>
	/// <param name="msg"></param>
	public DefaultResponse(int code, string msg) {
		Code = code; Message = msg; Status = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(code);
	}
}
