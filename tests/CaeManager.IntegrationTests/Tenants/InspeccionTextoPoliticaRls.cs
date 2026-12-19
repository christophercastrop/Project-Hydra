namespace CaeManager.IntegrationTests.Tenants;

internal static class InspeccionTextoPoliticaRls
{
    internal static bool TieneDisyuncion(string? expresion) =>
        expresion is not null && System.Text.RegularExpressions.Regex.IsMatch(expresion, @"\bOR\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Solo comprueba fragmentos: una expresión relajada que los conserve pasa. Que la política filtra de verdad lo
    // prueba con SQL bajo cae_app_runtime PoliticaAislamientoTenantBajoRuntimeTests, sobre una muestra de tablas, y
    // que todas las demás dicen lo mismo que la muestra lo fija la comparación de forma de NormalizarColumnaDeTenant.
    internal static bool MencionaElAislamiento(string? expresion) =>
        expresion is not null
        && expresion.Contains("TenantId", StringComparison.Ordinal)
        && expresion.Contains("app_ctx_tenant_id()", StringComparison.Ordinal)
        && !expresion.Contains("current_setting(", StringComparison.Ordinal);

    // Lo mismo sobre una columna de Tenant con otro nombre (TenantPropietarioId, TenantAfectadoId...): la columna
    // tiene que aparecer entera y entre comillas, no como parte de otro identificador.
    internal static bool MencionaElAislamiento(string? expresion, string columnaTenant) =>
        expresion is not null
        && expresion.Contains($"\"{columnaTenant}\"", StringComparison.Ordinal)
        && expresion.Contains("app_ctx_tenant_id()", StringComparison.Ordinal)
        && !expresion.Contains("current_setting(", StringComparison.Ordinal);

    // La expresión es la canónica, o la canónica en conjunción con otras condiciones y sin ninguna disyunción: solo
    // puede estrechar lo que la canónica deja pasar. pg_get_expr escribe la conjunción como «((A) AND (B))», con A ya
    // entre paréntesis en la canónica.
    internal static bool SoloAnadeCondiciones(string? canonica, string? expresion) =>
        canonica is not null
        && expresion is not null
        && (expresion == canonica || expresion.StartsWith($"({canonica} AND ", StringComparison.Ordinal))
        && !TieneDisyuncion(expresion);

    internal const string MarcadorColumnaTenant = "\"<columna de Tenant>\"";

    // La forma de una expresión sin el nombre de su columna de Tenant, para comparar la política de una tabla con la
    // de otra: el identificador entre comillas que contiene «Tenant» pasa a MarcadorColumnaTenant, y los blancos se
    // reducen a uno. Solo si hay exactamente uno: con dos columnas de Tenant distintas la expresión se devuelve tal
    // cual, y no coincidirá con una forma de una sola columna.
    internal static string? NormalizarColumnaDeTenant(string? expresion)
    {
        if (expresion is null)
            return null;

        var compacta = System.Text.RegularExpressions.Regex.Replace(expresion, @"\s+", " ");
        var columnas = System.Text.RegularExpressions.Regex.Matches(compacta, "\"[^\"]*Tenant[^\"]*\"")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return columnas.Count == 1 ? compacta.Replace(columnas[0], MarcadorColumnaTenant, StringComparison.Ordinal) : compacta;
    }
}
