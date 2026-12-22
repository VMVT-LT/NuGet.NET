#if DEBUG
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vmvt.RouteAPI;

/// <summary>Vieno nario (tipo, savybės, lauko ar metodo) XML komentaras</summary>
internal sealed class XmlDoc {
	public string? Summary, Remarks, Example;
	public Dictionary<string, (string Text, string? Example)>? Params;
	public Dictionary<string, string>? Responses;
}

/// <summary>XML dokumentacijos komentarai iš visų programos katalogo *.xml failų. Failai skaitomi vieną kartą, pirmo kreipimosi metu.</summary>
internal static partial class XmlDocs {
	/// <summary>Eilutės pabaiga kelių eilučių tekstuose</summary>
	private const string NL = "\n";

	private static readonly Lazy<Dictionary<string, XPathNavigator>> _members = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
	private static readonly ConcurrentDictionary<MemberInfo, XmlDoc?> _docs = new();

	/// <summary>Nario (tipo, savybės, metodo) komentaras, null jei komentaro nėra</summary>
	public static XmlDoc? Get(MemberInfo? member) => member is null ? null : _docs.GetOrAdd(member, static m => Id(m) is { } id && _members.Value.TryGetValue(id, out var nav) ? Parse(nav) : null);

	private static Dictionary<string, XPathNavigator> Load() {
		var ret = new Dictionary<string, XPathNavigator>(StringComparer.Ordinal);
		var set = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true };
		string[] files;
		try { files = Directory.GetFiles(AppContext.BaseDirectory, "*.xml"); } catch (Exception ex) { Console.WriteLine($"XML komentarai: {ex.Message}"); return ret; }
		Array.Sort(files, StringComparer.Ordinal);
		foreach (var file in files) {
			try {
				using var r = XmlReader.Create(file, set);
				if (r.MoveToContent() != XmlNodeType.Element || r.Name != "doc") continue; // ne .NET dokumentacijos failas
				foreach (XPathNavigator m in new XPathDocument(r).CreateNavigator().Select("/doc/members/member"))
					if (m.GetAttribute("name", "") is { Length: > 2 } name && name[1] == ':') ret[name] = m.Clone();
			}
			catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { Console.WriteLine($"XML komentarai: {Path.GetFileName(file)}: {ex.Message}"); }
		}
		return ret;
	}

	private static XmlDoc Parse(XPathNavigator member) {
		var ret = new XmlDoc();
		foreach (XPathNavigator e in member.SelectChildren(XPathNodeType.Element)) {
			switch (e.Name) {
				case "summary": ret.Summary ??= Text(e); break;
				case "remarks": ret.Remarks ??= Text(e); break;
				case "example": ret.Example ??= e.Value; break;
				case "param": if (e.GetAttribute("name", "") is { Length: > 0 } pn) (ret.Params ??= []).TryAdd(pn, (Text(e) ?? "", e.GetAttribute("example", "") is { Length: > 0 } pe ? pe : null)); break;
				case "response": if (e.GetAttribute("code", "") is { Length: > 0 } rc) (ret.Responses ??= [])[rc] = Text(e) ?? ""; break;
			}
		}
		return ret;
	}

	private static string? Text(XPathNavigator e) => Humanize(e.InnerXml) is { Length: > 0 } ret ? ret : null;

	/// <summary>Dokumentacijos identifikatorius: T:, P:, F: arba M: (null kompiliatoriaus sukurtiems nariams)</summary>
	internal static string? Id(MemberInfo member) {
		if (member.Name.Contains('<') || member.DeclaringType?.Name.Contains('<') == true) return null; // lambda, lokali funkcija, anoniminis tipas
		if (member is Type type) return type.IsGenericParameter ? null : "T:" + TypeId(type);
		if (member.DeclaringType is not { } dt) return null;
		switch (member) {
			case PropertyInfo: return $"P:{TypeId(dt)}.{member.Name}";
			case FieldInfo: return $"F:{TypeId(dt)}.{member.Name}";
			case MethodBase m:
				if (m is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } gm) m = gm.GetGenericMethodDefinition();
				if (dt.IsConstructedGenericType) m = (MethodBase)dt.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(m);
				var sb = new StringBuilder("M:").Append(TypeId(dt)).Append('.').Append(m.IsConstructor ? (m.IsStatic ? "#cctor" : "#ctor") : m.Name.Replace('.', '#'));
				if (m.IsGenericMethod) sb.Append("``").Append(m.GetGenericArguments().Length);
				var prm = m.GetParameters();
				for (var i = 0; i < prm.Length; i++) ParamId(sb.Append(i == 0 ? '(' : ','), prm[i].ParameterType);
				if (prm.Length > 0) sb.Append(')');
				if (m is MethodInfo { Name: "op_Implicit" or "op_Explicit" } op) ParamId(sb.Append('~'), op.ReturnType);
				return sb.ToString();
			default: return null;
		}
	}

	private static string TypeId(Type type) {
		if (type.IsConstructedGenericType) type = type.GetGenericTypeDefinition();
		return (type.FullName ?? type.Name).Replace('+', '.');
	}

	private static StringBuilder ParamId(StringBuilder sb, Type type) {
		if (type.IsGenericParameter) return sb.Append(type.DeclaringMethod is null ? "`" : "``").Append(type.GenericParameterPosition);
		if (type.IsByRef) return ParamId(sb, type.GetElementType()!).Append('@');
		if (type.IsPointer) return ParamId(sb, type.GetElementType()!).Append('*');
		if (type.IsArray) return ParamId(sb, type.GetElementType()!).Append(type.IsSZArray ? "[]" : "[" + string.Join(",", Enumerable.Repeat("0:", type.GetArrayRank())) + "]");
		return type.IsGenericType ? GenericId(sb, type, type.GetGenericArguments()) : sb.Append((type.FullName ?? type.Name).Replace('+', '.'));
	}

	// Outer{A}.Inner{B}: argumentai paskirstomi įdėtiems tipams
	private static StringBuilder GenericId(StringBuilder sb, Type type, Type[] args) {
		if (type.DeclaringType is { } outer) GenericId(sb, outer, args).Append('.');
		else if (!string.IsNullOrEmpty(type.Namespace)) sb.Append(type.Namespace).Append('.');
		var name = type.Name; var tick = name.IndexOf('`');
		if (tick < 0) return sb.Append(name);
		sb.Append(name, 0, tick).Append('{');
		var from = type.DeclaringType?.GetGenericArguments().Length ?? 0; var to = type.GetGenericArguments().Length;
		for (var i = from; i < to; i++) ParamId(i > from ? sb.Append(',') : sb, args[i]);
		return sb.Append('}');
	}

	/// <summary>&lt;example&gt; tekstas paverčiamas schemos tipo reikšme: tekstas lieka tekstu, kita skaitoma kaip JSON</summary>
	public static JsonNode Example(OpenApiSchema? schema, string text) {
		if (text == "null") return JsonNullSentinel.JsonNull;
		if (schema?.Type is { } type && type.HasFlag(JsonSchemaType.String)) return JsonValue.Create(text);
		try { return JsonNode.Parse(text) ?? JsonNullSentinel.JsonNull; } catch (JsonException) { return JsonValue.Create(text); }
	}

	/// <summary>Komentaro tekstas skaitymui: sulygiuojamos įtraukos, pakeičiamos see, paramref, c, code, para, br žymės (kaip Swashbuckle XmlCommentsTextHelper)</summary>
	internal static string Humanize(string text) {
		var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
		var pad = Padding(lines);
		for (var i = 0; i < lines.Length; i++) {
			var line = lines[i].TrimEnd('\r');
			lines[i] = pad.Length > 0 && line.StartsWith(pad, StringComparison.Ordinal) ? line[pad.Length..] : line;
		}
		text = string.Join(NL, lines.SkipWhile(string.IsNullOrWhiteSpace)).TrimEnd();
		text = RgxRef().Replace(text, m => m.Groups["display"].Value);
		text = RgxHref().Replace(text, m => $"[{m.Groups[2].Value}]({m.Groups[1].Value})");
		text = RgxC().Replace(text, m => "`" + m.Groups["display"].Value + "`");
		text = RgxCode().Replace(text, m => {
			var code = m.Groups["display"].Value;
			if (!code.Contains('\n')) return "```" + code + "```";
			var sb = new StringBuilder("```");
			if (!code.StartsWith('\r') && !code.StartsWith('\n')) sb.Append(NL);
			var cl = code.Split(["\r\n", "\n"], StringSplitOptions.None); var cp = Padding(cl);
			if (cp.Length == 0) sb.Append(code); else foreach (var l in cl) sb.Append(string.IsNullOrWhiteSpace(l) ? l : l[cp.Length..]).Append(NL);
			if (!code.EndsWith('\n')) sb.Append(NL);
			return RgxNewLines().Replace(sb.Append("```").ToString(), NL);
		});
		text = RgxPara().Replace(text, m => "<br>" + m.Groups["display"].Value.Trim());
		text = RgxBr().Replace(text, NL);
		return WebUtility.HtmlDecode(text);
	}

	// bendra visų netuščių eilučių įtrauka
	private static string Padding(string[] lines) {
		var rows = lines.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
		if (rows.Length == 0) return "";
		var seed = rows[0]; var n = 0;
		while (n < seed.Length && char.IsWhiteSpace(seed[n]) && rows.All(x => x[n] == seed[n])) n++;
		return seed[..n];
	}

	[GeneratedRegex(@"<(see|paramref) (name|cref|langword)=""([TPF]{1}:)?(?<display>.+?)"" ?/>")] private static partial Regex RgxRef();
	[GeneratedRegex(@"<see\s+href=\""([^""]*)\"">\s*(.*?)\s*<\/see>", RegexOptions.Singleline)] private static partial Regex RgxHref();
	[GeneratedRegex(@"<c>(?<display>.+?)</c>")] private static partial Regex RgxC();
	[GeneratedRegex(@"<code>(?<display>.+?)</code>", RegexOptions.Singleline)] private static partial Regex RgxCode();
	[GeneratedRegex(@"<para>(?<display>.+?)</para>", RegexOptions.Singleline)] private static partial Regex RgxPara();
	[GeneratedRegex(@"(<br ?\/?>)")] private static partial Regex RgxBr();
	[GeneratedRegex(@"(\r?\n){2,}")] private static partial Regex RgxNewLines();
}

/// <summary>OpenAPI schemoms pritaiko XML komentarus: tipo ir savybės summary -> description, example -> example</summary>
internal sealed class XmlSchemaTransformer : IOpenApiSchemaTransformer {
	public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken) {
		var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
		var member = context.JsonPropertyInfo?.AttributeProvider as MemberInfo;
		// Schema su x-schema-id bus perkelta į components/schemas, o savybėje liks $ref: savybės aprašymas rašomas prie $ref
		var isRef = RouteSchemaTransformer.IsRef(schema);
		if (XmlDocs.Get(type)?.Summary is { } ts && (member is null || isRef || schema.Description is null)) schema.Description = ts;
		if (member is null) return Task.CompletedTask;

		var doc = XmlDocs.Get(member);
		string? text = doc?.Summary, example = doc?.Example;
		if ((text is null || example is null) && XmlDocs.Get(member.DeclaringType)?.Params?.TryGetValue(member.Name, out var rec) == true) { text ??= rec.Text; example ??= rec.Example; } // record parametras
		if (!string.IsNullOrEmpty(text)) { if (isRef) schema.Metadata!["x-ref-description"] = text; else schema.Description = text; }
		if (example is not null) {
			if (isRef) schema.Metadata!["x-ref-example"] = XmlDocs.Example(schema, example);
			else schema.Examples = [XmlDocs.Example(schema, example)];
		}
		return Task.CompletedTask;
	}
}

