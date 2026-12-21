using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ConsentimientoLectura;

/// <summary>
/// Constancia de que el Administrador de la Empresa contratista vio la autorización única en su primer acceso y continuó sin
/// darla. Solo sirve para no volver a ofrecérsela a esa organización con la misma versión del texto.
/// <para>
/// No da ni quita lectura, y por eso no vive en <see cref="ConsentimientoLecturaDocumental"/>, donde una fila sin revocar se
/// lee como permiso: ninguna función de lectura puede consultar esta tabla. Tampoco impide autorizar después desde «Quién lee
/// mis documentos». Solo altas: una por Tenant y versión, sin transición, cambio ni borrado.
/// </para>
/// </summary>
public class ContinuacionSinAutorizacion : EntidadConTenant
{
    /// <summary>Quien continuó: el Actor real, Guid suelto hacia <c>ApplicationUser</c>.</summary>
    public Guid ContinuadoPorUsuarioId { get; private set; }

    public DateTime ContinuadoEnUtc { get; private set; }

    /// <summary>La versión del texto de la autorización única que se mostró. Sin contenido legal.</summary>
    public string VersionTexto { get; private set; } = string.Empty;

    private ContinuacionSinAutorizacion()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Quién puede continuar y que nadie de la organización haya decidido ya esa versión lo resuelve Application; la base
    /// repite lo segundo con <c>IX_ContinuacionesSinAutorizacion_UnaPorTenantYVersion</c>.
    /// </summary>
    public static ContinuacionSinAutorizacion Registrar(Guid continuadoPorUsuarioId, string versionTexto, DateTime ahoraUtc)
    {
        if (continuadoPorUsuarioId == Guid.Empty)
            throw new ArgumentException("La constancia debe tener quien continúa.", nameof(continuadoPorUsuarioId));
        if (string.IsNullOrWhiteSpace(versionTexto))
            throw new ArgumentException("La constancia debe registrar la versión del texto mostrado.", nameof(versionTexto));
        if (versionTexto.Length > ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto)
            throw new ArgumentException(
                $"La versión del texto no puede pasar de {ConsentimientoLecturaDocumental.LongitudMaximaVersionTexto} caracteres.",
                nameof(versionTexto));
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));

        return new ContinuacionSinAutorizacion
        {
            ContinuadoPorUsuarioId = continuadoPorUsuarioId,
            ContinuadoEnUtc = ahoraUtc,
            VersionTexto = versionTexto,
        };
    }
}
