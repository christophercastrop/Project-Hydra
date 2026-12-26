using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Reclamaciones;

/// <summary>
/// La vista previa del lote y el envío aplican el mismo <see cref="PlazoReclamacion"/> que las fichas
/// por Centro de Trabajo al vencimiento propio o adelantado por un Centro visible, sin límite inferior.
///
/// <para>
/// Dos formas de la misma regla, porque una consulta EF no puede llamar a un método propio dentro de la
/// expresión: <see cref="EsReclamable"/> sobre valores en memoria y <see cref="Reclamables"/> sobre una consulta
/// (se traduce a SQL). Las dos se mantienen iguales con una prueba de tabla
/// (<c>CoherenciaDeLaVentanaDeReclamacionEntreSuperficiesTests</c>) y <c>ReglasDeNegocioSinCopiasTests</c> impide repetir el
/// límite fuera de estos dos ficheros: quien necesite la condición usa <see cref="Reclamables"/> o <see cref="EsReclamable"/>.
/// </para>
///
/// <para>
/// Se pide sin fecha lo que falta y el Documento «Sin confirmar» sin plazo reclamable para el destinatario
/// (<see cref="EsSinConfirmarSinFecha"/> / <see cref="SinConfirmarSinFecha"/>). «No caduca» confirmado no se pide nunca.
/// </para>
/// </summary>
public static class VentanaReclamacion
{
    public const int Meses = PlazoReclamacion.Meses;

    public static DateOnly Limite(DateOnly hoy) => PlazoReclamacion.Limite(hoy);

    public static bool EsReclamable(DateOnly? fechaVencimiento, DateOnly hoy) =>
        PlazoReclamacion.EsReclamable(fechaVencimiento, hoy);

    /// <summary>
    /// Los Documentos dentro de la ventana, para usarlos como origen de una consulta
    /// (<c>from documento in documentosContext.Documentos.Reclamables(hoy)</c>). Mismo criterio que
    /// <see cref="EsReclamable"/>: con fecha y no posterior a <see cref="Limite"/>.
    /// </summary>
    public static IQueryable<Documento> Reclamables(this IQueryable<Documento> documentos, DateOnly hoy,
        IReadOnlyDictionary<Guid, VencimientoAdelantado>? adelantos = null)
    {
        var limite = Limite(hoy);
        // Solo lo operativo: reclamar la renovación de un documento ya sustituido pediría lo que ya se renovó.
        var ids = adelantos?.Where(a => EsReclamable(a.Value.Fecha, hoy)).Select(a => a.Key).ToList() ?? [];
        return documentos.Operativos().Where(d =>
            (d.FechaVencimiento != null && d.FechaVencimiento <= limite) || ids.Contains(d.Id));
    }

    /// <summary>
    /// La Semana por Empresa y el envío a la Empresa empleadora solo necesitan saber si el Trabajador
    /// tiene alguna Asignación reclamable. La subconsulta se compone con los filtros de cada Documento.
    /// </summary>
    internal static async Task<IQueryable<Guid>> TrabajadorIdsConAsignacionReclamableAsync(
        IAsignacionesQueryContext asignaciones, ICentrosQueryContext centros,
        IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var reclamables = await AsignacionesReclamables.DeAsync(
            asignaciones.Asignaciones, centros.Centros, alcanceDatos, cancellationToken);
        return reclamables.Select(a => a.TrabajadorId);
    }

    internal static Task<IReadOnlyDictionary<Guid, VencimientoAdelantado>> LeerAdelantosAsync(
        IQueryable<Documento>? deTrabajador, IQueryable<Documento>? deEmpresa,
        ITiposDocumentoQueryContext tipos, IAsignacionesQueryContext asignaciones,
        ICentrosQueryContext centros, ITrabajadoresQueryContext trabajadores,
        IReadOnlyList<Guid>? visibles, DateOnly hoy, CancellationToken cancellationToken) =>
        VencimientosEnCentros.LeerAdelantadosAsync(
            deTrabajador, deEmpresa, tipos, asignaciones, centros, trabajadores,
            visibles, desde: null, hasta: Limite(hoy), cancellationToken);

    /// <summary>El primer plazo aplicable al destinatario, en el orden de VencimientosEnCentros.</summary>
    internal static CentroConPlazo? ParaClienteEmpresarial(
        this IReadOnlyDictionary<Guid, VencimientoAdelantado> adelantos, Guid documentoId, Guid clienteEmpresarialId) =>
        adelantos.GetValueOrDefault(documentoId)?.Centros.FirstOrDefault(c => c.ClienteEmpresarialId == clienteEmpresarialId);

    internal static CentroConPlazo? ParaEmpresa(
        this IReadOnlyDictionary<Guid, VencimientoAdelantado> adelantos, Guid documentoId) =>
        adelantos.GetValueOrDefault(documentoId)?.Centros[0];

    /// <summary>
    /// El plazo de un Centro se lee antes que las filas del envío: si entre medias se corrigió la vigencia del Documento, ese plazo
    /// ya no es el suyo y el envío no sale.
    /// </summary>
    internal static bool SeCorrigioTrasLeerElPlazo(
        this IReadOnlyDictionary<Guid, VencimientoAdelantado> adelantos, Guid documentoId,
        EstadoVigenciaDocumento estado, DateOnly? fechaVencimiento, DateOnly fechaEmision, bool esRenuncia) =>
        adelantos.GetValueOrDefault(documentoId) is { } leido
        && (esRenuncia || leido.EstadoDeVigencia != estado || leido.FechaDelDocumento != fechaVencimiento || leido.FechaDeEmision != fechaEmision);

    /// <summary>
    /// Si un vencimiento da pie a reclamar: la fecha propia, siempre; la de un Centro, si su Cliente empresarial está entre los
    /// visibles (<c>null</c>, sin restricción). Es el filtro de <see cref="IPendientesDeReclamacionService.LeerAdelantosAsync"/>.
    /// </summary>
    internal static bool DaPieAReclamar(VencimientoAdelantado? adelanto, IReadOnlyList<Guid>? clientesEmpresarialesVisibles) =>
        adelanto is null || clientesEmpresarialesVisibles is null
        || adelanto.Centros.Any(c => clientesEmpresarialesVisibles.Contains(c.ClienteEmpresarialId));

    internal static string RotuloDocumento(string tipoDocumentoNombre, CentroConPlazo? centro) =>
        centro is null ? tipoDocumentoNombre : $"{tipoDocumentoNombre} ({centro.CentroNombre})";

    /// <summary>
    /// «Sin confirmar» y sin fecha propia. Se pide la vigencia si no hay un plazo de Centro reclamable. Misma regla que
    /// <see cref="SinConfirmarSinFecha"/>, en memoria (la prueba de tabla las mantiene iguales).
    /// </summary>
    public static bool EsSinConfirmarSinFecha(EstadoVigenciaDocumento estadoVigencia, DateOnly? fechaVencimiento) =>
        estadoVigencia == EstadoVigenciaDocumento.SinConfirmar && fechaVencimiento is null;

    /// <summary>Los Documentos operativos «Sin confirmar» y sin fecha, para usarlos como origen de una consulta. Mismo criterio que <see cref="EsSinConfirmarSinFecha"/>.</summary>
    public static IQueryable<Documento> SinConfirmarSinFecha(this IQueryable<Documento> documentos) =>
        documentos.Operativos().Where(d => d.EstadoVigencia == EstadoVigenciaDocumento.SinConfirmar && d.FechaVencimiento == null);
}
