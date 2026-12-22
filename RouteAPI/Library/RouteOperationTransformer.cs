#if DEBUG
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Vmvt.RouteAPI;

/// <summary>OpenAPI operacijai pritaiko Route nustatymus: operationId, Deprecated, Params</summary>
internal sealed class RouteOperationTransformer : IOpenApiOperationTransformer {
	public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken) {
		var md = context.Description.ActionDescriptor.EndpointMetadata;
		if (md.OfType<ObsoleteAttribute>().Any()) operation.Deprecated = true; // [Obsolete] funkcija
		if (md.OfType<Route>().LastOrDefault() is not { } r) return Task.CompletedTask;
		if (!string.IsNullOrEmpty(r.Code)) operation.OperationId = r.Code;
		if (r.Deprecated == true) operation.Deprecated = true;
		if (r.Params is null) return Task.CompletedTask;

		// Params aprašymas pakeičia funkcijos parametrą tuo pačiu vardu ir vieta (OpenAPI draudžia dublikatus), kiti pridedami
		var lst = operation.Parameters ??= [];
		foreach (var p in r.Params) {
			var prm = p.GetParam(); var i = Find(lst, prm);
			if (i < 0) { lst.Add(prm); continue; }
			// Iš funkcijos parametro paveldimas vardo užrašymas, aprašymas (XML komentaras) ir privalomumas
			prm.Name = lst[i].Name; prm.Description ??= lst[i].Description; prm.Required |= lst[i].Required; lst[i] = prm;
		}
		return Task.CompletedTask;
	}

	/// <summary>Parametro tuo pačiu vardu ir vieta indeksas (-1, jei nėra); raidžių dydis nesvarbus, nes ASP.NET parametrus skaito jo nepaisydamas</summary>
	private static int Find(IList<IOpenApiParameter> lst, OpenApiParameter prm) {
		for (var i = 0; i < lst.Count; i++) if (lst[i].In == prm.In && string.Equals(lst[i].Name, prm.Name, StringComparison.OrdinalIgnoreCase)) return i;
		return -1;
	}
}
#endif
