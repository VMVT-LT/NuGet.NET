#if DEBUG
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Vmvt.RouteAPI;

/// <summary>Swagger operacijai pritaiko Route nustatymus: operationId, Deprecated, Params</summary>
internal sealed class RouteOperationFilter : IOperationFilter {
	public void Apply(OpenApiOperation operation, OperationFilterContext context) {
		if (context.ApiDescription.ActionDescriptor.EndpointMetadata.OfType<Route>().LastOrDefault() is not { } r) return;
		if (!string.IsNullOrEmpty(r.Code)) operation.OperationId = r.Code;
		if (r.Deprecated == true) operation.Deprecated = true;
		if (r.Params is not null) { operation.Parameters ??= []; foreach (var p in r.Params) operation.Parameters.Add(p.GetParam()); }
	}
}
#endif