/// <summary>OpenAPI operacijai pritaiko funkcijos XML komentarus: summary, remarks -> description, param, response</summary>
internal sealed class XmlOperationTransformer : IOpenApiOperationTransformer {
	public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken) {
		var api = context.Description;
		var method = api.ActionDescriptor.EndpointMetadata?.OfType<MethodInfo>().FirstOrDefault();
		var doc = XmlDocs.Get(method);
		if (doc?.Summary is { } summary) operation.Summary = summary;
		if (doc?.Remarks is { } remarks) operation.Description = remarks;

		// <response code="..."> iš funkcijos klasės ir iš funkcijos
		foreach (var rsp in new[] { XmlDocs.Get(method?.DeclaringType)?.Responses, doc?.Responses }) {
			if (rsp is null) continue;
			foreach (var (code, text) in rsp) {
				if ((operation.Responses ??= []).TryGetValue(code, out var r)) r.Description = text; else operation.Responses[code] = new OpenApiResponse { Description = text };
			}
		}

		foreach (var p in api.ParameterDescriptions) {
			string? text = null, example = null;
			if (p.ModelMetadata is { ContainerType: { } ct, PropertyName: { } pn }) { // [AsParameters] arba modelio savybė
				var pd = XmlDocs.Get(ct.GetMember(pn, MemberTypes.Property, BindingFlags.Public | BindingFlags.Instance).FirstOrDefault());
				text = pd?.Summary; example = pd?.Example;
			}
			else if (p.ParameterDescriptor is IParameterInfoParameterDescriptor { ParameterInfo.Name: { } name } && doc?.Params?.TryGetValue(name, out var prm) == true) (text, example) = prm;
			if (string.IsNullOrEmpty(text) && example is null) continue;

			if (p.Source == BindingSource.Body) {
				if (operation.RequestBody is not { } body) continue;
				if (!string.IsNullOrEmpty(text)) body.Description = text;
				if (example is not null && body.Content is not null) foreach (var c in body.Content.Values) c.Example = XmlDocs.Example(c.Schema as OpenApiSchema, example);
			}
			else if (p.Source == BindingSource.Form || p.Source == BindingSource.FormFile) {
				if (string.IsNullOrEmpty(text) || operation.RequestBody?.Content is not { } content) continue;
				foreach (var c in content.Values) if (FormField(c.Schema, p.Name) is { } f) f.Description ??= text;
			}
			else if (operation.Parameters?.FirstOrDefault(x => x.Name == p.Name) is OpenApiParameter op) {
				if (!string.IsNullOrEmpty(text)) op.Description = text;
				if (example is not null) op.Example = XmlDocs.Example(op.Schema as OpenApiSchema, example);
			}
		}
		return Task.CompletedTask;
	}

	// Formos laukas: schema.properties arba schema.allOf[].properties
	private static IOpenApiSchema? FormField(IOpenApiSchema? schema, string name) {
		if (schema is null) return null;
		if (schema.Properties?.TryGetValue(name, out var ret) == true) return ret;
		return schema.AllOf?.Select(x => FormField(x, name)).FirstOrDefault(x => x is not null);
	}
}
#endif
