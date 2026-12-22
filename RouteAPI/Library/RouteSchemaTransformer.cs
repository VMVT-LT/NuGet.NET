#if DEBUG
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;

namespace Vmvt.RouteAPI;

/// <summary>OpenAPI schemų pataisos: pavadinimai, tipai su savais JSON konverteriais, skaičiai, enum, deprecated, readOnly, required</summary>
internal sealed class RouteSchemaTransformer : IOpenApiSchemaTransformer {
	private readonly ConcurrentDictionary<string, Type> _ids = new();

	/// <summary>Ar schema bus iškelta į components/schemas (savybėje liks tik $ref)</summary>
	public static bool IsRef(OpenApiSchema schema) => schema.Metadata?.TryGetValue("x-schema-id", out var id) == true && id is string { Length: > 0 };

	/// <summary>Nullable objektų oneOf: null perkeliamas į galą, nes Swagger UI pavyzdyje rodo pirmąjį variantą (kitaip vietoje objekto būtų null)</summary>
	public static void NullLast(OpenApiDocument doc) {
		var seen = new HashSet<OpenApiSchema>(ReferenceEqualityComparer.Instance);
		foreach (var i in doc.Components?.Schemas?.Values ?? []) Walk(i);
		foreach (var op in doc.Paths?.Values.SelectMany(i => i.Operations?.Values.AsEnumerable() ?? []) ?? []) {
			foreach (var i in op.Parameters ?? []) Walk(i.Schema);
			foreach (var i in op.RequestBody?.Content?.Values ?? []) Walk(i.Schema);
			foreach (var i in op.Responses?.Values.SelectMany(j => j.Content?.Values ?? []) ?? []) Walk(i.Schema);
		}

		// $ref schemos neliečiamos: jų turinys yra komponentuose
		void Walk(IOpenApiSchema? schema) {
			if (schema is not OpenApiSchema s || !seen.Add(s)) return;
			if (s.OneOf is { Count: > 1 } one && one.Any(IsNull)) s.OneOf = [.. one.Where(i => !IsNull(i)), .. one.Where(IsNull)];
			foreach (var i in s.Properties?.Values ?? []) Walk(i);
			foreach (var i in s.OneOf ?? []) Walk(i);
			foreach (var i in s.AnyOf ?? []) Walk(i);
			foreach (var i in s.AllOf ?? []) Walk(i);
			Walk(s.Items); Walk(s.AdditionalProperties);
		}
		static bool IsNull(IOpenApiSchema schema) => schema is OpenApiSchema { Type: JsonSchemaType.Null };
	}

	/// <summary>Schemos pavadinimas; null – schema įterpiama vietoje</summary>
	public string? SchemaId(JsonTypeInfo info) {
		var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
		var id = OpenApiOptions.CreateDefaultSchemaReferenceId(info);
		// Vietoje: JsonElement / JsonNode (bet koks JSON) ir anoniminiai tipai
		if (id is null || type.Namespace?.StartsWith("System.Text.Json") == true || type.Name.Contains('<')) return null;
		// Generinių tipų pavadinimai kaip iki šiol (Paged<Order> -> OrderPaged), kad nesikeistų klientų generuojami tipai
		if (type.IsConstructedGenericType) id = Name(type);
		var used = _ids.GetOrAdd(id, type);
		return used == type ? id : throw new InvalidOperationException($"OpenAPI schema name \"{id}\" is used by two types: {used.FullName} and {type.FullName}");
	}

	private static string Name(Type t) => !t.IsConstructedGenericType ? t.Name.Replace("[]", "Array") : string.Concat(t.GetGenericArguments().Select(Name)) + t.Name.Split('`')[0];

	private static JsonSchemaType? Kind(Type t) => Type.GetTypeCode(t) switch {
		TypeCode.Boolean => JsonSchemaType.Boolean,
		>= TypeCode.SByte and <= TypeCode.UInt64 => JsonSchemaType.Integer,
		TypeCode.Single or TypeCode.Double or TypeCode.Decimal => JsonSchemaType.Number,
		TypeCode.Char or TypeCode.String or TypeCode.DateTime => JsonSchemaType.String,
		_ => t == typeof(DateOnly) || t == typeof(TimeOnly) || t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid) || t == typeof(Uri) ? JsonSchemaType.String : null
	};

	public async Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken) {
		var info = context.JsonTypeInfo; var prop = context.JsonPropertyInfo;
		var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;

		if (type.IsEnum) {
			// JsonStringEnumConverter: schemoje lieka tik reikšmių sąrašas be tipo, o Enum? prideda null reikšmę
			if (schema.Enum is { Count: > 0 } values) { schema.Enum = [.. values.Where(i => i is not null)]; schema.Type ??= JsonSchemaType.String; }
		}
		else if (Kind(type) is { } kind) {
			if (schema.Type is null) {
				// Savas konverteris (CustomDateTimeConverter, CustomDateOnlyConverter): System.Text.Json schemoje nelieka tipo
				var body = context.ParameterDescription is null || context.ParameterDescription.Source == BindingSource.Body;
				var nullable = body && (type != info.Type || prop is { IsGetNullable: true } or { IsSetNullable: true });
				schema.Type = nullable ? kind | JsonSchemaType.Null : kind;
				schema.Format ??= type == typeof(DateOnly) ? "date" : type == typeof(DateTime) ? "date-time" : null;
			}
			else if (kind != JsonSchemaType.String && schema.Type.Value.HasFlag(JsonSchemaType.String)) {
				// NumberHandling = AllowReadingFromString (ASP.NET numatytieji JSON nustatymai): skaičius lieka skaičiumi
				schema.Type &= ~JsonSchemaType.String; schema.Pattern = null;
			}
		}
		else if (info.ElementType is { } item && schema.Type is { } st) {
			// Elemento tipas su savu konverteriu: System.Text.Json praleidžia items / additionalProperties
			if (info.Kind == JsonTypeInfoKind.Enumerable && st.HasFlag(JsonSchemaType.Array)) schema.Items ??= await context.GetOrCreateSchemaAsync(item, null, cancellationToken);
			if (info.Kind == JsonTypeInfoKind.Dictionary && st.HasFlag(JsonSchemaType.Object)) schema.AdditionalProperties ??= await context.GetOrCreateSchemaAsync(item, null, cancellationToken);
		}

		// Tik vietoje įterptoms savybių schemoms: komponento ($ref) schema bendra visoms savybėms
		if (prop is not null && !IsRef(schema)) {
			if (prop.AttributeProvider?.IsDefined(typeof(ObsoleteAttribute), false) == true) schema.Deprecated = true;
			if (prop.Set is null && prop.AssociatedParameter is null) schema.ReadOnly = true;
		}

		// Privalomos tik required ir [Required] savybės, ne konstruktoriaus parametrai
		if (schema.Required is { Count: > 0 } req) foreach (var i in info.Properties) if (!i.IsRequired) req.Remove(i.Name);
	}
}
#endif
