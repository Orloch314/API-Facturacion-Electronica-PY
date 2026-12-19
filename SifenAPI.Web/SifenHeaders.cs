using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace SifenAPI.Web;

internal sealed class SifenHeaders : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath ?? "";
        if (!path.StartsWith("v1/", StringComparison.Ordinal))
        {
            operation.Security = [];
            return;
        }
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = "X-Contribuyente", In = ParameterLocation.Header,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            Description = "RUC sin DV. Obligatorio cuando la clave tiene varios contribuyentes."
        });
        if (path is "v1/documents/issue" or "v1/batches" or "v1/events/cancellation" or "v1/events/invalidation"
            && context.ApiDescription.HttpMethod == "POST")
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "Idempotency-Key", In = ParameterLocation.Header, Required = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                Description = "Identificador único de 8 a 128 caracteres ASCII por solicitud."
            });
    }
}
