namespace CaeManager.Application.Documentos;

/// <summary>
/// Solo se consulta para originales que ya son legibles en el Tenant propietario.
/// Ver un documento no da derecho a leer los nombres de los contratos de acceso.
/// </summary>
public abstract class NombresDestinatariosDocumento
{
    internal static async Task<RotulosDestinatarios> LeerAsync(
        NombresDestinatariosDocumento? servicio, bool hayEspecificos, CancellationToken cancellationToken)
    {
        if (servicio is null || !hayEspecificos)
            return RotulosDestinatarios.SinNombres;
        return await servicio.LeerAutorizadosAsync(cancellationToken);
    }

    internal abstract Task<RotulosDestinatarios> LeerAutorizadosAsync(CancellationToken cancellationToken);
}

internal sealed record NombreDestinatario(Guid TenantTceId, string? NombreTce, Guid CentroId, string? CentroNombre);

internal sealed class RotulosDestinatarios(IReadOnlyList<NombreDestinatario> contratos)
{
    public static readonly RotulosDestinatarios SinNombres = new([]);
    private static readonly System.Resources.ResourceManager Textos = new(
        "CaeManager.Application.Documentos.Recursos.ErroresDocumento", typeof(RotulosDestinatarios).Assembly);

    private readonly Dictionary<Guid, string?> _empresas = contratos.GroupBy(c => c.TenantTceId)
        .ToDictionary(g => g.Key, g => g.First().NombreTce);
    private readonly Dictionary<(Guid, Guid), string?> _centros = contratos.GroupBy(c => (c.TenantTceId, c.CentroId))
        .ToDictionary(g => g.Key, g => g.First().CentroNombre);

    public string? Sufijo(Guid? tenantId, Guid? centroId)
    {
        if (tenantId is not { } tenant)
            return null;

        // Referencia estable para homónimos, vínculos retirados y personas sin lectura del contrato.
        // No se expone el identificador de otra organización ni se deduce su nombre por el Centro.
        var empresa = Referencia(_empresas.GetValueOrDefault(tenant), tenant);
        var destino = centroId is { } centro
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, Textos.GetString("SoloParaCentro")!,
                empresa, Referencia(_centros.GetValueOrDefault((tenant, centro)), centro))
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, Textos.GetString("SoloParaEmpresa")!, empresa);
        return $" · {destino}";
    }

    private static string Referencia(string? nombre, Guid id)
    {
        var codigo = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(id.ToByteArray()))[..12];
        return string.IsNullOrWhiteSpace(nombre) ? $"#{codigo}" : $"{nombre} (#{codigo})";
    }
}
